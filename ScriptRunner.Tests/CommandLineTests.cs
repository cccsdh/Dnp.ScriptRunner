using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.IO;

namespace Dnp.ScriptRunner.Tests
{
    [TestClass]
    public class CommandLineTests
    {
        private static readonly string ScriptDir = Path.Combine(Path.GetTempPath(), "sr-cli-scripts");

        private static CommandLineMode.ParsedArgs Parse(params string[] args) =>
            CommandLineMode.Parse(args, _ => null);

        private static RunRequest ParseOk(params string[] args)
        {
            var parsed = Parse(args);
            Assert.AreEqual(0, parsed.Errors.Count, string.Join("; ", parsed.Errors));
            Assert.IsNotNull(parsed.Request);
            return parsed.Request;
        }

        [TestMethod]
        public void Applies_OnlyToOptionsOrThreePositionalArgs()
        {
            Assert.IsFalse(CommandLineMode.Applies(Array.Empty<string>()));
            Assert.IsFalse(CommandLineMode.Applies(new[] { "a", "b" }));
            Assert.IsTrue(CommandLineMode.Applies(new[] { "a", "b", "c" }));
            Assert.IsTrue(CommandLineMode.Applies(new[] { "--help" }));
        }

        [TestMethod]
        public void LegacyPositionalForm_StillWorks()
        {
            var request = ParseOk("sqlite", "Data Source=x.db", ScriptDir, "a.sql", "sub/b.txt");

            Assert.AreEqual(DatabaseProvider.Sqlite, request.Provider);
            Assert.AreEqual("Data Source=x.db", request.ConnectionString);
            Assert.AreEqual(Path.GetFullPath(ScriptDir), request.ScriptDir);
            CollectionAssert.AreEqual(new[]
            {
                Path.Combine(Path.GetFullPath(ScriptDir), "a.sql"),
                Path.Combine(Path.GetFullPath(ScriptDir), "sub", "b.txt")
            }, request.Files);
            Assert.AreEqual(ScriptErrorAction.Stop, request.ErrorAction);
            Assert.IsFalse(request.DryRun);
            Assert.IsNull(request.JournalTable);
            Assert.IsNull(request.Variables);
        }

        [TestMethod]
        public void LegacyPositionalForm_AcceptsNewOptions()
        {
            var request = ParseOk("PostgreSQL", "Host=db", ScriptDir, "--dry-run", "--journal");

            Assert.IsTrue(request.DryRun);
            Assert.AreEqual(CommandLineMode.DefaultJournalTable, request.JournalTable);
            Assert.AreEqual(0, request.Files.Count);
        }

        [TestMethod]
        public void NamedOptions_AreMappedOntoTheRequest()
        {
            var request = ParseOk(
                "--provider", "sqlserver", "-c", "Server=.", "-d", ScriptDir,
                "--var", "Env=prod", "--var", "Conn=a=b",
                "--on-error", "skip-file", "--transaction-per-file",
                "--journal", "--journal-table", "dbo.Applied", "--journal-mismatch", "warn",
                "--separator", "semicolon", "--timeout", "60", "--log-dir", "logs",
                "--output", "json", "--workflow-upsert", "01.sql");

            Assert.AreEqual(DatabaseProvider.SqlServer, request.Provider);
            Assert.AreEqual("Server=.", request.ConnectionString);
            Assert.AreEqual("prod", request.Variables!["env"]);
            Assert.AreEqual("a=b", request.Variables["Conn"]);
            Assert.AreEqual(ScriptErrorAction.SkipFile, request.ErrorAction);
            Assert.IsTrue(request.TransactionPerFile);
            Assert.AreEqual("dbo.Applied", request.JournalTable);
            Assert.AreEqual(JournalMismatchAction.Warn, request.JournalMismatch);
            Assert.AreEqual(StatementSeparator.Semicolon, request.Separator);
            Assert.AreEqual(60, request.CommandTimeout);
            Assert.AreEqual("logs", request.LogDir);
            Assert.IsTrue(request.JsonOutput);
            Assert.IsTrue(request.WorkflowUpsert);
            Assert.AreEqual(1, request.Files.Count);
        }

