#nullable enable
using System;
using System.Data.SQLite;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using SqliteMultiTenant.DataOperations;
using Xunit;

namespace SqliteMultiTenant.Tests;

/// <summary>
/// Verifies that CSV header names are treated as identifiers, not as SQL, when importing into SQLite.
/// </summary>
public sealed class DataImporterCsvIdentifierTests
{
    [Fact]
    public async Task ImportFromCsvAsync_HeaderWithBracketAndInjectedStatement_StoresLiteralColumnAndRunsNoSecondStatement()
    {
        // Arrange
        using var connection = new SQLiteConnection("Data Source=:memory:");
        connection.Open();
        Execute(connection, "CREATE TABLE target (\"a] ) ; DROP TABLE other; --\" TEXT)");
        Execute(connection, "CREATE TABLE other (id INTEGER)");
        var importer = new DataImporter(NullLogger<DataImporter>.Instance);
        const string csv = "a] ) ; DROP TABLE other; --\nhello";

        // Act
        var imported = await importer.ImportFromCsvAsync(connection, "target", csv);

        // Assert
        imported.Should().Be(1);
        ExecuteScalar(connection, "SELECT \"a] ) ; DROP TABLE other; --\" FROM target").Should().Be("hello");
        TableExists(connection, "other").Should().BeTrue();
    }

    private static void Execute(SQLiteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static object? ExecuteScalar(SQLiteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private static bool TableExists(SQLiteConnection connection, string table)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = @name";
        command.Parameters.AddWithValue("@name", table);
        return Convert.ToInt64(command.ExecuteScalar()) == 1;
    }
}
