#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using DbConnectionState = System.Data.ConnectionState;
using System.Data.SQLite;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using SqliteMultiTenant.Constants;
using SqliteMultiTenant.Database;
using SqliteMultiTenant.Exceptions;
using SqliteMultiTenant.Models;
using SqliteMultiTenant.Repositories;
using SqliteMultiTenant.Services;
using Xunit;

namespace SqliteMultiTenant.IntegrationTests;

/// <summary>
/// Integration tests for <see cref="TenantManager"/> running against real SQLite files.
/// Every test gets its own temporary directory holding the registry, backup registry and
/// per-tenant database files; no collaborators are mocked.
/// </summary>
public sealed class TenantManagerIntegrationTests : IDisposable
{
    private readonly string _root;
    private readonly string _tenantsDir;
    private readonly string _backupsDir;
    private readonly bool _backupsDirExisted;
    private readonly ConnectionPoolManager _pool;
    private readonly TenantService _tenantService;
    private readonly TenantManager _manager;

    /// <summary>
    /// Initializes a new instance of the <see cref="TenantManagerIntegrationTests"/> class
    /// and wires a real <see cref="TenantManager"/> over real registry, backup and pool components.
    /// </summary>
    public TenantManagerIntegrationTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"tenant_manager_it_{Guid.NewGuid():N}");
        _tenantsDir = Path.Combine(_root, "tenants");
        Directory.CreateDirectory(_tenantsDir);

        // BackupService.CreateBackupAsync resolves its target folder against the current directory,
        // so remember whether it exists to remove it again in Dispose.
        _backupsDir = Path.Combine(Directory.GetCurrentDirectory(), TenantConstants.DefaultBackupDirectory);
        _backupsDirExisted = Directory.Exists(_backupsDir);

        var registryConnectionString = $"Data Source={Path.Combine(_root, "registry.db")};Version=3;";
        var backupConnectionString = $"Data Source={Path.Combine(_root, "backups.db")};Version=3;";

        _pool = new ConnectionPoolManager(new ConnectionPoolOptions(), NullLogger<ConnectionPoolManager>.Instance);
        _tenantService = new TenantService(
            new TenantRepository(registryConnectionString, NullLogger<TenantRepository>.Instance),
            NullLogger<TenantService>.Instance);
        var backupService = new BackupService(
            new BackupRepository(backupConnectionString, NullLogger<BackupRepository>.Instance),
            NullLogger<BackupService>.Instance);

        _manager = new TenantManager(
            _tenantService,
            _pool,
            backupService,
            NullLogger<TenantManager>.Instance);
    }

    /// <summary>
    /// Creates 20 tenants and verifies that each one owns a separate database file in which
    /// data written by one tenant is not visible to any other tenant.
    /// </summary>
    [Fact]
    public async Task ProvisionTenants_TwentyTenants_EachHasOwnFileAndIsolatedData()
    {
        // Arrange
        const int tenantCount = 20;
        var tenantIds = new List<string>();
        var databasePaths = new List<string>();

        // Act
        for (var i = 0; i < tenantCount; i++)
        {
            var tenant = await _manager.ProvisionTenantAsync($"Isolation Tenant {i:D2}");
            var databasePath = await AssignDatabaseAsync(tenant);

            await WriteNoteAsync(tenant.TenantId, databasePath, $"note-of-{tenant.TenantId}");

            tenantIds.Add(tenant.TenantId);
            databasePaths.Add(databasePath);
        }

        // Assert
        var registered = await _tenantService.GetAllTenantsAsync();
        registered.Select(t => t.TenantId).Should().BeEquivalentTo(tenantIds);

        databasePaths.Distinct().Should().HaveCount(tenantCount);
        databasePaths.Should().AllSatisfy(path => File.Exists(path).Should().BeTrue());

        for (var i = 0; i < tenantCount; i++)
        {
            var notes = await ReadNotesAsync(tenantIds[i], databasePaths[i]);
            notes.Should().Equal($"note-of-{tenantIds[i]}");
        }

        // Data written to tenant A must not be visible from tenant B.
        var notesOfB = await ReadNotesAsync(tenantIds[1], databasePaths[1]);
        notesOfB.Should().NotContain($"note-of-{tenantIds[0]}");
    }

    /// <summary>
    /// Resolves the same tenant from 50 concurrent tasks and verifies that no task fails and
    /// exactly one database file is created for that tenant.
    /// </summary>
    [Fact]
    public async Task ResolveTenant_FiftyConcurrentTasks_CreatesSingleDatabaseFileWithoutErrors()
    {
        // Arrange
        var tenant = await _manager.ProvisionTenantAsync("Concurrent Tenant");
        var databasePath = await AssignDatabaseAsync(tenant);
        var connectionString = BuildConnectionString(databasePath);
        File.Exists(databasePath).Should().BeFalse("the database file must be created by the concurrent resolution");

        // Act
        var resolutions = Enumerable.Range(0, 50).Select(async _ =>
        {
            var connection = await _pool.AcquireAsync(tenant.TenantId, connectionString);
            try
            {
                return connection.State;
            }
            finally
            {
                await _pool.ReleaseAsync(tenant.TenantId, connection);
            }
        });

        var states = await Task.WhenAll(resolutions);

        // Assert
        states.Should().HaveCount(50).And.AllBeEquivalentTo(DbConnectionState.Open);

        Directory.GetFiles(_tenantsDir, "*.db").Should().ContainSingle()
            .Which.Should().Be(databasePath);
    }

    /// <summary>
    /// Decommissions a tenant with a pooled connection and verifies that the connection is closed
    /// and the tenant database file can be removed afterwards.
    /// </summary>
    [Fact]
    public async Task DecommissionTenant_WithPooledConnection_ClosesConnectionsAndAllowsFileDeletion()
    {
        // Arrange
        var tenant = await _manager.ProvisionTenantAsync("Decommission Tenant");
        var databasePath = await AssignDatabaseAsync(tenant);
        await WriteNoteAsync(tenant.TenantId, databasePath, "last-words");

        var pooled = await _pool.AcquireAsync(tenant.TenantId, BuildConnectionString(databasePath));
        await _pool.ReleaseAsync(tenant.TenantId, pooled);
        pooled.State.Should().Be(DbConnectionState.Open, "the connection should sit idle in the pool before decommission");

        // Act
        var backupId = await _manager.DecommissionTenantAsync(tenant.TenantId);

        // Assert
        backupId.Should().NotBeNullOrWhiteSpace();
        // Eviction disposes idle pooled connections; System.Data.SQLite throws when State is read after disposal.
        var readState = () => _ = pooled.State;
        readState.Should().Throw<ObjectDisposedException>();
        _manager.GetTenantPoolStatistics(tenant.TenantId).Should().BeNull();
        (await _tenantService.GetTenantAsync(tenant.TenantId)).Should().BeNull();

        var act = () => File.Delete(databasePath);
        act.Should().NotThrow();
        File.Exists(databasePath).Should().BeFalse();
    }

    /// <summary>
    /// Requests a tenant that does not exist and verifies that a <see cref="TenantNotFoundException"/>
    /// carrying the requested identifier is thrown.
    /// </summary>
    [Fact]
    public async Task SuspendTenant_UnknownTenant_ThrowsTenantNotFoundException()
    {
        // Arrange
        const string unknownTenantId = "does-not-exist";

        // Act
        var act = () => _manager.SuspendTenantAsync(unknownTenantId, "integration test");

        // Assert
        var exception = await act.Should().ThrowAsync<TenantNotFoundException>();
        exception.Which.TenantId.Should().Be(unknownTenantId);
    }

    /// <summary>
    /// Registers a database file path for a tenant record through the real tenant service.
    /// </summary>
    /// <param name="tenant">The tenant to update.</param>
    /// <returns>The absolute path of the tenant's database file, which is created on first open.</returns>
    /// <remarks>
    /// <see cref="TenantManager.ProvisionTenantAsync"/> only writes the registry entry and does not
    /// create a database file or set <see cref="Tenant.DatabasePath"/>, so this helper assigns both.
    /// </remarks>
    private async Task<string> AssignDatabaseAsync(Tenant tenant)
    {
        var databasePath = Path.Combine(_tenantsDir, $"{tenant.TenantId}.db");
        tenant.DatabasePath = databasePath;
        await _tenantService.UpdateTenantAsync(tenant);
        return databasePath;
    }

    /// <summary>
    /// Creates the notes table in a tenant database and inserts one row through the connection pool.
    /// </summary>
    /// <param name="tenantId">The tenant that owns the database.</param>
    /// <param name="databasePath">The tenant database file path.</param>
    /// <param name="body">The note text to insert.</param>
    private async Task WriteNoteAsync(string tenantId, string databasePath, string body)
    {
        var connection = await _pool.AcquireAsync(tenantId, BuildConnectionString(databasePath));
        try
        {
            using var create = connection.CreateCommand();
            create.CommandText = "CREATE TABLE IF NOT EXISTS Notes (Body TEXT NOT NULL)";
            await create.ExecuteNonQueryAsync();

            using var insert = connection.CreateCommand();
            insert.CommandText = "INSERT INTO Notes (Body) VALUES (@body)";
            insert.Parameters.AddWithValue("@body", body);
            await insert.ExecuteNonQueryAsync();
        }
        finally
        {
            await _pool.ReleaseAsync(tenantId, connection);
        }
    }

    /// <summary>
    /// Reads every note stored in a tenant database through the connection pool.
    /// </summary>
    /// <param name="tenantId">The tenant that owns the database.</param>
    /// <param name="databasePath">The tenant database file path.</param>
    /// <returns>The note bodies in insertion order.</returns>
    private async Task<List<string>> ReadNotesAsync(string tenantId, string databasePath)
    {
        var connection = await _pool.AcquireAsync(tenantId, BuildConnectionString(databasePath));
        try
        {
            using var select = connection.CreateCommand();
            select.CommandText = "SELECT Body FROM Notes ORDER BY rowid";

            var notes = new List<string>();
            using var reader = await select.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                notes.Add(reader.GetString(0));
            }

            return notes;
        }
        finally
        {
            await _pool.ReleaseAsync(tenantId, connection);
        }
    }

    private static string BuildConnectionString(string databasePath) => $"Data Source={databasePath};Version=3;";

    /// <summary>
    /// Disposes the manager and pool, then removes the temporary files and any backup folder
    /// created in the current directory by this test.
    /// </summary>
    public void Dispose()
    {
        _manager.Dispose();
        _pool.DisposeAsync().AsTask().GetAwaiter().GetResult();

        SQLiteConnection.ClearAllPools();

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }

        if (!_backupsDirExisted && Directory.Exists(_backupsDir))
        {
            Directory.Delete(_backupsDir, recursive: true);
        }
    }
}
