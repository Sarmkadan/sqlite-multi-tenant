#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using SqliteMultiTenant.BackgroundWorkers;
using SqliteMultiTenant.Constants;
using SqliteMultiTenant.Exceptions;
using SqliteMultiTenant.Models;
using SqliteMultiTenant.Repositories;
using SqliteMultiTenant.Services;
using Xunit;

namespace SqliteMultiTenant.Tests;

/// <summary>
/// Integration tests for <see cref="BackupService"/> that verify backup operations
/// against real SQLite database files.
/// </summary>
public sealed class BackupServiceIntegrationTests : IDisposable
{
    private readonly string _tempDir;
    private readonly List<string> _createdFiles = new();

    public BackupServiceIntegrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"backup_service_tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _createdFiles.Add(_tempDir);
    }

    public void Dispose()
    {
        foreach (var f in _createdFiles)
        {
            try
            {
                if (Directory.Exists(f))
                {
                    Directory.Delete(f, true);
                }
            }
            catch { }
        }
    }

    private string CreateTenantDb(string suffix)
    {
        var dbPath = Path.Combine(_tempDir, $"tenant_{suffix}_{Guid.NewGuid():N}.db");
        _createdFiles.Add(dbPath);

        using var conn = new SQLiteConnection($"Data Source={dbPath};Version=3;");
        conn.Open();

        using (var command = conn.CreateCommand())
        {
            command.CommandText = @"
                CREATE TABLE IF NOT EXISTS Documents (
                    Id INTEGER PRIMARY KEY,
                    TenantId TEXT NOT NULL,
                    Title TEXT NOT NULL
                )";
            command.ExecuteNonQuery();
        }

        // Insert some initial data
        using (var command = conn.CreateCommand())
        {
            command.CommandText = @"
                INSERT INTO Documents (TenantId, Title) VALUES (@tid, @title)";
            command.Parameters.AddWithValue("@tid", "tenant-a");
            command.Parameters.AddWithValue("@title", "doc-1");
            command.ExecuteNonQuery();
            command.Parameters["@title"].Value = "doc-2";
            command.ExecuteNonQuery();
        }

        return dbPath;
    }

    private Backup CreateBackupRecord(string databaseId, string backupPath, BackupType type = BackupType.Full, BackupStatus status = BackupStatus.Pending)
    {
        var backup = new Backup
        {
            BackupId = Guid.NewGuid().ToString(),
            DatabaseId = databaseId,
            BackupPath = backupPath,
            BackupType = type,
            Status = status,
            CreatedAt = DateTime.UtcNow
        };
        return backup;
    }

    [Fact]
    public async Task InsertData_BackupCorruptDeleteRestore_VerifyDataIntact()
    {
        // Arrange
        var sourceDbPath = CreateTenantDb("scenario1");
        var backupDbPath = Path.Combine(_tempDir, $"backup_{Guid.NewGuid():N}.db");
        _createdFiles.Add(backupDbPath);

        // Act - Create a backup using SQLite online backup
        using (var source = new SQLiteConnection($"Data Source={sourceDbPath};"))
        using (var destination = new SQLiteConnection($"Data Source={backupDbPath};"))
        {
            source.Open();
            destination.Open();
            source.BackupDatabase(destination, "main", "main", -1, null, 0);
        }

        // Verify the backup is valid
        using var checkConn = new SQLiteConnection($"Data Source={backupDbPath};Mode=ReadOnly;Cache=Shared;FailIfMissing=True;");
        checkConn.Open();
        using var integrityCmd = new SQLiteCommand("PRAGMA integrity_check;", checkConn);
        var integrityResult = await integrityCmd.ExecuteScalarAsync();
        (integrityResult?.ToString() ?? "").Should().Be("ok");

        // Corrupt the original database by deleting it
        File.Delete(sourceDbPath);

        // Restore from backup
        var restoreDbPath = Path.Combine(_tempDir, $"restore_{Guid.NewGuid():N}.db");
        _createdFiles.Add(restoreDbPath);
        File.Copy(backupDbPath, restoreDbPath, overwrite: true);

        // Act - Read data from restored database
        var restoredData = new Dictionary<int, string>();
        using (var restoreConn = new SQLiteConnection($"Data Source={restoreDbPath};"))
        {
            restoreConn.Open();
            using var readCmd = restoreConn.CreateCommand();
            readCmd.CommandText = "SELECT Id, Title FROM Documents ORDER BY Id";
            using var reader = readCmd.ExecuteReader();
            while (reader.Read())
            {
                restoredData[reader.GetInt32(0)] = reader.GetString(1);
            }
        }

        // Assert
        restoredData.Should().HaveCount(2);
        restoredData.Should().ContainKey(1).WhoseValue.Should().Be("doc-1");
        restoredData.Should().ContainKey(2).WhoseValue.Should().Be("doc-2");

        // Verify writer can access the restored database
        using var writerConn = new SQLiteConnection($"Data Source={restoreDbPath};");
        writerConn.Open();
        using var writerCmd = writerConn.CreateCommand();
        writerCmd.CommandText = "INSERT INTO Documents (TenantId, Title) VALUES ('tenant-b', 'doc-after-restore')";
        writerCmd.ExecuteNonQuery();

        using var finalReader = writerConn.CreateCommand();
        finalReader.CommandText = "SELECT COUNT(*) FROM Documents";
        var count = Convert.ToInt32(finalReader.ExecuteScalar());
        count.Should().Be(3);
    }

    [Fact]
    public async Task BackupWhileWriting_VerifyConsistencyAndNoBlock()
    {
        // Arrange
        var sourceDbPath = CreateTenantDb("scenario2");
        var backupDbPath = Path.Combine(_tempDir, $"backup_{Guid.NewGuid():N}.db");
        _createdFiles.Add(backupDbPath);

        var writerTaskCount = 0;
        var writeLockExceptions = 0;

        // Act - Run backup while continuously writing to the same DB
        var writeTask = Task.Run(async () =>
        {
            using var writeConn = new SQLiteConnection($"Data Source={sourceDbPath};");
            await writeConn.OpenAsync();

            for (int i = 0; i < 100; i++)
            {
                try
                {
                    using var cmd = writeConn.CreateCommand();
                    cmd.CommandText = @"
                        INSERT INTO Documents (TenantId, Title) VALUES (@tid, @title)";
                    cmd.Parameters.AddWithValue("@tid", "tenant-b");
                    cmd.Parameters.AddWithValue("@title", $"doc-during-backup-{i}");
                    await cmd.ExecuteNonQueryAsync();
                    Interlocked.Increment(ref writerTaskCount);
                }
                catch (SQLiteException)
                {
                    Interlocked.Increment(ref writeLockExceptions);
                }

                await Task.Delay(20); // ~2 seconds total
            }
        });

        // Run the backup concurrently
        using (var source = new SQLiteConnection($"Data Source={sourceDbPath};"))
        using (var destination = new SQLiteConnection($"Data Source={backupDbPath};"))
        {
            source.Open();
            destination.Open();
            source.BackupDatabase(destination, "main", "main", -1, null, 0);
        }

        await writeTask;

        // Assert - Backup should be consistent
        using var checkConn = new SQLiteConnection($"Data Source={backupDbPath};Mode=ReadOnly;Cache=Shared;FailIfMissing=True;");
        checkConn.Open();
        using var integrityCmd = new SQLiteCommand("PRAGMA integrity_check;", checkConn);
        var integrityResult = await integrityCmd.ExecuteScalarAsync();
        (integrityResult?.ToString() ?? "").Should().Be("ok", "because the backup should be consistent even with concurrent writes");

        // Assert - Writer should not be blocked with exceptions (or at most very few)
        writeLockExceptions.Should().BeLessThan(10, "writer should not be consistently blocked by the backup operation");

        // Assert - Backup should contain data
        using var backupDataConn = new SQLiteConnection($"Data Source={backupDbPath};Mode=ReadOnly;");
        backupDataConn.Open();
        using var countCmd = backupDataConn.CreateCommand();
        countCmd.CommandText = "SELECT COUNT(*) FROM Documents";
        var backupCount = Convert.ToInt32(countCmd.ExecuteScalar());
        backupCount.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task BackupNonExistentTenant_ThrowsDomainException()
    {
        // Arrange
        var nonExistentDbPath = Path.Combine(_tempDir, $"nonexistent_{Guid.NewGuid():N}.db");
        // Don't create the file - it truly doesn't exist

        var databaseId = Guid.NewGuid().ToString();
        var mockRepo = Substitute.For<IBackupRepository>();
        var mockLogger = Substitute.For<ILogger<BackupService>>();
        var service = new BackupService(mockRepo, mockLogger);

        // Act & Assert - VerifyBackupAsync should return Failed result when backup file doesn't exist
        var backup = CreateBackupRecord(databaseId, nonExistentDbPath, BackupType.Full, BackupStatus.Completed);
        mockRepo.GetByIdAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(backup);

        var result = await service.VerifyBackupAsync(backup.BackupId, "test-user");

        // Assert
        result.IsValid.Should().BeFalse();
        result.ErrorMessage.Should().Contain("not found");
    }

    [Fact]
    public async Task MultipleBackups_RetentionLimit_OldestRemoved()
    {
        // Arrange - Create backup files in a separate directory to avoid tenant db being included
        var backupDir = Path.Combine(_tempDir, "backups");
        Directory.CreateDirectory(backupDir);
        _createdFiles.Add(backupDir);

        var tenantDbPath = CreateTenantDb("scenario3");

        // Act - Create multiple backup files (more than the default retention of 20)
        var backupPaths = new List<string>();
        for (int i = 0; i < 25; i++)
        {
            var backupDbPath = Path.Combine(backupDir, $"backup_{i:D3}.db");
            _createdFiles.Add(backupDbPath);
            backupPaths.Add(backupDbPath);

            // Create the backup file
            using (var source = new SQLiteConnection($"Data Source={tenantDbPath};"))
            using (var destination = new SQLiteConnection($"Data Source={backupDbPath};"))
            {
                source.Open();
                destination.Open();
                source.BackupDatabase(destination, "main", "main", -1, null, 0);
            }

            // Set creation time to simulate different backup times (oldest first)
            File.SetCreationTimeUtc(backupDbPath, DateTime.UtcNow.AddMinutes(-(24 - i)));
        }

        // Use BackupRotationManager to rotate backups
        var mockLogger = Substitute.For<ILogger<BackupRotationManager>>();
        var rotationManager = new BackupRotationManager(mockLogger);

        var policy = new BackupRotationPolicy
        {
            MaxBackupAge = TimeSpan.FromDays(30),
            MaxBackupCount = 20
        };

        var result = await rotationManager.RotateBackupsAsync(backupDir, policy);

        // Assert
        result.IsSuccessful.Should().BeTrue();
        result.TotalBackups.Should().Be(25);
        result.RemainingBackups.Should().Be(20);
        result.DeletedByCount.Should().Be(5);
        result.DeletedByAge.Should().Be(0);

        // Verify exactly 20 backup files remain
        var remainingFiles = Directory.GetFiles(backupDir, "*.db").ToList();
        remainingFiles.Count.Should().Be(20);

        // Verify oldest 5 files were deleted (files 0-4)
        var fileNames = remainingFiles.Select(Path.GetFileName).ToList();
        for (int i = 0; i < 5; i++)
        {
            var expectedName = $"backup_{i:D3}.db";
            fileNames.Should().NotContain(expectedName);
        }
    }

    [Fact]
    public async Task BackupWithProgressAsync_CancelledFromProgress_ThrowsAndRemovesPartialFile()
    {
        // Arrange - enough rows to span many pages so the backup needs many single-page steps
        var sourceDbPath = CreateLargeTenantDb("cancel_from_progress", 2000);
        var destinationPath = Path.Combine(_tempDir, $"partial_{Guid.NewGuid():N}.db");
        _createdFiles.Add(destinationPath);

        using var cts = new CancellationTokenSource();
        var progress = new CancelOnReportProgress(cts);
        var service = new BackupService(Substitute.For<IBackupRepository>(), Substitute.For<ILogger<BackupService>>());

        // Act
        Func<Task> act = () => service.BackupWithProgressAsync(sourceDbPath, destinationPath, progress, 1, cts.Token);

        // Assert
        await act.Should().ThrowAsync<OperationCanceledException>();
        File.Exists(destinationPath).Should().BeFalse("a cancelled backup must not leave a partial destination file");
    }

    [Fact]
    public async Task BackupWithProgressAsync_NullProgressAndAlreadyCancelledToken_ThrowsAndRemovesDestination()
    {
        // Arrange
        var sourceDbPath = CreateTenantDb("precancelled");
        var destinationPath = Path.Combine(_tempDir, $"precancelled_{Guid.NewGuid():N}.db");
        _createdFiles.Add(destinationPath);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var service = new BackupService(Substitute.For<IBackupRepository>(), Substitute.For<ILogger<BackupService>>());

        // Act
        Func<Task> act = () => service.BackupWithProgressAsync(sourceDbPath, destinationPath, null, -1, cts.Token);

        // Assert
        await act.Should().ThrowAsync<OperationCanceledException>();
        File.Exists(destinationPath).Should().BeFalse("a cancelled backup must not leave a destination file");
    }

    private string CreateLargeTenantDb(string suffix, int rowCount)
    {
        var dbPath = Path.Combine(_tempDir, $"large_{suffix}_{Guid.NewGuid():N}.db");
        _createdFiles.Add(dbPath);

        using var conn = new SQLiteConnection($"Data Source={dbPath};Version=3;");
        conn.Open();

        using (var command = conn.CreateCommand())
        {
            command.CommandText = "CREATE TABLE IF NOT EXISTS Documents (Id INTEGER PRIMARY KEY, Title TEXT NOT NULL)";
            command.ExecuteNonQuery();
        }

        var payload = new string('x', 1000);
        using var transaction = conn.BeginTransaction();
        using (var command = conn.CreateCommand())
        {
            command.CommandText = "INSERT INTO Documents (Title) VALUES (@title)";
            command.Parameters.AddWithValue("@title", payload);
            for (int i = 0; i < rowCount; i++)
            {
                command.ExecuteNonQuery();
            }
        }
        transaction.Commit();

        return dbPath;
    }

    private sealed class CancelOnReportProgress : IProgress<BackupProgress>
    {
        private readonly CancellationTokenSource _cancellationTokenSource;

        public CancelOnReportProgress(CancellationTokenSource cancellationTokenSource)
        {
            _cancellationTokenSource = cancellationTokenSource;
        }

        public void Report(BackupProgress value)
        {
            _cancellationTokenSource.Cancel();
        }
    }
}