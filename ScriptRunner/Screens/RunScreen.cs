/*
 * Copyright (c) 2026 Doughnuts Publishing
 * All rights reserved.
 *
 * Author: Doughnuts Publishing
 * Licensed under the MIT License. See LICENSE in project root for license details.
 */

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Spectre.Console;

namespace Dnp.ScriptRunner.Screens
{
    // Executes a run request: shows live progress, handles errors/cancellation, and reports the summary.
    static class RunScreen
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            // Keep quotes and accents in error messages readable; the output is never embedded in HTML
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        public static async Task<int> RunAsync(RunRequest request, Settings settings)
        {
            var files = request.Files;

            // Ctrl+C cancels the run cleanly instead of killing the process mid-statement
            using var cts = new CancellationTokenSource();
            ConsoleCancelEventHandler onCancel = (_, e) => { e.Cancel = true; cts.Cancel(); };
            Console.CancelKeyPress += onCancel;

            StreamWriter? fileWriter = null;
            string? outputFile = null;
            try
            {
                // Create single output log file for the run
                var logDir = request.LogDir ?? settings.LogDirectory ?? request.ScriptDir;
                Directory.CreateDirectory(logDir);
                outputFile = Path.Combine(logDir, $"script-run-results-{DateTime.Now:yyyyMMdd_HHmmss}.log");
                fileWriter = new StreamWriter(outputFile, false, Encoding.UTF8) { AutoFlush = true };

                if (request.DryRun)
                    AnsiConsole.MarkupLine("[cyan]Dry run: statements are shown, not executed.[/]");

                for (var i = 0; i < files.Count; i++)
                {
                    var queuedMsg = $"({i + 1}/{files.Count}) Queuing {Path.GetFileName(files[i])}";
                    AnsiConsole.MarkupLine($"[blue]{Markup.Escape(queuedMsg)}[/]");
                    await fileWriter.WriteLineAsync($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {queuedMsg}");
                }

                var options = new ScriptRunOptions(request.Provider, request.ConnectionString)
                {
                    ScriptDirectory = request.ScriptDir,
                    Files = files,
                    Log = fileWriter,
                    EmbeddedFileMarkers = settings.EmbeddedFileMarkers,
                    EnableEmbeddedTypeDetection = settings.EnableEmbeddedTypeDetection,
                    EnableWorkflowUpsert = request.WorkflowUpsert || settings.EnableWorkflowUpsert,
                    OnEvent = e => WriteEvent(e, request.DryRun),
                    // CLI runs must never block on a prompt: the error policy comes from --on-error (default: stop)
                    ErrorAction = request.ErrorAction,
                    OnError = request.Interactive ? PromptForErrorAction : null,
                    Variables = request.Variables,
                    DryRun = request.DryRun,
                    TransactionPerFile = request.TransactionPerFile,
                    JournalTable = request.JournalTable,
                    JournalMismatch = request.JournalMismatch,
                    StatementSeparator = request.Separator,
                    CommandTimeout = request.CommandTimeout
                };

                if (!request.DryRun || request.JournalTable != null)
                    AnsiConsole.MarkupLine("[grey]Opening connection...[/]");
                var result = await SqlScriptRunner.RunAsync(options, cts.Token);
                fileWriter.Close();

                if (request.Interactive)
                {
                    Console.Clear();
                    Helpers.RenderHeader();
                }

                AnsiConsole.MarkupLine(Summarize(result, request.DryRun));
                AnsiConsole.MarkupLine($"[green]Run log written to[/] {Markup.Escape(outputFile)}");

                var exitCode = result.Success ? ExitCodes.Success : ExitCodes.ScriptErrors;
                if (request.JsonOutput)
                    WriteJsonSummary(result.Success ? "succeeded" : result.Stopped ? "stopped" : "failed", exitCode, outputFile, result, null, request.DryRun);

                if (request.Interactive && AnsiConsole.Confirm("Do you want to open the run results now?"))
                {
                    OpenFile(outputFile);
                }

                return exitCode;
            }
            catch (OperationCanceledException)
            {
                AnsiConsole.MarkupLine("[yellow]Execution cancelled.[/]");
                await TryLogAsync(fileWriter, "Execution cancelled.");
                WriteLogLocation(outputFile);
                if (request.JsonOutput)
                    WriteJsonSummary("cancelled", ExitCodes.ScriptErrors, outputFile, null, "Execution cancelled.", request.DryRun);
                return ExitCodes.ScriptErrors;
            }
            catch (Exception ex)
            {
                AnsiConsole.MarkupLine($"[red]Fatal error:[/] {Markup.Escape(ex.Message)}");
                await TryLogAsync(fileWriter, $"Fatal error: {ex}");
                WriteLogLocation(outputFile);
                if (request.JsonOutput)
                    WriteJsonSummary("error", ExitCodes.Fatal, outputFile, null, ex.Message, request.DryRun);
                return ExitCodes.Fatal;
            }
            finally
            {
                Console.CancelKeyPress -= onCancel;
                fileWriter?.Dispose();
            }
        }

        private static string Summarize(ScriptRunResult result, bool dryRun)
        {
            var parts = new List<string>();
            if (dryRun) parts.Add($"{result.StatementsPlanned} statement(s) planned");
            else parts.Add($"{result.StatementsSucceeded} statement(s) succeeded");
            parts.Add($"{result.StatementsFailed} failed");
            if (result.SkippedFiles.Count > 0) parts.Add($"{result.SkippedFiles.Count} file(s) skipped (already applied)");
            if (result.RolledBackFiles.Count > 0) parts.Add($"{result.RolledBackFiles.Count} file(s) rolled back");
            var summary = Markup.Escape($"{string.Join(", ", parts)} in {result.Elapsed.TotalSeconds:0.0}s.");

            if (result.Success)
                return dryRun ? $"[cyan]Dry run complete; nothing was executed.[/] {summary}" : $"[green]All selected scripts processed.[/] {summary}";
            return $"[red]{(result.Stopped ? "Run stopped after an error." : "Run completed with errors.")}[/] {summary}";
        }

        // Machine-readable summary for CI. Written to the real stdout; all console progress went to stderr.
        private static void WriteJsonSummary(string status, int exitCode, string? logFile, ScriptRunResult? result, string? error, bool dryRun)
        {
            var summary = new
            {
                status,
                exitCode,
                dryRun,
                error,
                logFile,
                elapsedSeconds = result != null ? Math.Round(result.Elapsed.TotalSeconds, 3) : (double?)null,
                statementsSucceeded = result?.StatementsSucceeded,
                statementsFailed = result?.StatementsFailed,
                statementsPlanned = result?.StatementsPlanned,
                executedFiles = result?.ExecutedFiles,
                skippedFiles = result?.SkippedFiles,
                rolledBackFiles = result?.RolledBackFiles,
                failures = result?.Failures.Select(f => new
                {
                    file = f.FilePath,
                    statement = f.StatementNumber,
                    statementCount = f.StatementCount,
                    errorCode = f.ErrorCode,
                    error = f.Error
                })
            };
            Console.Out.WriteLine(JsonSerializer.Serialize(summary, JsonOptions));
        }

        private static async Task TryLogAsync(StreamWriter? writer, string message)
        {
            if (writer == null) return;
            try { await writer.WriteLineAsync($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}"); }
            catch (ObjectDisposedException) { }
        }

        private static void WriteLogLocation(string? outputFile)
        {
            if (outputFile != null && File.Exists(outputFile))
                AnsiConsole.MarkupLine($"[grey]Run log:[/] {Markup.Escape(outputFile)}");
        }

        private static void OpenFile(string path)
        {
            try
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                AnsiConsole.MarkupLine($"[red]Unable to open file:[/] {Markup.Escape(ex.Message)}");
            }
        }

        // Interactive mode asks what to do after each failed statement
        private static ScriptErrorAction PromptForErrorAction(ScriptStatementResult failed)
        {
            var action = AnsiConsole.Prompt(new SelectionPrompt<string>().AddChoices("Continue", "Skip File", "Stop"));
            return action switch
            {
                "Continue" => ScriptErrorAction.Continue,
                "Skip File" => ScriptErrorAction.SkipFile,
                _ => ScriptErrorAction.Stop
            };
        }

        // Renders engine progress events to the console
        private static void WriteEvent(ScriptRunEvent e, bool dryRun)
        {
            var text = Markup.Escape(e.Message);
            switch (e.Kind)
            {
                case ScriptRunEventKind.ConnectionOpened:
                case ScriptRunEventKind.SqlFileStarted:
                case ScriptRunEventKind.ListFileStarted:
                    AnsiConsole.MarkupLine($"[green]{text}[/]");
                    break;
                case ScriptRunEventKind.StatementSucceeded:
                case ScriptRunEventKind.TransactionCommitted:
                    AnsiConsole.MarkupLine($" [green]{text}[/]");
                    break;
                case ScriptRunEventKind.StatementPlanned:
                    AnsiConsole.MarkupLine($" [cyan]{text}[/]");
                    if (e.Statement != null)
                        AnsiConsole.MarkupLine($"[grey]{Markup.Escape(e.Statement.Sql)}[/]");
                    break;
                case ScriptRunEventKind.StatementFailed:
                    AnsiConsole.MarkupLine($" [red]{text}[/]");
                    break;
                case ScriptRunEventKind.TransactionRolledBack:
                case ScriptRunEventKind.Warning:
                    AnsiConsole.MarkupLine($"[yellow]{text}[/]");
                    break;
                case ScriptRunEventKind.FileSkipped:
                    AnsiConsole.MarkupLine($"[grey]{text}[/]");
                    break;
            }
        }
    }
}