        [TestMethod]
        public void Connection_FallsBackToEnvironmentVariable()
        {
            var env = new Dictionary<string, string> { [CommandLineMode.ConnectionEnvVar] = "Data Source=env.db" };
            var parsed = CommandLineMode.Parse(new[] { "-p", "sqlite", "-d", ScriptDir }, name => env.GetValueOrDefault(name));

            Assert.AreEqual("Data Source=env.db", parsed.Request!.ConnectionString);
        }

        [TestMethod]
        public void Save_IsOffUnlessRequested()
        {
            Assert.IsFalse(Parse("-p", "sqlite", "-c", "x", "-d", ScriptDir).Save);
            Assert.IsTrue(Parse("-p", "sqlite", "-c", "x", "-d", ScriptDir, "--save").Save);
        }

        [TestMethod]
        public void JournalTable_WithoutJournal_IsIgnored()
        {
            Assert.IsNull(ParseOk("-p", "sqlite", "-c", "x", "-d", ScriptDir, "--journal-table", "T").JournalTable);
        }

        [TestMethod]
        public void MissingRequiredValues_AreReported()
        {
            var parsed = Parse("--dry-run");

            Assert.IsNull(parsed.Request);
            Assert.AreEqual(ExitCodes.InvalidArguments, parsed.ExitCode);
            Assert.AreEqual(3, parsed.Errors.Count, string.Join("; ", parsed.Errors));
        }

        [TestMethod]
        public void InvalidProvider_UsesItsOwnExitCode()
        {
            var parsed = Parse("-p", "access", "-c", "x", "-d", ScriptDir);
            Assert.AreEqual(ExitCodes.InvalidProvider, parsed.ExitCode);
        }

        [TestMethod]
        public void InvalidValues_AreRejected()
        {
            Assert.AreEqual(ExitCodes.InvalidArguments, Parse("-p", "sqlite", "-c", "x", "-d", ScriptDir, "--on-error", "ignore").ExitCode);
            Assert.AreEqual(ExitCodes.InvalidArguments, Parse("-p", "sqlite", "-c", "x", "-d", ScriptDir, "--var", "novalue").ExitCode);
            Assert.AreEqual(ExitCodes.InvalidArguments, Parse("-p", "sqlite", "-c", "x", "-d", ScriptDir, "--timeout", "-5").ExitCode);
            Assert.AreEqual(ExitCodes.InvalidArguments, Parse("-p", "sqlite", "-c", "x", "-d", ScriptDir, "--journal", "--journal-table", "a;b").ExitCode);
            Assert.AreEqual(ExitCodes.InvalidArguments, Parse("-p", "sqlite", "-c", "x", "-d", ScriptDir, "--bogus").ExitCode);
        }

        [TestMethod]
        public void Help_IsRecognized()
        {
            Assert.IsNotNull(Parse("--help").ShowHelp);
        }

        [TestMethod]
        public void WantsJsonOutput_RecognizesEachSpelling()
        {
            Assert.IsTrue(CommandLineMode.WantsJsonOutput(new[] { "--output", "json" }));
            Assert.IsTrue(CommandLineMode.WantsJsonOutput(new[] { "-o", "JSON" }));
            Assert.IsTrue(CommandLineMode.WantsJsonOutput(new[] { "--output=json" }));
            Assert.IsFalse(CommandLineMode.WantsJsonOutput(new[] { "--output", "text" }));
        }

        [TestMethod]
        public void CopyExamples_NeedsNoConnectionOrProvider()
        {
            var parsed = Parse("--copy-examples", "my-examples");

            Assert.AreEqual(0, parsed.Errors.Count, string.Join("; ", parsed.Errors));
            Assert.AreEqual("my-examples", parsed.CopyExamplesTo);
            Assert.IsNull(parsed.Request);
            Assert.IsTrue(CommandLineMode.Applies(new[] { "--copy-examples", "my-examples" }));
        }

        [TestMethod]
        public void CopyExamples_WithoutFolder_IsAnError()
        {
            var parsed = Parse("--copy-examples");

            Assert.AreNotEqual(0, parsed.Errors.Count);
            Assert.IsNull(parsed.CopyExamplesTo);
        }
    }
}
