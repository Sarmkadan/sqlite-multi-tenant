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
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using SqliteMultiTenant.Database;
using SqliteMultiTenant.Services;
using Xunit;

namespace SqliteMultiTenant.Tests;

/// <summary>
/// Integration tests for <see cref="MigrationRunner"/> that execute migrations against real SQLite
/// database files, one per tenant.
/// </summary>
public sealed class MigrationRunnerIntegrationTests : IAsyncDisposable
{
    private static readonly (string Name, string Sql) CreateUsers = (
        "001_create_users",
        "CREATE TABLE Users (Id INTEGER PRIMARY KEY, Name TEXT NOT NULL);");

    private static readonly (string Name, string Sql) CreateOrders = (
        "002_create_orders",
        "CREATE TABLE Orders (Id INTEGER PRIMARY KEY, UserId INTEGER NOT NULL REFERENCES Users(Id), Total REAL NOT NULL);");

    private static readonly (string Name, string Sql) CreateInvoices = (
        "003_create_invoices",
        "CREATE TABLE Invoices (Id INTEGER PRIMARY KEY, OrderId INTEGER NOT NULL REFERENCES Orders(Id));");

    private readonly string _tempDirectory;
    private readonly IConnectionPoolManager _connectionPool;
    private readonly MigrationRunner _runner;

