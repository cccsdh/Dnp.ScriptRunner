/*
 * Copyright (c) 2026 Doughnuts Publishing
 * All rights reserved.
 *
 * Author: Doughnuts Publishing
 * Licensed under the MIT License. See LICENSE in project root for license details.
 */

using System;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Dnp.ScriptRunner
{
    // Distinguishes the handful of literal-formatting rules (booleans, binary, dates) that vary by provider
    enum SqlLiteralProvider
    {
        Generic,
        Postgres,
        Oracle,
        Db2
    }

    static class SqlHelpers
    {
        // Formats a CLR value read from a data reader as a SQL literal suitable for an INSERT statement
        public static string FormatSqlLiteral(object? value, SqlLiteralProvider provider = SqlLiteralProvider.Generic)
        {
            if (value == null || value is DBNull) return "NULL";

            switch (value)
            {
                case bool b:
                    return provider == SqlLiteralProvider.Postgres ? (b ? "TRUE" : "FALSE") : (b ? "1" : "0");
                case byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal:
                    return Convert.ToString(value, CultureInfo.InvariantCulture) ?? "NULL";
                case DateTime dt:
                    var formatted = dt.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
                    return provider == SqlLiteralProvider.Oracle
                        ? $"TO_TIMESTAMP('{formatted}', 'YYYY-MM-DD HH24:MI:SS.FF3')"
                        : $"'{formatted}'";
                case DateTimeOffset dto:
                    return FormatSqlLiteral(dto.DateTime, provider);
                case byte[] bytes:
                    var hex = Convert.ToHexString(bytes);
                    return provider switch
                    {
                        SqlLiteralProvider.Postgres => $"decode('{hex}', 'hex')",
                        SqlLiteralProvider.Oracle => $"HEXTORAW('{hex}')",
                        SqlLiteralProvider.Db2 => $"x'{hex}'",
                        _ => "0x" + hex
                    };
                case Guid g:
                    return $"'{g}'";
                default:
                    var s = value.ToString() ?? string.Empty;
                    return "'" + s.Replace("'", "''") + "'";
            }
        }

        // Splits a script into statements on lines containing only "GO"
        public static IEnumerable<string> SplitStatements(string sql)
        {
            var sb = new StringBuilder();
            using var reader = new StringReader(sql);
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                if (line.Trim().Equals("GO", StringComparison.OrdinalIgnoreCase))
                {
                    var s = sb.ToString().Trim();
                    if (!string.IsNullOrEmpty(s)) yield return s;
                    sb.Clear();
                }
                else
                {
                    sb.AppendLine(line);
                }
            }

            var last = sb.ToString().Trim();
            if (!string.IsNullOrEmpty(last)) yield return last;
        }

        /// <summary>Splits a script into statements according to <paramref name="mode"/>. GO lines always separate batches.</summary>
        public static IEnumerable<string> SplitStatements(string sql, StatementSeparator mode) => mode switch
        {
            StatementSeparator.Semicolon => SplitStatements(sql).SelectMany(batch => ScanStatements(batch, oracle: false)),
            StatementSeparator.OracleSlash => SplitStatements(sql).SelectMany(SplitOnSlashLines).SelectMany(block => ScanStatements(block, oracle: true)),
            _ => SplitStatements(sql)
        };

        // SQL*Plus: a line containing only "/" ends the current block
        private static IEnumerable<string> SplitOnSlashLines(string sql)
        {
            var sb = new StringBuilder();
            using var reader = new StringReader(sql);
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                if (line.Trim() == "/")
                {
                    if (sb.Length > 0) yield return sb.ToString();
                    sb.Clear();
                }
                else
                {
                    sb.AppendLine(line);
                }
            }
            if (sb.Length > 0) yield return sb.ToString();
        }

        // A statement that starts like this is PL/SQL: in Oracle mode it runs to the end of its "/" block, unsplit
        private static readonly Regex PlSqlOpener = new(
            @"\G(DECLARE|BEGIN|CREATE\s+(OR\s+REPLACE\s+)?((NON)?EDITIONABLE\s+)?(PROCEDURE|FUNCTION|PACKAGE|TRIGGER|TYPE|LIBRARY))\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex DollarQuoteTag = new(@"\G\$([A-Za-z_][A-Za-z0-9_]*)?\$", RegexOptions.Compiled);

        // Words after BEGIN that start a transaction rather than a block
        private static readonly HashSet<string> NonBlockBegin = new(StringComparer.OrdinalIgnoreCase)
            { "TRAN", "TRANSACTION", "WORK", "DISTRIBUTED", "DEFERRED", "IMMEDIATE", "EXCLUSIVE" };

        // Words after END that close a construct which did not open a block (END IF, END LOOP, ...)
        private static readonly HashSet<string> NonBlockEnd = new(StringComparer.OrdinalIgnoreCase)
            { "IF", "LOOP", "WHILE", "REPEAT", "FOR" };

        /// <summary>
        /// Splits on ';' outside string literals, quoted identifiers, comments, PostgreSQL dollar-quoted bodies and
        /// BEGIN…END / CASE…END blocks. The separating ';' is dropped. Pieces with no code (only comments) are skipped.
        /// With <paramref name="oracle"/>, q'[...]' literals are recognized and a PL/SQL block runs to the end of the text.
        /// </summary>
        internal static IEnumerable<string> ScanStatements(string sql, bool oracle)
        {
            var results = new List<string>();
            var start = 0;
            var depth = 0;
            var hasCode = false;
            var i = 0;

            void Emit(int end)
            {
                if (hasCode)
                {
                    var piece = sql.Substring(start, end - start).Trim();
                    if (piece.Length > 0) results.Add(piece);
                }
                hasCode = false;
                depth = 0;
            }

            while (i < sql.Length)
            {
                var c = sql[i];
                var next = i + 1 < sql.Length ? sql[i + 1] : '\0';

                if (char.IsWhiteSpace(c)) { i++; continue; }

                // Comments
                if (c == '-' && next == '-')
                {
                    var eol = sql.IndexOf('\n', i);
                    i = eol < 0 ? sql.Length : eol + 1;
                    continue;
                }
                if (c == '/' && next == '*')
                {
                    var close = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    i = close < 0 ? sql.Length : close + 2;
                    continue;
                }

                // In Oracle mode, a statement that opens a PL/SQL unit takes the rest of the block
                if (oracle && !hasCode && PlSqlOpener.IsMatch(sql, i))
                {
                    var piece = sql.Substring(start).Trim();
                    if (piece.Length > 0) results.Add(piece);
                    return results;
                }

                if (c == ';' && depth == 0)
                {
                    Emit(i);
                    start = i + 1;
                    i++;
                    continue;
                }

                hasCode = true;

                // Oracle alternative quoting: q'[...]', q'{...}', q'(...)', q'<...>', q'X...X'
                if (oracle && (c == 'q' || c == 'Q') && next == '\'' && i + 2 < sql.Length && (i == 0 || !IsWordChar(sql[i - 1])))
                {
                    var open = sql[i + 2];
                    var closeChar = open switch { '[' => ']', '{' => '}', '(' => ')', '<' => '>', _ => open };
                    var close = sql.IndexOf(closeChar + "'", i + 3, StringComparison.Ordinal);
                    i = close < 0 ? sql.Length : close + 2;
                    continue;
                }

                // Quoted literals and identifiers
                if (c is '\'' or '"' or '`' or '[')
                {
                    var closeChar = c == '[' ? ']' : c;
                    var j = i + 1;
                    while (j < sql.Length)
                    {
                        if (sql[j] == closeChar)
                        {
                            // A doubled quote is an escaped quote inside the literal
                            if (c != '[' && j + 1 < sql.Length && sql[j + 1] == closeChar) { j += 2; continue; }
                            break;
                        }
                        j++;
                    }
                    i = j + 1;
                    continue;
                }

                // PostgreSQL dollar-quoted bodies: $$...$$ or $tag$...$tag$
                if (c == '$' && (i == 0 || !IsWordChar(sql[i - 1])))
                {
                    var m = DollarQuoteTag.Match(sql, i);
                    if (m.Success)
                    {
                        var close = sql.IndexOf(m.Value, i + m.Length, StringComparison.Ordinal);
                        i = close < 0 ? sql.Length : close + m.Length;
                        continue;
                    }
                }

                // Words: track BEGIN/CASE ... END nesting so ';' inside procedural blocks does not split
                if (IsWordChar(c) && (i == 0 || !IsWordChar(sql[i - 1])))
                {
                    var j = i;
                    while (j < sql.Length && IsWordChar(sql[j])) j++;
                    var word = sql.Substring(i, j - i);

                    if (word.Equals("BEGIN", StringComparison.OrdinalIgnoreCase))
                    {
                        var after = NextToken(sql, j);
                        if (after != ";" && !NonBlockBegin.Contains(after)) depth++;
                    }
                    else if (word.Equals("CASE", StringComparison.OrdinalIgnoreCase))
                    {
                        depth++;
                    }
                    else if (word.Equals("END", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!NonBlockEnd.Contains(NextToken(sql, j)) && depth > 0) depth--;
                    }

                    i = j;
                    continue;
                }

                i++;
            }

            Emit(sql.Length);
            return results;
        }

        private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

        // The next word, or the next single non-space character, after position i ("" at the end of the text)
        private static string NextToken(string sql, int i)
        {
            while (i < sql.Length && char.IsWhiteSpace(sql[i])) i++;
            if (i >= sql.Length) return string.Empty;
            if (!IsWordChar(sql[i])) return sql[i].ToString();
            var j = i;
            while (j < sql.Length && IsWordChar(sql[j])) j++;
            return sql.Substring(i, j - i);
        }
    }
}
