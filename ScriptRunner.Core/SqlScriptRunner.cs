/*
 * Copyright (c) 2026 Doughnuts Publishing
 * All rights reserved.
 *
 * Author: Doughnuts Publishing
 * Licensed under the MIT License. See LICENSE in project root for license details.
 */

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace Dnp.ScriptRunner
{
    /// <summary>
    /// Entry point for running SQL scripts and generating schema scripts from your own code. This is the same engine
    /// the ScriptRunner console application uses for its interactive and command-line modes.
    /// </summary>
    public static class SqlScriptRunner
    {
        /// <summary>Returns the top-level .sql and .txt files in a folder, sorted by name (the order a folder run uses).</summary>
        public static IReadOnlyList<string> GetScriptFiles(string directory)
        {
            return Directory.EnumerateFiles(directory, "*.*", SearchOption.TopDirectoryOnly)
                .Where(f => f.EndsWith(".sql", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => Path.GetFileName(f))
                .ToList();
        }

        /// <summary>
        /// True when <paramref name="name"/> is usable as <see cref="ScriptRunOptions.JournalTable"/>: letters, digits and
        /// underscores, optionally as schema.table.
        /// </summary>
        public static bool IsValidJournalTableName(string? name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            try { ScriptJournal.ValidateTableName(name); return true; }
            catch (ArgumentException) { return false; }
        }

        /// <summary>Parses a provider name such as "PostgreSQL" or "sqlserver" (case-insensitive).</summary>
        public static bool TryParseProvider(string? value, out DatabaseProvider provider) =>
            Enum.TryParse(value, ignoreCase: true, out provider) && Enum.IsDefined(provider);

        /// <summary>
        /// Opens a connection and runs the scripts in <see cref="ScriptRunOptions.Files"/> (or every script in
        /// <see cref="ScriptRunOptions.ScriptDirectory"/>), following .txt script lists and nested <c>&gt;&gt;</c> references.
        /// Statement failures are reported in the result rather than thrown; connection failures and cancellation throw.
        /// </summary>
        public static async Task<ScriptRunResult> RunAsync(ScriptRunOptions options, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(options);
            ValidateOptions(options);

            var files = ResolveFiles(options);
            var run = new RunContext(options, cancellationToken);
            var stopwatch = Stopwatch.StartNew();

            using (run.Executor = await OpenExecutorAsync(options, run, needed: !options.DryRun || options.JournalTable != null))
            {
                if (options.JournalTable != null)
                {
                    run.Journal = new ScriptJournal(run.Executor!, options.Provider, options.JournalTable,
                        options.ScriptDirectory ?? Environment.CurrentDirectory, options.CommandTimeout);
                    await run.Journal.InitializeAsync(createIfMissing: !options.DryRun, cancellationToken);
                }

                var visited = new HashSet<string>(ScriptHelpers.PathComparer);
                foreach (var file in files)
                {
                    if (run.Result.Stopped) break;
                    await ProcessPathAsync(file, visited, run);
                }
            }

            run.Result.Elapsed = stopwatch.Elapsed;
            await run.ReportAsync(ScriptRunEventKind.RunCompleted, CompletionMessage(run, "All selected scripts processed."));
            return run.Result;
        }

        /// <summary>
        /// Opens a connection and runs a block of SQL text (statements separated by lines containing only <c>GO</c>, or as
        /// set by <see cref="ScriptRunOptions.StatementSeparator"/>). Embedded file tags are resolved against
        /// <see cref="ScriptRunOptions.ScriptDirectory"/>, or the current directory. The journal does not apply to inline SQL.
        /// </summary>
        public static async Task<ScriptRunResult> RunSqlAsync(ScriptRunOptions options, string sql, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(options);
            ArgumentNullException.ThrowIfNull(sql);
            ValidateOptions(options);

            var run = new RunContext(options, cancellationToken);
            var stopwatch = Stopwatch.StartNew();

            using (run.Executor = await OpenExecutorAsync(options, run, needed: !options.DryRun))
            {
                await ExecuteFileAsync(sql, string.Empty, options.ScriptDirectory ?? Environment.CurrentDirectory, run, journalEntry: null);
            }

            run.Result.Elapsed = stopwatch.Elapsed;
            await run.ReportAsync(ScriptRunEventKind.RunCompleted, CompletionMessage(run, "SQL processed."));
            return run.Result;
        }

        /// <summary>
        /// Connects to a database and returns a script that recreates its schemas, tables, views, functions, procedures
        /// and triggers, optionally followed by INSERT statements for the existing data.
        /// </summary>
        public static string GenerateSchemaScript(DatabaseProvider provider, string connectionString, bool includeData = false)
        {
            using var executor = CreateExecutor(provider);
            executor.Open(connectionString);

            var script = new StringBuilder(executor.GenerateSchemaScript());
            if (includeData)
            {
                script.AppendLine();
                script.Append(executor.GenerateDataScript());
            }
            return script.ToString();
        }

        internal static DbExecutorBase CreateExecutor(DatabaseProvider provider) => provider switch
        {
            DatabaseProvider.PostgreSQL => new PostgresExecutor(),
            DatabaseProvider.SqlServer => new SqlServerExecutor(),
            DatabaseProvider.Sqlite => new SqliteExecutor(),
            DatabaseProvider.MySQL => new MySqlExecutor(),
            DatabaseProvider.Oracle => new OracleExecutor(),
            DatabaseProvider.DB2 => CreateDb2Executor(),
            _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, "Unsupported database provider")
        };

        // Kept separate so the IBM.Data.Db2 assembly is only loaded when DB2 is actually used; hosts that never use
        // DB2 don't need to reference the IBM driver package.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static DbExecutorBase CreateDb2Executor() => new Db2Executor();

        private static void ValidateOptions(ScriptRunOptions options)
        {
            if (options.CommandTimeout < 0)
                throw new ArgumentOutOfRangeException(nameof(options), options.CommandTimeout, "CommandTimeout cannot be negative.");
            if (options.JournalTable != null)
                ScriptJournal.ValidateTableName(options.JournalTable);
        }

        // Opens the connection when the run needs one (a dry run without a journal does not)
        private static async Task<DbExecutorBase?> OpenExecutorAsync(ScriptRunOptions options, RunContext run, bool needed)
        {
            if (!needed) return null;

            var executor = CreateExecutor(options.Provider);
            try
            {
                await executor.OpenAsync(options.ConnectionString, run.CancellationToken);
            }
            catch
            {
                executor.Dispose();
                throw;
            }
            await run.ReportAsync(ScriptRunEventKind.ConnectionOpened, "Connection opened.");

            if (options.TransactionPerFile && !options.DryRun && !executor.SupportsTransactionalDdl)
                await run.ReportAsync(ScriptRunEventKind.Warning,
                    $"{options.Provider} commits DDL implicitly: CREATE/ALTER/DROP statements cannot be rolled back by the per-file transaction.");

            return executor;
        }

        private static string CompletionMessage(RunContext run, string completed)
        {
            if (run.Result.Stopped) return "Run stopped.";
            return run.Options.DryRun ? $"Dry run complete: {run.Result.StatementsPlanned} statement(s) planned, nothing executed." : completed;
        }

        private static List<string> ResolveFiles(ScriptRunOptions options)
        {
            if (options.Files.Count > 0)
                return options.Files.Select(f => ScriptHelpers.ResolvePath(f, options.ScriptDirectory ?? Environment.CurrentDirectory)).ToList();

            if (string.IsNullOrWhiteSpace(options.ScriptDirectory))
                throw new ArgumentException("Set ScriptDirectory, Files, or both.", nameof(options));
            if (!Directory.Exists(options.ScriptDirectory))
                throw new DirectoryNotFoundException($"Scripts directory not found: {options.ScriptDirectory}");

            return GetScriptFiles(options.ScriptDirectory).Select(Path.GetFullPath).ToList();
        }

        private static async Task ProcessPathAsync(string filePath, HashSet<string> visited, RunContext run)
        {
            run.CancellationToken.ThrowIfCancellationRequested();

            if (!File.Exists(filePath))
            {
                await run.ReportAsync(ScriptRunEventKind.Warning, $"File not found: {filePath}", filePath);
                return;
            }

            if (!visited.Add(filePath)) return;

            var ext = Path.GetExtension(filePath) ?? string.Empty;
            if (ext.Equals(".sql", StringComparison.OrdinalIgnoreCase))
            {
                await ProcessSqlFileAsync(filePath, run);
                return;
            }

            if (ext.Equals(".txt", StringComparison.OrdinalIgnoreCase))
            {
                await run.ReportAsync(ScriptRunEventKind.ListFileStarted, $"Processing list file: {Path.GetFileName(filePath)}", filePath);

                var lines = await File.ReadAllLinesAsync(filePath, run.CancellationToken);
                foreach (var raw in lines)
                {
                    if (run.Result.Stopped) return;
                    run.CancellationToken.ThrowIfCancellationRequested();
                    // '#' and '--' comments document the list; they are never treated as file names
                    var line = ScriptHelpers.StripListComment(raw);
                    if (line.Length == 0) continue;

                    if (line.StartsWith(">>"))
                    {
                        var referenced = line.Substring(2).Trim();
                        var referencedFull = ScriptHelpers.ResolvePath(referenced, Path.GetDirectoryName(filePath));
                        await run.ReportAsync(ScriptRunEventKind.NestedListReference, $"Nested list reference: {referencedFull}", referencedFull);
                        await ProcessPathAsync(referencedFull, visited, run);
                    }
                    else
                    {
                        var candidate = ScriptHelpers.ResolvePath(line, Path.GetDirectoryName(filePath));
                        var candidateExt = Path.GetExtension(candidate) ?? string.Empty;
                        if (candidateExt.Equals(".sql", StringComparison.OrdinalIgnoreCase) || candidateExt.Equals(".txt", StringComparison.OrdinalIgnoreCase) || File.Exists(candidate))
                        {
                            await ProcessPathAsync(candidate, visited, run);
                        }
                        else
                        {
                            await run.ReportAsync(ScriptRunEventKind.Warning, $"Ignored line (not a file): {line} in {Path.GetFileName(filePath)}", filePath);
                        }
                    }
                }
                return;
            }

            await run.ReportAsync(ScriptRunEventKind.Warning, $"Unsupported file type: {filePath}", filePath);
        }

        private static async Task ProcessSqlFileAsync(string filePath, RunContext run)
        {
            var fileName = Path.GetFileName(filePath);
            var content = await File.ReadAllTextAsync(filePath, run.CancellationToken);

            (string Key, string Checksum)? journalEntry = null;
            if (run.Journal != null)
            {
                var key = run.Journal.KeyFor(filePath);
                var checksum = ScriptJournal.Checksum(content);

                if (run.Journal.TryGetApplied(key, out var appliedChecksum))
                {
                    run.Result.SkippedFilesList.Add(filePath);
                    if (string.Equals(appliedChecksum, checksum, StringComparison.OrdinalIgnoreCase))
                    {
                        await run.ReportAsync(ScriptRunEventKind.FileSkipped, $"Skipping {fileName}: already applied.", filePath);
                        return;
                    }

                    var message = $"{key} has changed since it was applied (checksum mismatch).";
                    if (run.Options.JournalMismatch == JournalMismatchAction.Warn)
                    {
                        await run.ReportAsync(ScriptRunEventKind.Warning, $"{message} Skipped.", filePath);
                        return;
                    }

                    // A changed migration means the database and the scripts disagree: stop rather than guess
                    var failure = new ScriptStatementResult(filePath, 0, 0, string.Empty, message);
                    run.Result.FailuresList.Add(failure);
                    run.Result.Stopped = true;
                    await run.ReportAsync(ScriptRunEventKind.StatementFailed, $"ERROR {message}", filePath, failure);
                    return;
                }

                journalEntry = (key, checksum);
            }

            await run.ReportAsync(ScriptRunEventKind.SqlFileStarted, $"Executing SQL file: {fileName}", filePath);
            run.Result.ExecutedFilesList.Add(filePath);
            await ExecuteFileAsync(content, filePath, Path.GetDirectoryName(filePath) ?? string.Empty, run, journalEntry);
        }

        // Runs one file's statements, inside a transaction when TransactionPerFile is set, and journals the file when
        // every statement succeeded.
        private static async Task ExecuteFileAsync(string content, string filePath, string baseDir, RunContext run, (string Key, string Checksum)? journalEntry)
        {
            var executor = run.Executor;
            var useTransaction = run.Options.TransactionPerFile && !run.Options.DryRun && executor != null;
            var failuresBefore = run.Result.FailuresList.Count;
            var label = string.IsNullOrEmpty(filePath) ? "inline SQL" : Path.GetFileName(filePath);

            if (useTransaction) await executor!.BeginTransactionAsync(run.CancellationToken);
            try
            {
                await ExecuteStatementsAsync(content, filePath, baseDir, run);

                if (journalEntry is { } entry && !run.Options.DryRun && run.Result.FailuresList.Count == failuresBefore)
                {
                    try
                    {
                        await run.Journal!.RecordAsync(entry.Key, entry.Checksum, run.CancellationToken);
                    }
                    catch (Exception ex) when (!run.CancellationToken.IsCancellationRequested)
                    {
                        var failure = ScriptStatementResult.Failed(filePath, 0, 0, string.Empty, new InvalidOperationException($"Could not record {entry.Key} in the journal: {ex.Message}", ex));
                        await HandleFailureAsync(failure, "Journal", run);
                    }
                }

                if (useTransaction)
                {
                    if (run.Result.FailuresList.Count > failuresBefore)
                    {
                        await executor!.RollbackAsync();
                        await ReportRollbackAsync(filePath, label, run);
                    }
                    else
                    {
                        await executor!.CommitAsync(run.CancellationToken);
                        await run.ReportAsync(ScriptRunEventKind.TransactionCommitted, $"Committed {label}.", filePath);
                    }
                }
            }
            catch when (useTransaction && executor!.InTransaction)
            {
                // Cancellation or a connection failure: undo the partial file, then let the exception propagate
                try
                {
                    await executor.RollbackAsync();
                    await ReportRollbackAsync(filePath, label, run);
                }
                catch (Exception rollbackError)
                {
                    await run.ReportAsync(ScriptRunEventKind.Warning, $"Rollback of {label} failed: {rollbackError.Message}", filePath);
                }
                throw;
            }
        }

        private static async Task ReportRollbackAsync(string filePath, string label, RunContext run)
        {
            if (!string.IsNullOrEmpty(filePath)) run.Result.RolledBackFilesList.Add(filePath);
            await run.ReportAsync(ScriptRunEventKind.TransactionRolledBack, $"Rolled back {label}.", filePath);
        }

        private static async Task ExecuteStatementsAsync(string content, string filePath, string baseDir, RunContext run)
        {
            var options = run.Options;
            var statements = SqlHelpers.SplitStatements(content, options.StatementSeparator).ToList();
            var markers = options.EmbeddedFileMarkers ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            for (var i = 0; i < statements.Count; i++)
            {
                run.CancellationToken.ThrowIfCancellationRequested();
                var sql = statements[i];
                var label = $"Statement {i + 1}/{statements.Count}";

                // Substitute $(variables), then embedded file tags. A missing variable or a missing/invalid embedded
                // file fails the statement (through the normal error policy) rather than sending broken SQL.
                bool isWorkflowUpsert;
                try
                {
                    if (options.Variables != null)
                        sql = ScriptHelpers.ReplaceVariables(sql, options.Variables);

                    // Decided before the tags are replaced: afterwards the statement no longer contains them
                    isWorkflowUpsert = options.EnableWorkflowUpsert
                        && sql.IndexOf("INSERT INTO Workflows", StringComparison.OrdinalIgnoreCase) >= 0
                        && ScriptHelpers.TryExtractEmbeddedFileTag(sql, markers, out _, out _, out _, out _);

                    sql = ScriptHelpers.ReplaceEmbeddedTags(sql, baseDir, markers, options.EnableEmbeddedTypeDetection);
                }
                catch (Exception ex) when (ex is EmbeddedFileException or ScriptVariableException)
                {
                    if (await HandleFailureAsync(ScriptStatementResult.Failed(filePath, i + 1, statements.Count, sql, ex), label, run))
                        return;
                    continue;
                }

                if (options.DryRun)
                {
                    run.Result.StatementsPlanned++;
                    await run.ReportAsync(ScriptRunEventKind.StatementPlanned, $"PLAN {label}", filePath,
                        new ScriptStatementResult(filePath, i + 1, statements.Count, sql, null));
                    continue;
                }

                ExecResult res;
                if (isWorkflowUpsert)
                {
                    if (!TryBuildWorkflowRecord(sql, out var record, out var parseError))
                    {
                        var failure = ScriptStatementResult.Failed(filePath, i + 1, statements.Count, sql, new FormatException(parseError));
                        if (await HandleFailureAsync(failure, label, run)) return;
                        continue;
                    }

                    label = $"Upsert workflow '{record.Name}'";
                    res = await run.Executor!.ExecuteUpsertWorkflowAsync(record, options.CommandTimeout, run.CancellationToken);
                }
                else
                {
                    res = await run.Executor!.ExecuteNonQueryAsync(sql, options.CommandTimeout, run.CancellationToken);
                }

                if (res.Succeeded)
                {
                    run.Result.StatementsSucceeded++;
                    await run.ReportAsync(ScriptRunEventKind.StatementSucceeded, $"OK {label}", filePath,
                        new ScriptStatementResult(filePath, i + 1, statements.Count, sql, null));
                    continue;
                }

                var result = ScriptStatementResult.Failed(filePath, i + 1, statements.Count, sql, res.Error!, res.ErrorCode);
                if (await HandleFailureAsync(result, label, run))
                    return;
            }
        }

        // Parses an INSERT INTO Workflows statement whose embedded JSON has already been inlined
        private static bool TryBuildWorkflowRecord(string sql, out WorkflowRecord record, out string error)
        {
            record = null!;
            var parsed = ScriptHelpers.ParseWorkflowInsert(sql);
            if (parsed == null)
            {
                error = "Unable to parse INSERT INTO Workflows statement values.";
                return false;
            }

            // Best-effort: the JSON definition spans the first '{' to the last '}'
            var jsonStart = sql.IndexOf('{');
            var jsonEnd = sql.LastIndexOf('}');
            if (jsonStart < 0 || jsonEnd <= jsonStart)
            {
                error = $"Unable to extract JSON content for workflow '{parsed.Name}'.";
                return false;
            }

            string json;
            try
            {
                // The literal was SQL-escaped when the tag was inlined; undo that before parsing
                using var doc = JsonDocument.Parse(sql.Substring(jsonStart, jsonEnd - jsonStart + 1).Replace("''", "'"));
                json = JsonSerializer.Serialize(doc.RootElement);
            }
            catch (JsonException ex)
            {
                error = $"Failed to parse JSON content for workflow '{parsed.Name}': {ex.Message}";
                return false;
            }

            // Unspecified kind: some drivers (Npgsql) reject UTC values for a plain timestamp column
            static DateTime Normalize(DateTime? value) => DateTime.SpecifyKind(value ?? DateTime.UtcNow, DateTimeKind.Unspecified);

            record = new WorkflowRecord(parsed.Name, json, parsed.IsProduction, parsed.IsActive, parsed.IsValid,
                Normalize(parsed.CreatedAt), Normalize(parsed.UpdatedAt), parsed.Version);
            error = string.Empty;
            return true;
        }

        // Records a failed statement and asks the error policy what to do. Returns true when the current file should
        // stop executing (SkipFile or Stop; Stop also marks the whole run as stopped).
        private static async Task<bool> HandleFailureAsync(ScriptStatementResult result, string label, RunContext run)
        {
            run.Result.FailuresList.Add(result);
            var code = result.ErrorCode != null ? $" [{result.ErrorCode}]" : string.Empty;
            await run.ReportAsync(ScriptRunEventKind.StatementFailed, $"ERROR {label}{code}: {result.Error}", result.FilePath, result);

            var action = run.Options.OnError?.Invoke(result) ?? run.Options.ErrorAction;
            if (action == ScriptErrorAction.Stop)
            {
                run.Result.Stopped = true;
                return true;
            }
            return action == ScriptErrorAction.SkipFile;
        }

        // Per-run state shared by the recursive file walk
        private sealed class RunContext
        {
            public RunContext(ScriptRunOptions options, CancellationToken cancellationToken)
            {
                Options = options;
                CancellationToken = cancellationToken;
            }

            public ScriptRunOptions Options { get; }
            public CancellationToken CancellationToken { get; }
            public ScriptRunResult Result { get; } = new();
            /// <summary>Null only for a dry run without a journal, which never touches the database.</summary>
            public DbExecutorBase? Executor { get; set; }
            public ScriptJournal? Journal { get; set; }

            public async Task ReportAsync(ScriptRunEventKind kind, string message, string? filePath = null, ScriptStatementResult? statement = null)
            {
                var evt = new ScriptRunEvent(kind, message, filePath, statement);
                Options.OnEvent?.Invoke(evt);
                if (Options.Log != null)
                    await Options.Log.WriteLineAsync($"[{evt.Timestamp:yyyy-MM-dd HH:mm:ss}] {message}");
            }
        }
    }
}
