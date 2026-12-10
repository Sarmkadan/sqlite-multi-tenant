#nullable enable
using System.Data.SQLite;
using System.Linq;
using FluentAssertions;
using SqliteMultiTenant.DataOperations;
using Xunit;

namespace SqliteMultiTenant.Tests;

/// <summary>
/// Edge-case tests for QueryBuilder - null/empty inputs, SQL injection boundaries,
/// and fluent API chaining correctness.
/// </summary>
public sealed class QueryBuilderEdgeCaseTests
{
    [Fact]
    public void Constructor_NullTableName_ThrowsArgumentException()
    {
        var act = () => new QueryBuilder(null!);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Constructor_EmptyTableName_ThrowsArgumentException()
    {
        var act = () => new QueryBuilder("");

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Constructor_WhitespaceTableName_ThrowsArgumentException()
    {
        var act = () => new QueryBuilder("   ");

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Where_EmptyCondition_ThrowsArgumentException()
    {
        var builder = new QueryBuilder("Users");

        var act = () => builder.Where("");

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void And_EmptyCondition_ThrowsArgumentException()
    {
        var builder = new QueryBuilder("Users").Where("Id = 1");

        var act = () => builder.And("");

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Or_EmptyCondition_ThrowsArgumentException()
    {
        var builder = new QueryBuilder("Users").Where("Id = 1");

        var act = () => builder.Or("");

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Select_NoColumns_SelectsAll()
    {
        var builder = new QueryBuilder("Users");
        var sql = builder.Build();

        sql.Should().Contain("SELECT *");
    }

    [Fact]
    public void Select_SpecificColumns_IncludesColumnsInQuery()
    {
        var builder = new QueryBuilder("Users").Select("Id", "Name");
        var sql = builder.Build();

        sql.Should().Contain("Id");
        sql.Should().Contain("Name");
        sql.Should().NotContain("SELECT *");
    }

    [Fact]
    public void Where_WithParameters_AddsParametersToQuery()
    {
        var builder = new QueryBuilder("Users")
            .Where("Name = @name", ("@name", "test"));

        var sql = builder.Build();

        sql.Should().Contain("WHERE");
        sql.Should().Contain("Name = @name");
    }

    [Fact]
    public void And_ChainsConditionsCorrectly()
    {
        var builder = new QueryBuilder("Users")
            .Where("Active = 1")
            .And("Age > @age", ("@age", 18));

        var sql = builder.Build();

        sql.Should().Contain("AND");
    }

    [Fact]
    public void FluentChaining_MultipleOperations_ProducesValidSql()
    {
        var builder = new QueryBuilder("Users")
            .Select("Id", "Name")
            .Where("Status = @status", ("@status", "active"))
            .OrderBy("Name")
            .Limit(10);

        var sql = builder.Build();

        sql.Should().Contain("SELECT");
        sql.Should().Contain("FROM [Users]"); // QueryBuilder brackets identifiers for safety
        sql.Should().Contain("WHERE");
        sql.Should().Contain("ORDER BY");
        sql.Should().Contain("LIMIT");
    }

    [Fact]
    public void Select_ColumnContainingBracket_IsStoredAndReadAsLiteralName()
    {
        // Arrange
        using var connection = new SQLiteConnection("Data Source=:memory:");
        connection.Open();
        Execute(connection, "CREATE TABLE t (\"a]b\" TEXT)");
        Execute(connection, "INSERT INTO t (\"a]b\") VALUES ('value')");
        var builder = new QueryBuilder("t").Select("a]b");

        // Act
        var sql = builder.Build();
        var result = ExecuteScalar(connection, sql);

        // Assert
        sql.Should().Be("SELECT \"a]b\" FROM [t]");
        result.Should().Be("value");
    }

    [Fact]
    public void Select_ColumnWithInjectedStatement_DoesNotRunSecondStatement()
    {
        // Arrange
        using var connection = new SQLiteConnection("Data Source=:memory:");
        connection.Open();
        Execute(connection, "CREATE TABLE t (id INTEGER)");
        var builder = new QueryBuilder("t").Select("a] FROM t; DROP TABLE t; --");

        // Act
        var sql = builder.Build();
        ExecuteScalar(connection, sql);

        // Assert
        sql.Should().Contain("\"a] FROM t; DROP TABLE t; --\"");
        TableExists(connection, "t").Should().BeTrue();
    }

    [Fact]
    public void Build_TableNameContainingBracket_IsQuotedAsSingleIdentifier()
    {
        // Arrange
        using var connection = new SQLiteConnection("Data Source=:memory:");
        connection.Open();
        Execute(connection, "CREATE TABLE \"t]x\" (id INTEGER)");
        Execute(connection, "INSERT INTO \"t]x\" (id) VALUES (7)");
        var builder = new QueryBuilder("t]x").Select("id");

        // Act
        var sql = builder.Build();
        var result = ExecuteScalar(connection, sql);

        // Assert
        sql.Should().Be("SELECT [id] FROM \"t]x\"");
        result.Should().Be(7L);
    }

    [Theory]
    [InlineData("")]
    [InlineData("a\0b")]
    public void Build_ColumnNameEmptyOrContainingNul_ThrowsArgumentException(string column)
    {
        // Arrange
        // Act
        Action act = () => new QueryBuilder("t").Select(column).Build();

        // Assert
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void WhereIn_ColumnWithBracket_UsesSanitisedParameterNames()
    {
        // Arrange
        using var connection = new SQLiteConnection("Data Source=:memory:");
        connection.Open();
        var builder = new QueryBuilder("t").WhereIn("a]b; --", new object[] { 1, 2 });
        using var command = connection.CreateCommand();

        // Act
        var sql = builder.Build();
        builder.ApplyParameters(command);
        var names = command.Parameters.Cast<SQLiteParameter>().Select(p => p.ParameterName.TrimStart('@')).ToList();

        // Assert
        sql.Should().Be("SELECT * FROM [t] WHERE \"a]b; --\" IN (@p_a_b_____0, @p_a_b_____1)");
        names.Should().Equal("p_a_b_____0", "p_a_b_____1");
    }

    [Fact]
    public void InsertBuilder_ColumnWithInjectedText_KeepsParameterNameSafe()
    {
        // Arrange
        var builder = new InsertBuilder("t").Value("a) ; DROP TABLE t; --", 1);

        // Act
        var (sql, parameters) = builder.Build();

        // Assert
        sql.Substring(sql.IndexOf(" VALUES", StringComparison.Ordinal)).Should().NotContain(";");
        parameters.Keys.Should().HaveCount(1);
        parameters.Keys.Single().Should().MatchRegex("^[A-Za-z0-9_]+$");
        sql.Should().EndWith(" VALUES (@" + parameters.Keys.Single() + ")");
    }

    [Fact]
    public void UpdateBuilder_ColumnWithInjectedText_KeepsParameterNameSafe()
    {
        // Arrange
        var builder = new UpdateBuilder("t").Set("a] = 1; DROP TABLE t; --", 1).Where("id = 1");

        // Act
        var (sql, parameters) = builder.Build();

        // Assert
        sql.Should().StartWith("UPDATE [t] SET ");
        sql.Substring(sql.IndexOf(" = @", StringComparison.Ordinal)).Should().NotContain(";");
        parameters.Keys.Should().HaveCount(1);
        parameters.Keys.Single().Should().MatchRegex("^[A-Za-z0-9_]+$");
        sql.Should().EndWith(" WHERE id = 1");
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
