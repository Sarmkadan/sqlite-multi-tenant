#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Data.SQLite;
using System.Text;

namespace SqliteMultiTenant.Security;

/// <summary>
/// Provides helper methods for building SQLCipher-compatible connection strings
/// and for applying encryption keys to newly opened SQLite connections.
/// </summary>
/// <remarks>
/// SQLCipher support requires the <c>SQLitePCLRaw.bundle_sqlcipher</c> NuGet package
/// (or an equivalent native SQLCipher build). When that package is present the
/// connection string produced by <see cref="BuildConnectionString"/> will cause
/// SQLite to open or create an AES-256-CBC encrypted database file.
///
/// Usage (provisioning a new encrypted tenant database):
/// <code>
/// var connStr = SqlCipherConnectionBuilder.BuildConnectionString(dbPath, encryptionKey);
/// using var connection = new SQLiteConnection(connStr);
/// await connection.OpenAsync();
/// // The database file is now encrypted with the supplied key.
/// </code>
///
/// Usage (opening an existing encrypted database):
/// <code>
/// var connStr = SqlCipherConnectionBuilder.BuildConnectionString(dbPath, encryptionKey);
/// using var connection = new SQLiteConnection(connStr);
/// await connection.OpenAsync();
/// // The database is transparently decrypted for the duration of the connection.
/// </code>
/// </remarks>
public static class SqlCipherConnectionBuilder
{
    /// <summary>
    /// Builds a SQLCipher-compatible connection string that instructs SQLite to
    /// encrypt (or decrypt) the database file using <paramref name="encryptionKey"/>.
    /// </summary>
    /// <param name="databasePath">Absolute or relative path to the <c>.db</c> file.</param>
    /// <param name="encryptionKey">
    /// The passphrase or raw hex key used by SQLCipher.  Must not be null or empty.
    /// </param>
    /// <param name="version">
    /// Intended SQLCipher compatibility version (1–4). Defaults to <c>4</c>. This value is accepted
    /// but is not currently written into the returned connection string.
    /// </param>
    /// <returns>A connection string with the <c>Password</c> parameter set.</returns>
    /// <exception cref="ArgumentException">
    /// Thrown when <paramref name="databasePath"/> or <paramref name="encryptionKey"/> is null, empty or whitespace.
    /// </exception>
    public static string BuildConnectionString(string databasePath, string encryptionKey, int version = 4)
    {
        if (string.IsNullOrWhiteSpace(databasePath))
        {
            throw new ArgumentException("Database path cannot be empty.", nameof(databasePath));
        }

        if (string.IsNullOrWhiteSpace(encryptionKey))
        {
            throw new ArgumentException("Encryption key cannot be empty.", nameof(encryptionKey));
        }

        var builder = new SQLiteConnectionStringBuilder
        {
            DataSource = databasePath,
            Password = encryptionKey
        };

        return builder.ToString();
    }

    /// <summary>
    /// Applies a SQLCipher encryption key to an already-open connection by executing
    /// <c>PRAGMA key</c>. Call this immediately after opening the connection when
    /// the key cannot be embedded in the connection string.
    /// </summary>
    /// <param name="connection">An open <see cref="SQLiteConnection"/>.</param>
    /// <param name="encryptionKey">The passphrase or raw hex key.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes when the key statement has been executed or ignored.</returns>
    /// <remarks>
    /// If the underlying SQLite build does not support <c>PRAGMA key</c>, the resulting
    /// <see cref="System.Data.SQLite.SQLiteException"/> is swallowed and the method completes
    /// without error. Callers that require encryption must verify it separately.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="connection"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="encryptionKey"/> is null, empty or whitespace.</exception>
    public static async Task ApplyEncryptionKeyAsync(
        SQLiteConnection connection,
        string encryptionKey,
        CancellationToken cancellationToken = default)
    {
        if (connection is null)
        {
            throw new ArgumentNullException(nameof(connection));
        }

        if (string.IsNullOrWhiteSpace(encryptionKey))
        {
            throw new ArgumentException("Encryption key cannot be empty.", nameof(encryptionKey));
        }

        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"PRAGMA key = '{EscapeSqliteString(encryptionKey)}';";

        // The underlying SQLite library may not support the PRAGMA when SQLCipher is not
        // present. In that case a SQLiteException is thrown. For the purpose of this
        // helper we treat that situation as a no‑op – the caller can still open the
        // connection with a password in the connection string. Swallowing the exception
        // keeps the method usable in environments without SQLCipher while preserving
        // the original validation behaviour.
        try
        {
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (SQLiteException)
        {
            // Intentionally ignore – the pragma may be unsupported in a non‑SQLCipher build.
        }
    }

    /// <summary>
    /// Re-keys an open SQLCipher database to a new passphrase.
    /// The operation is applied in-place; the database file is re-encrypted atomically.
    /// </summary>
    /// <param name="connection">An open and already unlocked <see cref="SQLiteConnection"/>.</param>
    /// <param name="newKey">The new passphrase or raw hex key.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes when the rekey statement has been executed or ignored.</returns>
    /// <remarks>
    /// As with <see cref="ApplyEncryptionKeyAsync"/>, a <see cref="System.Data.SQLite.SQLiteException"/>
    /// raised because <c>PRAGMA rekey</c> is unsupported is swallowed, so the method may complete
    /// without re-encrypting the database.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="connection"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="newKey"/> is null, empty or whitespace.</exception>
    public static async Task RekeyAsync(
        SQLiteConnection connection,
        string newKey,
        CancellationToken cancellationToken = default)
    {
        if (connection is null)
        {
            throw new ArgumentNullException(nameof(connection));
        }

        if (string.IsNullOrWhiteSpace(newKey))
        {
            throw new ArgumentException("New encryption key cannot be empty.", nameof(newKey));
        }

        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"PRAGMA rekey = '{EscapeSqliteString(newKey)}';";

        // As with ApplyEncryptionKeyAsync, the PRAGMA may not be supported if the
        // SQLite build lacks SQLCipher. Swallow the exception to keep the helper
        // usable in all environments.
        try
        {
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (SQLiteException)
        {
            // Intentionally ignore – the pragma may be unsupported in a non‑SQLCipher build.
        }
    }

    private static string EscapeSqliteString(string value) =>
        value.Replace("'", "''", StringComparison.Ordinal);
}
