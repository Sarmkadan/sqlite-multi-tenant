#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// ===========================================================================

using System;
using System.Collections.Generic;
using System.Text;

namespace SqliteMultiTenant.Utilities;

/// <summary>
/// Quotes SQL identifiers and derives safe parameter names from them for SQL text built from untrusted names.
/// </summary>
internal static class SqlIdentifier
{
    /// <summary>
    /// Quotes an identifier so that it is always parsed by SQLite as a single name.
    /// Names without ']' are wrapped in square brackets; names containing ']' are wrapped in double quotes
    /// with embedded double quotes doubled, because SQLite has no escape sequence inside [...].
    /// </summary>
    /// <param name="name">The identifier to quote.</param>
    /// <returns>The quoted identifier.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="name"/> is null.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="name"/> is empty or contains a NUL character.</exception>
    public static string Quote(string name)
    {
        if (name is null)
        {
            throw new ArgumentNullException(nameof(name));
        }

        if (name.Length == 0)
        {
            throw new ArgumentException("Identifier cannot be empty", nameof(name));
        }

        if (name.IndexOf('\0') >= 0)
        {
            throw new ArgumentException("Identifier cannot contain NUL characters", nameof(name));
        }

        if (name.IndexOf(']') < 0)
        {
            return "[" + name + "]";
        }

        return "\"" + name.Replace("\"", "\"\"") + "\"";
    }

    /// <summary>
    /// Returns the parameter names for the given column names. Names made only of ASCII letters, digits and
    /// underscores are used unchanged; any other name is sanitised to that character set and suffixed with an
    /// index so that the result is unique within the list.
    /// </summary>
    /// <param name="columns">The column names, in the order they appear in the SQL text.</param>
    /// <returns>One parameter name per column, in the same order.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="columns"/> is null.</exception>
    public static IReadOnlyList<string> ToParameterNames(IReadOnlyList<string> columns)
    {
        if (columns is null)
        {
            throw new ArgumentNullException(nameof(columns));
        }

        var names = new string[columns.Count];
        var used = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < columns.Count; i++)
        {
            if (IsPlainName(columns[i]))
            {
                names[i] = columns[i];
                used.Add(columns[i]);
            }
        }

        for (var i = 0; i < columns.Count; i++)
        {
            if (names[i] is not null)
            {
                continue;
            }

            var sanitised = Sanitise(columns[i]);
            var index = i;
            string candidate;
            do
            {
                candidate = sanitised + "_" + index;
                index++;
            }
            while (!used.Add(candidate));

            names[i] = candidate;
        }

        return names;
    }

    /// <summary>
    /// Builds a parameter name from a prefix and an index, sanitising the prefix to ASCII letters, digits and underscores.
    /// </summary>
    /// <param name="prefix">The text the parameter name is derived from, typically a column name.</param>
    /// <param name="index">A distinguishing index appended to the name.</param>
    /// <returns>A parameter name of the form {sanitised prefix}_{index}.</returns>
    public static string ToParameterName(string prefix, int index)
    {
        return Sanitise(prefix ?? string.Empty) + "_" + index;
    }

    private static bool IsPlainName(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        foreach (var c in name)
        {
            if (!IsPlainChar(c))
            {
                return false;
            }
        }

        return true;
    }

    private static string Sanitise(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            sb.Append(IsPlainChar(c) ? c : '_');
        }

        return sb.ToString();
    }

    private static bool IsPlainChar(char c)
    {
        return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_';
    }
}
