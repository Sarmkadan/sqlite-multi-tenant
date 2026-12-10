#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Data.SQLite;
using SqliteMultiTenant.Constants;
using SqliteMultiTenant.Exceptions;
using SqliteMultiTenant.Models;
using SqliteMultiTenant.Repositories;

namespace SqliteMultiTenant.Services;

/// <summary>
/// Service implementation for database backup management
/// </summary>
public sealed class BackupService : IBackupService
{
    private readonly IBackupRepository _repository;
    private readonly ILogger<BackupService> _logger;

    /// <inheritdoc/>
    public BackupService(IBackupRepository repository, ILogger<BackupService> logger)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc/>
    public async Task<Backup?> GetBackupAsync(string backupId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backupId);
        if (string.IsNullOrWhiteSpace(backupId))
        {
            throw new ArgumentException("Backup ID cannot be empty", nameof(backupId));
        }

        try
        {
            return await _repository.GetByIdAsync(backupId, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error retrieving backup {BackupId}", backupId);
            throw;
        }
    }

    /// <inheritdoc/>
    public async Task<List<Backup>> GetDatabaseBackupsAsync(string databaseId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(databaseId);
        if (string.IsNullOrWhiteSpace(databaseId))
        {
            throw new ArgumentException("Database ID cannot be empty", nameof(databaseId));
        }

        try
        {
            return await _repository.GetByDatabaseAsync(databaseId, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error retrieving backups for database {DatabaseId}", databaseId);
            throw;
        }
    }

    /// <inheritdoc/>
    public async Task<List<Backup>> GetCompletedBackupsAsync(string databaseId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(databaseId);
        if (string.IsNullOrWhiteSpace(databaseId))
        {
            throw new ArgumentException("Database ID cannot be empty", nameof(databaseId));
        }

        try
        {
            return await _repository.GetCompletedBackupsAsync(databaseId, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error retrieving completed backups");
            throw;
        }
    }

    /// <inheritdoc/>
    public async Task<Backup?> GetLatestBackupAsync(string databaseId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(databaseId);
        if (string.IsNullOrWhiteSpace(databaseId))
        {
            throw new ArgumentException("Database ID cannot be empty", nameof(databaseId));
        }

        try
        {
            return await _repository.GetLatestBackupAsync(databaseId, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error retrieving latest backup");
            throw;
        }
    }

    /// <inheritdoc/>
    public async Task<Backup> CreateBackupAsync(string databaseId, BackupType backupType, string createdBy, string? backupPath = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(databaseId);
        if (string.IsNullOrWhiteSpace(databaseId))
        {
            throw new ArgumentException("Database ID cannot be empty", nameof(databaseId));
        }

        ArgumentNullException.ThrowIfNull(createdBy);

        if (string.IsNullOrWhiteSpace(createdBy))
        {
            throw new ArgumentException("CreatedBy cannot be empty", nameof(createdBy));
        }

        try
        {
            string finalBackupPath = backupPath ?? GenerateBackupPath(databaseId);

            var backup = new Backup
            {
                BackupId = Guid.NewGuid().ToString(),
                DatabaseId = databaseId,
                BackupPath = finalBackupPath,
                BackupType = backupType,
                Status = BackupStatus.Pending,
                CreatedAt = DateTime.UtcNow,
                CreatedBy = createdBy,
                ExpiresAt = DateTime.UtcNow.AddDays(TenantConstants.BackupRetentionDays)
            };

            if (!backup.Validate(out var errors))
            {
                throw new ArgumentException($"Backup validation failed: {string.Join(", ", errors)}");
            }

            var createdBackup = await _repository.AddAsync(backup, cancellationToken);
            _logger.LogInformation("Backup created: {BackupId}", backup.BackupId);
            return createdBackup;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error creating backup");
            throw;
        }
    }

    /// <inheritdoc/>
    public async Task MarkBackupAsCompletedAsync(string backupId, long sizeBytes, long durationMs, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backupId);
        if (string.IsNullOrWhiteSpace(backupId))
        {
            throw new ArgumentException("Backup ID cannot be empty", nameof(backupId));
        }

        try
        {
            var backup = await _repository.GetByIdAsync(backupId, cancellationToken);
            if (backup is null)
            {
                throw BackupException.NotFound(backupId);
            }

            backup.MarkAsCompleted(sizeBytes, durationMs);
            await _repository.UpdateAsync(backup, cancellationToken);
            _logger.LogInformation("Backup completed: {BackupId} ({SizeBytes} bytes in {DurationMs}ms)", backupId, sizeBytes, durationMs);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error marking backup as completed");
            throw;
        }
    }

    /// <inheritdoc/>
    public async Task MarkBackupAsFailedAsync(string backupId, string errorMessage, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backupId);
        if (string.IsNullOrWhiteSpace(backupId))
        {
            throw new ArgumentException("Backup ID cannot be empty", nameof(backupId));
        }

        try
        {
            var backup = await _repository.GetByIdAsync(backupId, cancellationToken);
            if (backup is null)
            {
                throw BackupException.NotFound(backupId);
            }

            backup.MarkAsFailed(errorMessage);
            await _repository.UpdateAsync(backup, cancellationToken);
            _logger.LogError("Backup failed: {BackupId} - {ErrorMessage}", backupId, errorMessage);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error marking backup as failed");
            throw;
        }
    }

    /// <inheritdoc/>
    public async Task<BackupVerificationResult> VerifyBackupAsync(string backupId, string verifiedBy, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backupId);
        if (string.IsNullOrWhiteSpace(backupId))
        {
            throw new ArgumentException("Backup ID cannot be empty", nameof(backupId));
        }

        ArgumentNullException.ThrowIfNull(verifiedBy);

        if (string.IsNullOrWhiteSpace(verifiedBy))
        {
            throw new ArgumentException("VerifiedBy cannot be empty", nameof(verifiedBy));
        }

        Backup? backup = null;
        try
        {
            backup = await _repository.GetByIdAsync(backupId, cancellationToken);
            if (backup is null)
            {
                throw BackupException.NotFound(backupId);
            }

            if (string.IsNullOrWhiteSpace(backup.BackupPath) || !File.Exists(backup.BackupPath))
            {
                return BackupVerificationResult.Failed($"Backup file not found at path: {backup.BackupPath}");
            }

            // Open backup file read-only
            var connectionString = $"Data Source={backup.BackupPath};Mode=ReadOnly;Cache=Shared;FailIfMissing=True";

            await using var connection = new SQLiteConnection(connectionString);
            await connection.OpenAsync(cancellationToken);

            // Get file info
            var fileInfo = new FileInfo(backup.BackupPath);
            var fileSize = fileInfo.Length;

            // Get database page size and page count
            using var command = new SQLiteCommand("PRAGMA page_size;", connection);
            var pageSizeResult = await command.ExecuteScalarAsync(cancellationToken);
            int pageSize = pageSizeResult != null ? Convert.ToInt32(pageSizeResult) : 4096;

            command.CommandText = "PRAGMA page_count;";
            var pageCountResult = await command.ExecuteScalarAsync(cancellationToken);
            int pageCount = pageCountResult != null ? Convert.ToInt32(pageCountResult) : 0;

            // Run integrity check
            command.CommandText = "PRAGMA integrity_check;";
            var integrityResult = await command.ExecuteScalarAsync(cancellationToken);
            string integrityCheckResult = integrityResult?.ToString() ?? "ok";

            var verificationResult = integrityCheckResult.Equals("ok", StringComparison.OrdinalIgnoreCase)
                ? BackupVerificationResult.Success(integrityCheckResult, fileSize, pageCount, pageSize)
                : BackupVerificationResult.Failed($"Integrity check failed: {integrityResult}");

            // Mark backup as verified in database
            backup.MarkAsVerified(verifiedBy);
            backup.Status = BackupStatus.Verified;
            await _repository.UpdateAsync(backup, cancellationToken);

            _logger.LogInformation("Backup verified: {BackupId} - Valid: {IsValid}", backupId, verificationResult.IsValid);

            return verificationResult;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SQLiteException ex)
        {
            _logger.LogError(ex, "SQLite error verifying backup {BackupId}", backupId);
            return BackupVerificationResult.Failed($"SQLite error: {ex.Message}");
        }
        catch (FileNotFoundException ex)
        {
            _logger.LogError(ex, "Backup file not found {BackupPath}", backup?.BackupPath ?? "unknown");
            return BackupVerificationResult.Failed($"File not found: {ex.Message}");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error verifying backup {BackupId}", backupId);
            return BackupVerificationResult.Failed($"Verification error: {ex.Message}");
        }
    }

