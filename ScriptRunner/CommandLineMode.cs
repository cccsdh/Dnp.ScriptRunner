/*
 * Copyright (c) 2026 Doughnuts Publishing
 * All rights reserved.
 *
 * Author: Doughnuts Publishing
 * Licensed under the MIT License. See LICENSE in project root for license details.
 */

using System.CommandLine;
using Spectre.Console;

namespace Dnp.ScriptRunner
{
    // Non-interactive mode: builds a run request from command-line arguments without prompting.
    //
    //   Named:  Dnp.ScriptRunner --provider Sqlite --connection "Data Source=app.db" --dir ./scripts [files...] [options]
    //   Legacy: Dnp.ScriptRunner <dbType> <connectionString> <scriptDir> [files...]   (options may be appended)
    static class CommandLineMode
    {
        public const string ConnectionEnvVar = "SCRIPTRUNNER_CONNECTION";
        public const string DefaultJournalTable = "ScriptRunnerJournal";

        // Any option switches to command-line mode; three or more bare arguments are the legacy positional form
        public static bool Applies(string[] args) => args.Length > 0 && (args.Length >= 3 || args.Any(a => a.StartsWith('-')));

        // Checked before anything is printed, so that in JSON mode all console output can go to stderr
        public static bool WantsJsonOutput(string[] args)
        {
            for (var i = 0; i < args.Length; i++)
            {
                var a = args[i];
                if (a.Equals("--output=json", StringComparison.OrdinalIgnoreCase) || a.Equals("--output:json", StringComparison.OrdinalIgnoreCase))
                    return true;
                if ((a == "--output" || a == "-o") && i + 1 < args.Length && args[i + 1].Equals("json", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        public static RequestOutcome Build(string[] args, Settings settings)
        {
            var parsed = Parse(args, Environment.GetEnvironmentVariable);

            if (parsed.ShowHelp is { } helpResult)
                return RequestOutcome.Exit(helpResult.Invoke());

            if (parsed.CopyExamplesTo is { } examplesTarget)
                return RequestOutcome.Exit(CopyExamples(examplesTarget));

            if (parsed.Errors.Count > 0)
            {
                foreach (var error in parsed.Errors)
                    AnsiConsole.MarkupLine($"[red]{Markup.Escape(error)}[/]");
                AnsiConsole.MarkupLine("[grey]Run with --help to see the available options.[/]");
                return RequestOutcome.Exit(parsed.ExitCode);
            }

            var request = parsed.Request!;
            if (!Directory.Exists(request.ScriptDir))
            {
                AnsiConsole.MarkupLine($"[red]Scripts directory not found: {Markup.Escape(request.ScriptDir)}[/]");
                return RequestOutcome.Exit(ExitCodes.DirectoryNotFound);
            }

            // Command-line runs only persist the connection string when asked: in CI it usually carries a password
            if (parsed.Save)
            {
                settings.AddConnection(request.Provider.ToString(), request.ConnectionString);
                settings.AddDirectory(request.Provider.ToString(), request.ScriptDir);
                settings.Save();
            }

            // With no files named, run every script in the folder
            var files = request.Files.Count > 0
                ? request.Files
                : SqlScriptRunner.GetScriptFiles(request.ScriptDir).Select(Path.GetFullPath).ToList();

            if (files.Count == 0)
            {
                AnsiConsole.MarkupLine("[yellow]No .sql or .txt files found in directory.[/]");
                return RequestOutcome.Exit(ExitCodes.Success);
            }

            return RequestOutcome.Run(request with { Files = files });
        }

        internal sealed record ParsedArgs(RunRequest? Request, IReadOnlyList<string> Errors, int ExitCode, bool Save, ParseResult? ShowHelp,
            string? CopyExamplesTo = null);

        /// <summary>The example scripts shipped next to the executable (release archives and the .NET tool).</summary>
        internal static string ExamplesDirectory => Path.Combine(AppContext.BaseDirectory, "examples");

        // Copies the bundled examples into a folder the user can browse and edit; the tool's own folder is not meant for that
        private static int CopyExamples(string target)
        {
            if (!Directory.Exists(ExamplesDirectory))
            {
                AnsiConsole.MarkupLine($"[red]No examples found next to the executable ({Markup.Escape(ExamplesDirectory)}).[/]");
                return ExitCodes.DirectoryNotFound;
            }

            var destination = Path.GetFullPath(target);
            var copied = 0;
            foreach (var file in Directory.EnumerateFiles(ExamplesDirectory, "*", SearchOption.AllDirectories))
            {
                var to = Path.Combine(destination, Path.GetRelativePath(ExamplesDirectory, file));
                if (File.Exists(to)) continue; // never overwrite a file the user may have edited
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Copy(file, to);
                copied++;
            }

            AnsiConsole.MarkupLine($"[green]Copied {copied} example file(s) to {Markup.Escape(destination)}[/] (existing files were left unchanged).");
            AnsiConsole.MarkupLine("[grey]Start with README.txt; the sqlite folder runs without a database server.[/]");
            return ExitCodes.Success;
        }

        // Pure parsing and validation: no console output and no file-system checks, so it can be unit tested
        internal static ParsedArgs Parse(string[] args, Func<string, string?> getEnvironmentVariable)
        {
            var cli = new Cli();
            var result = cli.Root.Parse(args);

            if (result.Errors.Count > 0)
                return Fail(ExitCodes.InvalidArguments, result.Errors.Select(e => e.Message).ToArray());

            // --help / --version
            if (result.Action != null)
                return new ParsedArgs(null, Array.Empty<string>(), ExitCodes.Success, false, result);

            if (result.GetValue(cli.CopyExamples) is { } examplesTarget)
            {
                if (string.IsNullOrWhiteSpace(examplesTarget))
                    return Fail(ExitCodes.InvalidArguments, "--copy-examples needs a target folder.");
                return new ParsedArgs(null, Array.Empty<string>(), ExitCodes.Success, false, null, examplesTarget);
            }

            var positional = (result.GetValue(cli.Files) ?? Array.Empty<string>()).ToList();
            var providerText = result.GetValue(cli.Provider);
            var connection = result.GetValue(cli.Connection);
            var dir = result.GetValue(cli.Dir);

            // Legacy form: <dbType> <connectionString> <scriptDir> [files...]
            if (providerText == null && connection == null && dir == null && positional.Count >= 3 && SqlScriptRunner.TryParseProvider(positional[0], out _))
            {
                providerText = positional[0];
                connection = positional[1];
                dir = positional[2];
                positional = positional.Skip(3).ToList();
            }

            var errors = new List<string>();

            // The files argument would otherwise accept a mistyped option as a file name
            foreach (var unknown in positional.Where(p => p.StartsWith('-')))
                errors.Add($"Unrecognized option '{unknown}'.");

            if (providerText == null)
                errors.Add($"Missing --provider. Allowed: {string.Join(", ", Enum.GetNames<DatabaseProvider>())}");
            else if (!SqlScriptRunner.TryParseProvider(providerText, out _))
                return Fail(ExitCodes.InvalidProvider, $"Invalid database type '{providerText}'. Allowed: {string.Join(", ", Enum.GetNames<DatabaseProvider>())}");

            connection ??= getEnvironmentVariable(ConnectionEnvVar);
            if (string.IsNullOrWhiteSpace(connection))
                errors.Add($"Missing --connection (or set the {ConnectionEnvVar} environment variable).");

            if (dir == null && positional.Count == 0)
                errors.Add("Specify --dir, one or more script files, or both.");

            var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in result.GetValue(cli.Vars) ?? Array.Empty<string>())
            {
                var eq = pair.IndexOf('=');
                if (eq <= 0)
                    errors.Add($"Invalid --var '{pair}'. Use Name=Value.");
                else
                    variables[pair[..eq].Trim()] = pair[(eq + 1)..];
            }

            var timeout = result.GetValue(cli.Timeout);
            if (timeout < 0)
                errors.Add("--timeout cannot be negative.");

            var journalTable = result.GetValue(cli.Journal) ? result.GetValue(cli.JournalTable) ?? DefaultJournalTable : null;
            if (journalTable != null && !SqlScriptRunner.IsValidJournalTableName(journalTable))
                errors.Add($"Invalid --journal-table '{journalTable}'. Use letters, digits and underscores, optionally as schema.table.");

            if (errors.Count > 0)
                return Fail(ExitCodes.InvalidArguments, errors.ToArray());

            SqlScriptRunner.TryParseProvider(providerText, out var provider);
            var scriptDir = Path.GetFullPath(dir ?? Environment.CurrentDirectory);
            var files = positional.Select(f => ScriptHelpers.ResolvePath(f, scriptDir)).ToList();

            var request = new RunRequest(provider, connection!, scriptDir, files, Interactive: false)
            {
                LogDir = result.GetValue(cli.LogDir),
                ErrorAction = result.GetValue(cli.OnError) switch
                {
                    "continue" => ScriptErrorAction.Continue,
                    "skip-file" => ScriptErrorAction.SkipFile,
                    _ => ScriptErrorAction.Stop
                },
                // Variables are only substituted when at least one was given, so existing scripts that happen to
                // contain "$(" are unaffected
                Variables = variables.Count > 0 ? variables : null,
                DryRun = result.GetValue(cli.DryRun),
                TransactionPerFile = result.GetValue(cli.TransactionPerFile),
                JournalTable = journalTable,
                JournalMismatch = result.GetValue(cli.JournalMismatch) == "warn" ? JournalMismatchAction.Warn : JournalMismatchAction.Fail,
                Separator = result.GetValue(cli.Separator) switch
                {
                    "semicolon" => StatementSeparator.Semicolon,
                    "oracle-slash" => StatementSeparator.OracleSlash,
                    _ => StatementSeparator.GoOnly
                },
                CommandTimeout = timeout,
                JsonOutput = result.GetValue(cli.Output) == "json",
                WorkflowUpsert = result.GetValue(cli.WorkflowUpsert)
            };

            return new ParsedArgs(request, Array.Empty<string>(), ExitCodes.Success, result.GetValue(cli.Save), null);

            static ParsedArgs Fail(int exitCode, params string[] messages) => new(null, messages, exitCode, false, null);
        }

        // The option definitions. Kept in one place so --help lists them in a sensible order.
        private sealed class Cli
        {
            public readonly Option<string?> Provider = new("--provider", "-p")
            {
                Description = $"Database type: {string.Join(", ", Enum.GetNames<DatabaseProvider>())} (case-insensitive)."
            };
            public readonly Option<string?> Connection = new("--connection", "-c")
            {
                Description = $"ADO.NET connection string. Defaults to the {ConnectionEnvVar} environment variable."
            };
            public readonly Option<string?> Dir = new("--dir", "-d")
            {
                Description = "Scripts directory. Relative file names resolve against it; with no files, every .sql/.txt in it runs in name order."
            };
            public readonly Argument<string[]> Files = new("files")
            {
                Description = ".sql scripts and .txt script lists to run, in order.",
                Arity = ArgumentArity.ZeroOrMore
            };
            public readonly Option<string> OnError = new("--on-error")
            {
                Description = "What to do when a statement fails.",
                DefaultValueFactory = _ => "stop"
            };
            public readonly Option<string[]> Vars = new("--var")
            {
                Description = "Script variable as Name=Value, replacing $(Name). Repeatable. Unset names fall back to environment variables.",
                Arity = ArgumentArity.OneOrMore
            };
            public readonly Option<bool> DryRun = new("--dry-run")
            {
                Description = "Show the statements that would run without executing them."
            };
            public readonly Option<bool> TransactionPerFile = new("--transaction-per-file")
            {
                Description = "Run each .sql file in a transaction; roll the file back if any statement fails."
            };
            public readonly Option<bool> Journal = new("--journal")
            {
                Description = "Record applied scripts in a journal table and skip them on later runs."
            };
            public readonly Option<string?> JournalTable = new("--journal-table")
            {
                Description = $"Journal table name, used with --journal. Default: {DefaultJournalTable}."
            };
            public readonly Option<string> JournalMismatch = new("--journal-mismatch")
            {
                Description = "When a journaled script has changed: fail the run, or warn and skip it.",
                DefaultValueFactory = _ => "fail"
            };
            public readonly Option<string> Separator = new("--separator")
            {
                Description = "How scripts are split into statements: go (GO lines only), semicolon, or oracle-slash.",
                DefaultValueFactory = _ => "go"
            };
            public readonly Option<int> Timeout = new("--timeout")
            {
                Description = "Seconds each statement may run (0 = no limit).",
                DefaultValueFactory = _ => 1800
            };
            public readonly Option<string?> LogDir = new("--log-dir")
            {
                Description = "Folder for the run log. Default: the settings LogDirectory, else the scripts directory."
            };
            public readonly Option<string> Output = new("--output", "-o")
            {
                Description = "text, or json to print a machine-readable summary on stdout (progress goes to stderr).",
                DefaultValueFactory = _ => "text"
            };
            public readonly Option<bool> Save = new("--save")
            {
                Description = "Save the connection string and directory to the user settings for the interactive mode."
            };
            public readonly Option<bool> WorkflowUpsert = new("--workflow-upsert")
            {
                Description = "Treat INSERT INTO Workflows statements with embedded files as upserts keyed on Name."
            };
            public readonly Option<string?> CopyExamples = new("--copy-examples")
            {
                Description = "Copy the bundled example scripts into this folder and exit (existing files are kept).",
                HelpName = "folder"
            };

            public readonly RootCommand Root;

            public Cli()
            {
                OnError.AcceptOnlyFromAmong("stop", "continue", "skip-file");
                JournalMismatch.AcceptOnlyFromAmong("fail", "warn");
                Separator.AcceptOnlyFromAmong("go", "semicolon", "oracle-slash");
                Output.AcceptOnlyFromAmong("text", "json");

                Root = new RootCommand("ScriptRunner: run SQL scripts against PostgreSQL, SQL Server, MySQL, Oracle, DB2 and SQLite. Run with no arguments for the interactive mode.")
                {
                    Provider, Connection, Dir, Files, OnError, Vars, DryRun, TransactionPerFile, Journal, JournalTable,
                    JournalMismatch, Separator, Timeout, LogDir, Output, Save, WorkflowUpsert, CopyExamples
                };
            }
        }
    }
}
