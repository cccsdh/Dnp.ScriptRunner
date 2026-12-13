/*
 * Copyright (c) 2026 Doughnuts Publishing
 * All rights reserved.
 *
 * Author: Doughnuts Publishing
 * Licensed under the MIT License. See LICENSE in project root for license details.
 */

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Dnp.ScriptRunner
{
    /// <summary>
    /// Records which .sql files have been applied to a database (name, SHA-256 checksum, UTC time), so a later run can
    /// skip them. Scripts are keyed by their path relative to the scripts directory, with '/' separators.
    /// </summary>
    internal sealed class ScriptJournal
    {
        // The table name is spliced into SQL, so only plain (optionally schema-qualified) identifiers are accepted
        private static readonly Regex ValidTableName = new(@"^[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)?$", RegexOptions.Compiled);

        private readonly DbExecutorBase _executor;
        private readonly DatabaseProvider _provider;
        private readonly string _table;
        private readonly string _baseDirectory;
        private readonly int _timeout;
        private readonly Dictionary<string, string> _applied = new(ScriptHelpers.PathComparer);

        public ScriptJournal(DbExecutorBase executor, DatabaseProvider provider, string table, string baseDirectory, int timeoutSeconds)
        {
            ValidateTableName(table);
            _executor = executor;
            _provider = provider;
            _table = table;
            _baseDirectory = baseDirectory;
            _timeout = timeoutSeconds;
        }

        public static void ValidateTableName(string table)
        {
            if (!ValidTableName.IsMatch(table))
                throw new ArgumentException($"Invalid journal table name '{table}'. Use letters, digits and underscores, optionally as schema.table.", nameof(table));
        }

        /// <summary>Loads the applied scripts, creating the table first if it is missing and <paramref name="createIfMissing"/> is set.</summary>
        public async Task InitializeAsync(bool createIfMissing, CancellationToken cancellationToken)
        {
            List<object?[]> rows;
            try
            {
                rows = await _executor.QueryAsync($"SELECT ScriptName, Checksum FROM {_table}", _timeout, cancellationToken);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // Most likely the table does not exist yet. A dry run must not change the database, so it treats
                // a missing journal as empty.
                if (!createIfMissing) return;
                await _executor.ExecuteAsync(CreateTableSql(), _timeout, cancellationToken);
                return;
            }

            foreach (var row in rows)
            {
                var name = Convert.ToString(row[0])?.Trim();
                var checksum = Convert.ToString(row[1])?.Trim();
                if (!string.IsNullOrEmpty(name) && checksum != null) _applied[name] = checksum;
            }
        }

        public string KeyFor(string fullPath) => Path.GetRelativePath(_baseDirectory, fullPath).Replace('\\', '/');

        public bool TryGetApplied(string key, out string checksum) => _applied.TryGetValue(key, out checksum!);

        /// <summary>Inserts the journal row. Runs inside the current transaction when there is one.</summary>
        public async Task RecordAsync(string key, string checksum, CancellationToken cancellationToken)
        {
            // Stored as UTC; Unspecified kind because some drivers (Npgsql) reject UTC values for a plain timestamp column
            var appliedAt = DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Unspecified);
            await _executor.ExecuteAsync($"INSERT INTO {_table} (ScriptName, Checksum, AppliedAt) VALUES ({{0}}, {{1}}, {{2}})",
                _timeout, cancellationToken, key, checksum, appliedAt);
            _applied[key] = checksum;
        }

        /// <summary>SHA-256 of the script text, with line endings normalized so a CRLF/LF checkout does not count as a change.</summary>
        public static string Checksum(string content)
        {
            var normalized = content.Replace("\r\n", "\n");
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized))).ToLowerInvariant();
        }

        private string CreateTableSql() => _provider switch
        {
            DatabaseProvider.SqlServer => $"CREATE TABLE {_table} (ScriptName NVARCHAR(400) NOT NULL PRIMARY KEY, Checksum CHAR(64) NOT NULL, AppliedAt DATETIME2 NOT NULL)",
            DatabaseProvider.MySQL => $"CREATE TABLE {_table} (ScriptName VARCHAR(400) NOT NULL PRIMARY KEY, Checksum CHAR(64) NOT NULL, AppliedAt DATETIME(3) NOT NULL)",
            DatabaseProvider.Oracle => $"CREATE TABLE {_table} (ScriptName VARCHAR2(400) NOT NULL PRIMARY KEY, Checksum CHAR(64) NOT NULL, AppliedAt TIMESTAMP NOT NULL)",
            DatabaseProvider.Sqlite => $"CREATE TABLE {_table} (ScriptName TEXT NOT NULL PRIMARY KEY, Checksum TEXT NOT NULL, AppliedAt TEXT NOT NULL)",
            // PostgreSQL and DB2
            _ => $"CREATE TABLE {_table} (ScriptName VARCHAR(400) NOT NULL PRIMARY KEY, Checksum CHAR(64) NOT NULL, AppliedAt TIMESTAMP NOT NULL)"
        };
    }
}