    /// <inheritdoc/>
    public async Task SetBackupExpirationAsync(string backupId, DateTime expirationDate, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backupId);
        if (string.IsNullOrWhiteSpace(backupId))
        {
            throw new ArgumentException("Backup ID cannot be empty", nameof(backupId));
        }

        try
        {
            var backup = await _repository.GetByIdAsync(backupId, cancellationToken);
            if (backup is null)
            {
                throw BackupException.NotFound(backupId);
            }

            backup.SetExpiration(expirationDate);
            await _repository.UpdateAsync(backup, cancellationToken);
            _logger.LogInformation("Backup expiration set: {BackupId} -> {ExpirationDate}", backupId, expirationDate);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error setting backup expiration");
            throw;
        }
    }

    /// <inheritdoc/>
    public async Task<List<Backup>> GetExpiredBackupsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await _repository.GetExpiredBackupsAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error retrieving expired backups");
            throw;
        }
    }

    /// <inheritdoc/>
    public async Task<int> GetBackupCountAsync(string databaseId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(databaseId);
        if (string.IsNullOrWhiteSpace(databaseId))
        {
            throw new ArgumentException("Database ID cannot be empty", nameof(databaseId));
        }

        try
        {
            return await _repository.GetCountByDatabaseAsync(databaseId, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting backup count");
            throw;
        }
    }

    /// <inheritdoc/>
    public async Task DeleteBackupAsync(string backupId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backupId);
        if (string.IsNullOrWhiteSpace(backupId))
        {
            throw new ArgumentException("Backup ID cannot be empty", nameof(backupId));
        }

        try
        {
            var backup = await _repository.GetByIdAsync(backupId, cancellationToken);
            if (backup is null)
            {
                throw BackupException.NotFound(backupId);
            }

            await _repository.DeleteAsync(backupId, cancellationToken);
            _logger.LogInformation("Backup deleted: {BackupId}", backupId);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error deleting backup");
            throw;
        }
    }

    /// <inheritdoc/>
    public async Task AddBackupTagAsync(string backupId, string tag, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(backupId);
        if (string.IsNullOrWhiteSpace(backupId))
        {
            throw new ArgumentException("Backup ID cannot be empty", nameof(backupId));
        }

        ArgumentNullException.ThrowIfNull(tag);

        if (string.IsNullOrWhiteSpace(tag))
        {
            throw new ArgumentException("Tag cannot be empty", nameof(tag));
        }

        try
        {
            var backup = await _repository.GetByIdAsync(backupId, cancellationToken);
            if (backup is null)
            {
                throw BackupException.NotFound(backupId);
            }

            backup.AddTag(tag);
            await _repository.UpdateAsync(backup, cancellationToken);
            _logger.LogInformation("Tag added to backup: {BackupId} -> {Tag}", backupId, tag);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error adding backup tag");
            throw;
        }
    }

    private string GenerateBackupPath(string databaseId)
    {
        string backupDir = Path.Combine(Directory.GetCurrentDirectory(), TenantConstants.DefaultBackupDirectory);
        Directory.CreateDirectory(backupDir);

        string timestamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss");
        return Path.Combine(backupDir, $"{databaseId}_{timestamp}{TenantConstants.BackupFileExtension}");
    }

    /// <inheritdoc/>
    public async Task BackupWithProgressAsync(
        string sourceDatabasePath,
        string destinationPath,
        IProgress<BackupProgress>? progress = null,
        int pagesPerStep = -1,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourceDatabasePath);
        if (string.IsNullOrWhiteSpace(sourceDatabasePath))
        {
            throw new ArgumentException("Source database path cannot be empty", nameof(sourceDatabasePath));
        }

        ArgumentNullException.ThrowIfNull(destinationPath);

        if (string.IsNullOrWhiteSpace(destinationPath))
        {
            throw new ArgumentException("Destination path cannot be empty", nameof(destinationPath));
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);

            bool stoppedByCancellation = false;

            SQLiteBackupCallback callback = (src, srcName, dst, dstName, pages, remainingPages, totalPages, retry) =>
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    stoppedByCancellation = true;
                    return false;
                }

                if (progress is not null)
                {
                    int copied = totalPages - remainingPages;
                    progress.Report(new BackupProgress
                    {
                        PagesCopied = copied,
                        PagesRemaining = remainingPages,
                        TotalPages = totalPages
                    });
                }

                return true;
            };

            using (var source = new SQLiteConnection($"Data Source={sourceDatabasePath};"))
            using (var destination = new SQLiteConnection($"Data Source={destinationPath};"))
            {
                await source.OpenAsync(cancellationToken);
                await destination.OpenAsync(cancellationToken);

                // The token is not passed to Task.Run: awaiting must not return while BackupDatabase
                // is still running, otherwise the connections would be disposed mid-backup.
                // The callback stops the backup at the next step once cancellation is requested.
                await Task.Run(() =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    source.BackupDatabase(destination, "main", "main", pagesPerStep, callback, 0);
                });
            }

            if (stoppedByCancellation)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            _logger.LogInformation(
                "Backup completed: {Source} -> {Destination}", sourceDatabasePath, destinationPath);
        }
        catch (OperationCanceledException)
        {
            DeletePartialDestination(destinationPath);
            _logger.LogWarning("Backup cancelled: {Source}", sourceDatabasePath);
            throw;
        }
        catch (Exception ex)
        {
            DeletePartialDestination(destinationPath);
            _logger.LogError(ex, "Backup failed for {Source}", sourceDatabasePath);
            throw;
        }
    }

    private void DeletePartialDestination(string destinationPath)
    {
        try
        {
            if (File.Exists(destinationPath))
            {
                File.Delete(destinationPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not delete partial backup {Destination}", destinationPath);
        }
    }
}