    /// <summary>
    /// Initializes a new instance with a fresh temporary directory, connection pool and runner.
    /// </summary>
    public MigrationRunnerIntegrationTests()
    {
        _tempDirectory = Path.Combine(Path.GetTempPath(), $"migration_runner_tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDirectory);

        _connectionPool = new ConnectionPoolManager(
            new ConnectionPoolOptions { AcquireTimeout = TimeSpan.FromSeconds(10) },
            NullLogger<ConnectionPoolManager>.Instance);

        _runner = new MigrationRunner(
            Substitute.For<IMigrationService>(),
            _connectionPool,
            NullLogger<MigrationRunner>.Instance);
    }

    /// <summary>
    /// Applies three migrations to a fresh tenant database and verifies that every table was created.
    /// </summary>
    /// <returns>A task that represents the asynchronous operation.</returns>
    [Fact]
    public async Task RunMigrationsAsync_ThreeMigrationsOnFreshDatabase_CreatesAllTables()
    {
        // Arrange
        const string tenantId = "tenant-fresh";
        var migrations = new List<(string Name, string Sql)> { CreateUsers, CreateOrders, CreateInvoices };

        // Act
        var result = await _runner.RunMigrationsAsync(tenantId, ConnectionStringFor(tenantId), migrations);

        // Assert
        result.Success.Should().BeTrue();
        result.TotalMigrationsAttempted.Should().Be(3);
        result.SuccessfulMigrations.Should().Be(3);
        result.FailedMigrations.Should().Be(0);
        GetUserTableNames(tenantId).Should().BeEquivalentTo("Invoices", "Orders", "Users");
    }

    /// <summary>
    /// Runs the same idempotent migration batch twice and verifies that both runs succeed without changing the schema.
    /// </summary>
    /// <returns>A task that represents the asynchronous operation.</returns>
    [Fact]
    public async Task RunMigrationsAsync_IdempotentScriptsRunTwice_SecondRunSucceedsWithoutChangingSchema()
    {
        // Arrange
        const string tenantId = "tenant-rerun";
        var connectionString = ConnectionStringFor(tenantId);
        var migrations = new List<(string Name, string Sql)>
        {
            ("001_create_users", "CREATE TABLE IF NOT EXISTS Users (Id INTEGER PRIMARY KEY, Name TEXT NOT NULL);"),
            ("002_create_orders", "CREATE TABLE IF NOT EXISTS Orders (Id INTEGER PRIMARY KEY, UserId INTEGER NOT NULL);"),
            ("003_create_invoices", "CREATE TABLE IF NOT EXISTS Invoices (Id INTEGER PRIMARY KEY, OrderId INTEGER NOT NULL);")
        };

        // Act
        var firstRun = await _runner.RunMigrationsAsync(tenantId, connectionString, migrations);
        var tablesAfterFirstRun = GetUserTableNames(tenantId);
        var secondRun = await _runner.RunMigrationsAsync(tenantId, connectionString, migrations);

        // Assert
        firstRun.Success.Should().BeTrue();
        secondRun.Success.Should().BeTrue();
        secondRun.FailedMigrations.Should().Be(0);
        secondRun.Error.Should().BeNullOrEmpty();
        GetUserTableNames(tenantId).Should().BeEquivalentTo(tablesAfterFirstRun);
    }

    /// <summary>
    /// Makes the third migration fail and verifies that the first two stay applied, the failing migration's
    /// partial DDL is rolled back, and the batch stops at the failure.
    /// </summary>
    /// <returns>A task that represents the asynchronous operation.</returns>
    [Fact]
    public async Task RunMigrationsAsync_ThirdMigrationFails_KeepsEarlierMigrationsAndRollsBackItsTransaction()
    {
        // Arrange
        const string tenantId = "tenant-failure";
        var brokenInvoices = (
            "003_broken_invoices",
            "CREATE TABLE Invoices (Id INTEGER PRIMARY KEY); INSERT INTO MissingTable VALUES (1);");
        var migrations = new List<(string Name, string Sql)> { CreateUsers, CreateOrders, brokenInvoices };

        // Act
        var result = await _runner.RunMigrationsAsync(tenantId, ConnectionStringFor(tenantId), migrations);

        // Assert
        result.Success.Should().BeFalse();
        result.Error.Should().Contain("MissingTable");

        var tenantResult = result.TenantResults.Should().ContainSingle().Subject;
        tenantResult.SuccessfulMigrations.Should().Be(2);
        tenantResult.FailedMigrations.Should().Be(1);

        GetUserTableNames(tenantId).Should().BeEquivalentTo("Orders", "Users");
    }

    /// <summary>
    /// Runs the same migration batch for ten tenants concurrently and verifies that every tenant database
    /// ends with the full schema.
    /// </summary>
    /// <returns>A task that represents the asynchronous operation.</returns>
    [Fact]
    public async Task RunMigrationsAsync_TenTenantsInParallel_EveryTenantReachesFullSchema()
    {
        // Arrange
        var tenantIds = Enumerable.Range(1, 10).Select(i => $"tenant-parallel-{i:D2}").ToList();
        var migrations = new List<(string Name, string Sql)> { CreateUsers, CreateOrders, CreateInvoices };

        // Act
        var results = await Task.WhenAll(tenantIds.Select(tenantId =>
            Task.Run(() => _runner.RunMigrationsAsync(tenantId, ConnectionStringFor(tenantId), migrations))));

        // Assert
        results.Should().HaveCount(10);
        results.Should().OnlyContain(r => r.Success);

        foreach (var tenantId in tenantIds)
        {
            GetUserTableNames(tenantId).Should().BeEquivalentTo("Invoices", "Orders", "Users");
        }
    }

    /// <summary>
    /// Builds a SQLite connection string for a tenant's database file in the test's temporary directory.
    /// </summary>
    /// <param name="tenantId">The tenant identifier used as the database file name.</param>
    /// <returns>A connection string pointing at the tenant's database file.</returns>
    private string ConnectionStringFor(string tenantId)
    {
        return $"Data Source={Path.Combine(_tempDirectory, tenantId + ".db")};Version=3;";
    }

    /// <summary>
    /// Lists the user-created tables in a tenant's database, excluding SQLite internal tables.
    /// </summary>
    /// <param name="tenantId">The tenant whose database should be inspected.</param>
    /// <returns>The table names in the tenant's database.</returns>
    private List<string> GetUserTableNames(string tenantId)
    {
        using var connection = new SQLiteConnection(ConnectionStringFor(tenantId));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name";
        using var reader = command.ExecuteReader();

        var names = new List<string>();
        while (reader.Read())
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    /// <summary>
    /// Releases pooled connections and deletes the temporary database files.
    /// </summary>
    /// <returns>A task that represents the asynchronous operation.</returns>
    public async ValueTask DisposeAsync()
    {
        await _connectionPool.DisposeAsync();
        SQLiteConnection.ClearAllPools();

        if (Directory.Exists(_tempDirectory))
        {
            Directory.Delete(_tempDirectory, recursive: true);
        }
    }
}
