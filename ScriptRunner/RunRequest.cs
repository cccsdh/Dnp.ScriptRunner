/*
 * Copyright (c) 2026 Doughnuts Publishing
 * All rights reserved.
 *
 * Author: Doughnuts Publishing
 * Licensed under the MIT License. See LICENSE in project root for license details.
 */

namespace Dnp.ScriptRunner
{
    // Everything needed to execute a run, gathered either from the command line or the interactive screens.
    // Files are full paths, already in the order they should run.
    record RunRequest(DatabaseProvider Provider, string ConnectionString, string ScriptDir, List<string> Files, bool Interactive)
    {
        /// <summary>Folder for the run log; null falls back to the settings value, then the scripts directory.</summary>
        public string? LogDir { get; init; }

        /// <summary>Policy for failed statements in non-interactive runs (interactive runs prompt instead).</summary>
        public ScriptErrorAction ErrorAction { get; init; } = ScriptErrorAction.Stop;

        public IDictionary<string, string>? Variables { get; init; }
        public bool DryRun { get; init; }
        public bool TransactionPerFile { get; init; }
        public string? JournalTable { get; init; }
        public JournalMismatchAction JournalMismatch { get; init; } = JournalMismatchAction.Fail;
        public StatementSeparator Separator { get; init; } = StatementSeparator.GoOnly;
        public int CommandTimeout { get; init; } = 1800;
        public bool WorkflowUpsert { get; init; }

        /// <summary>Write a JSON summary to stdout (console progress goes to stderr).</summary>
        public bool JsonOutput { get; init; }
    }

    // Result of an input step: either a request to run, or an exit code to return immediately
    // (validation failure, nothing selected, or a different action such as schema generation was taken instead).
    readonly record struct RequestOutcome(RunRequest? Request, int ExitCode)
    {
        public static RequestOutcome Run(RunRequest request) => new(request, ExitCodes.Success);
        public static RequestOutcome Exit(int exitCode) => new(null, exitCode);
    }
}
