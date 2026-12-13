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

namespace Dnp.ScriptRunner
{
    /// <summary>The database engines ScriptRunner can connect to.</summary>
    public enum DatabaseProvider
    {
        PostgreSQL,
        SqlServer,
        Sqlite,
        MySQL,
        Oracle,
        DB2
    }

    /// <summary>What to do after a statement fails.</summary>
    public enum ScriptErrorAction
    {
        /// <summary>Carry on with the next statement.</summary>
        Continue,
        /// <summary>Skip the remaining statements in the current .sql file and move on to the next file.</summary>
        SkipFile,
        /// <summary>Stop the whole run. <see cref="ScriptRunResult.Stopped"/> is set on the result.</summary>
        Stop
    }

    /// <summary>How a script is split into the statements (batches) sent to the database one at a time.</summary>
    public enum StatementSeparator
    {
        /// <summary>Split only on lines containing just <c>GO</c>. Everything between is sent as one batch. The default.</summary>
        GoOnly,
        /// <summary>
        /// Also split on <c>;</c> outside quotes, comments, dollar-quoted bodies and BEGIN…END/CASE…END blocks.
        /// For drivers that accept one statement per command.
        /// </summary>
        Semicolon,
        /// <summary>
        /// Oracle SQL*Plus style: a line containing just <c>/</c> ends a PL/SQL block; plain SQL is split on <c>;</c>,
        /// with the trailing semicolon removed (Oracle rejects it).
        /// </summary>
        OracleSlash
    }

    /// <summary>What to do when a script already recorded in the journal has changed since it was applied.</summary>
    public enum JournalMismatchAction
    {
        /// <summary>Report a warning and skip the script.</summary>
        Warn,
        /// <summary>Record a failure and stop the run.</summary>
        Fail
    }

    /// <summary>Settings for a single <see cref="SqlScriptRunner.RunAsync"/> call.</summary>
    public sealed class ScriptRunOptions
    {
        public ScriptRunOptions(DatabaseProvider provider, string connectionString)
        {
            Provider = provider;
            ConnectionString = connectionString ?? throw new ArgumentNullException(nameof(connectionString));
        }

        /// <summary>Database engine to run against.</summary>
        public DatabaseProvider Provider { get; }

        /// <summary>Provider-specific ADO.NET connection string.</summary>
        public string ConnectionString { get; }

        /// <summary>
        /// Folder that holds the scripts. Relative entries in <see cref="Files"/> are resolved against it. When
        /// <see cref="Files"/> is empty, every top-level .sql and .txt file in this folder is run in name order.
        /// For <see cref="SqlScriptRunner.RunSqlAsync"/> it is the base folder for embedded file tags.
        /// </summary>
        public string? ScriptDirectory { get; set; }

        /// <summary>.sql scripts and .txt script lists to run, in order. Absolute or relative to <see cref="ScriptDirectory"/>.</summary>
        public IList<string> Files { get; set; } = new List<string>();

        /// <summary>Action taken when a statement fails and <see cref="OnError"/> is not set. Defaults to <see cref="ScriptErrorAction.Stop"/>.</summary>
        public ScriptErrorAction ErrorAction { get; set; } = ScriptErrorAction.Stop;

        /// <summary>Optional callback that decides, per failed statement, how the run proceeds. Overrides <see cref="ErrorAction"/>.</summary>
        public Func<ScriptStatementResult, ScriptErrorAction>? OnError { get; set; }

        /// <summary>Optional callback raised for each progress event (file started, statement succeeded/failed, warnings).</summary>
        public Action<ScriptRunEvent>? OnEvent { get; set; }

        /// <summary>Optional writer that receives a timestamped line for every event, e.g. a StreamWriter for a run log file.</summary>
        public TextWriter? Log { get; set; }

        /// <summary>Embedded file marker tags (tag to type). Null or empty uses <see cref="ScriptHelpers.DefaultMarkers"/>.</summary>
        public Dictionary<string, string>? EmbeddedFileMarkers { get; set; }

        /// <summary>When true, &lt;DnPTxt&gt; embedded files that contain JSON or XML are detected and normalized as such.</summary>
        public bool EnableEmbeddedTypeDetection { get; set; } = true;

        /// <summary>Seconds each statement may run before it times out. Defaults to 1800 (30 minutes); 0 means no limit.</summary>
        public int CommandTimeout { get; set; } = 1800;

        /// <summary>
        /// Values for <c>$(Name)</c> tokens in scripts. When set (even empty), every <c>$(Name)</c> token is replaced,
        /// falling back to the environment variable of the same name; an unknown name fails the statement.
        /// When null (the default) scripts are sent unchanged.
        /// </summary>
        public IDictionary<string, string>? Variables { get; set; }

        /// <summary>
        /// Run each .sql file in its own transaction: committed when every statement succeeds, rolled back otherwise.
        /// MySQL and Oracle commit DDL implicitly, so CREATE/ALTER/DROP cannot be rolled back there.
        /// </summary>
        public bool TransactionPerFile { get; set; }

        /// <summary>
        /// Resolve files, variables and embedded tags and report each statement (<see cref="ScriptRunEventKind.StatementPlanned"/>)
        /// without executing anything. No connection is opened unless <see cref="JournalTable"/> is set.
        /// </summary>
        public bool DryRun { get; set; }

        /// <summary>
        /// Name of a table (optionally schema-qualified) that records each applied .sql file with a checksum. Files already
        /// recorded are skipped on later runs. The table is created if missing. Null (the default) disables the journal.
        /// </summary>
        public string? JournalTable { get; set; }

        /// <summary>What to do when a journaled script has changed since it was applied. Defaults to <see cref="JournalMismatchAction.Fail"/>.</summary>
        public JournalMismatchAction JournalMismatch { get; set; } = JournalMismatchAction.Fail;

        /// <summary>How scripts are split into statements. Defaults to <see cref="Dnp.ScriptRunner.StatementSeparator.GoOnly"/>.</summary>
        public StatementSeparator StatementSeparator { get; set; } = StatementSeparator.GoOnly;

        /// <summary>
        /// Treat <c>INSERT INTO Workflows ... VALUES (...)</c> statements that use an embedded file tag as an upsert keyed
        /// on Name (update if the row exists, insert otherwise). Off by default.
        /// </summary>
        public bool EnableWorkflowUpsert { get; set; }
    }
}
