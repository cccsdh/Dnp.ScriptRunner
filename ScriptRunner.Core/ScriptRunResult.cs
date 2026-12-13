/*
 * Copyright (c) 2026 Doughnuts Publishing
 * All rights reserved.
 *
 * Author: Doughnuts Publishing
 * Licensed under the MIT License. See LICENSE in project root for license details.
 */

using System;
using System.Collections.Generic;

namespace Dnp.ScriptRunner
{
    /// <summary>Kinds of progress event reported through <see cref="ScriptRunOptions.OnEvent"/>.</summary>
    public enum ScriptRunEventKind
    {
        ConnectionOpened,
        SqlFileStarted,
        ListFileStarted,
        NestedListReference,
        StatementSucceeded,
        StatementFailed,
        Warning,
        RunCompleted,
        /// <summary>A .sql file was skipped because the journal shows it was already applied.</summary>
        FileSkipped,
        /// <summary>Dry run: the statement that would have been executed (see <see cref="ScriptRunEvent.Statement"/>).</summary>
        StatementPlanned,
        /// <summary>A file's transaction was committed (<see cref="ScriptRunOptions.TransactionPerFile"/>).</summary>
        TransactionCommitted,
        /// <summary>A file's transaction was rolled back after a failure or cancellation.</summary>
        TransactionRolledBack
    }

    /// <summary>A single progress event raised while a run is in progress.</summary>
    public sealed class ScriptRunEvent
    {
        internal ScriptRunEvent(ScriptRunEventKind kind, string message, string? filePath = null, ScriptStatementResult? statement = null)
        {
            Kind = kind;
            Message = message;
            FilePath = filePath;
            Statement = statement;
        }

        public ScriptRunEventKind Kind { get; }
        public string Message { get; }
        public string? FilePath { get; }
        /// <summary>Set for <see cref="ScriptRunEventKind.StatementSucceeded"/> and <see cref="ScriptRunEventKind.StatementFailed"/>.</summary>
        public ScriptStatementResult? Statement { get; }
        public DateTime Timestamp { get; } = DateTime.Now;
    }

    /// <summary>The outcome of one statement.</summary>
    public sealed class ScriptStatementResult
    {
        internal ScriptStatementResult(string filePath, int statementNumber, int statementCount, string sql, string? error,
            string? errorCode = null, Exception? exception = null)
        {
            FilePath = filePath;
            StatementNumber = statementNumber;
            StatementCount = statementCount;
            Sql = sql;
            Error = error;
            ErrorCode = errorCode;
            Exception = exception;
        }

        internal static ScriptStatementResult Failed(string filePath, int statementNumber, int statementCount, string sql, Exception ex, string? errorCode = null) =>
            new(filePath, statementNumber, statementCount, sql, ex.Message, errorCode, ex);

        /// <summary>Script file the statement came from (empty for inline SQL).</summary>
        public string FilePath { get; }
        /// <summary>1-based position of the statement within its file.</summary>
        public int StatementNumber { get; }
        public int StatementCount { get; }
        /// <summary>The statement as sent to the database, after embedded file tags were replaced.</summary>
        public string Sql { get; }
        /// <summary>The database error message, or null on success.</summary>
        public string? Error { get; }
        /// <summary>
        /// Provider error code when the database reported one: the error number for SQL Server, MySQL and SQLite,
        /// ORA-nnnnn for Oracle, the SQLSTATE for PostgreSQL and DB2.
        /// </summary>
        public string? ErrorCode { get; }
        /// <summary>The exception behind the failure, when there was one.</summary>
        public Exception? Exception { get; }
        public bool Succeeded => Error == null;
    }

    /// <summary>Summary of a completed run.</summary>
    public sealed class ScriptRunResult
    {
        internal List<string> ExecutedFilesList { get; } = new();
        internal List<ScriptStatementResult> FailuresList { get; } = new();
        internal List<string> SkippedFilesList { get; } = new();
        internal List<string> RolledBackFilesList { get; } = new();

        /// <summary>True when every statement succeeded and the run was not stopped.</summary>
        public bool Success => StatementsFailed == 0 && !Stopped;
        public int StatementsSucceeded { get; internal set; }
        public int StatementsFailed => FailuresList.Count;
        /// <summary>True when an error handler returned <see cref="ScriptErrorAction.Stop"/>.</summary>
        public bool Stopped { get; internal set; }
        /// <summary>Full paths of the .sql files that were executed, in order.</summary>
        public IReadOnlyList<string> ExecutedFiles => ExecutedFilesList;
        public IReadOnlyList<ScriptStatementResult> Failures => FailuresList;
        /// <summary>Full paths of .sql files skipped because the journal shows they were already applied.</summary>
        public IReadOnlyList<string> SkippedFiles => SkippedFilesList;
        /// <summary>Full paths of .sql files whose transaction was rolled back (<see cref="ScriptRunOptions.TransactionPerFile"/>).</summary>
        public IReadOnlyList<string> RolledBackFiles => RolledBackFilesList;
        /// <summary>Statements reported but not executed because <see cref="ScriptRunOptions.DryRun"/> was set.</summary>
        public int StatementsPlanned { get; internal set; }
        public TimeSpan Elapsed { get; internal set; }
    }
}
