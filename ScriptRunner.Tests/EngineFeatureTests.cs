using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Dnp.ScriptRunner.Tests
{
    // Journal, per-file transactions, variables, dry run, error codes and the Workflows upsert, against SQLite
    [TestClass]
    public class EngineFeatureTests : SqliteTestBase
    {
        private const string Journal = "ScriptJournal";

        [TestMethod]
        public async Task Journal_SecondRun_SkipsAppliedFiles()
        {
            Write("01_create.sql", "CREATE TABLE t (v INTEGER);");
            Write("02_insert.sql", "INSERT INTO t VALUES (1);");
            var options = Options();
            options.JournalTable = Journal;

            var first = await SqlScriptRunner.RunAsync(options);
            var second = await SqlScriptRunner.RunAsync(options);

            Assert.IsTrue(first.Success);
            Assert.AreEqual(2, first.ExecutedFiles.Count);
            Assert.IsTrue(second.Success);
            Assert.AreEqual(0, second.ExecutedFiles.Count);
            Assert.AreEqual(2, second.SkippedFiles.Count);
            CollectionAssert.AreEqual(new[] { "1" }, Query("SELECT v FROM t"));
            CollectionAssert.AreEqual(new[] { "01_create.sql", "02_insert.sql" }, Query($"SELECT ScriptName FROM {Journal} ORDER BY ScriptName"));
        }

        [TestMethod]
        public async Task Journal_NewFileAddedLater_RunsOnlyTheNewFile()
        {
            Write("01_create.sql", "CREATE TABLE t (v INTEGER);");
            var options = Options();
            options.JournalTable = Journal;
            await SqlScriptRunner.RunAsync(options);

            Write("02_insert.sql", "INSERT INTO t VALUES (2);");
            var result = await SqlScriptRunner.RunAsync(options);

            CollectionAssert.AreEqual(new[] { "02_insert.sql" }, result.ExecutedFiles.Select(Path.GetFileName).ToArray());
            CollectionAssert.AreEqual(new[] { "2" }, Query("SELECT v FROM t"));
        }

        [TestMethod]
        public async Task Journal_FailedFile_IsNotRecorded()
        {
            Write("01.sql", "CREATE TABLE t (v INTEGER);\nGO\nINSERT INTO nope VALUES (1);");
            var options = Options();
            options.JournalTable = Journal;

            var result = await SqlScriptRunner.RunAsync(options);

            Assert.IsFalse(result.Success);
            Assert.AreEqual(0, Query($"SELECT ScriptName FROM {Journal}").Count);
        }

        [TestMethod]
        public async Task Journal_ChangedScript_FailsAndStops_ByDefault()
        {
            var path = Write("01.sql", "CREATE TABLE t (v INTEGER);");
            Write("02.sql", "INSERT INTO t VALUES (1);");
            var options = Options("01.sql");
            options.JournalTable = Journal;
            await SqlScriptRunner.RunAsync(options);

            File.WriteAllText(path, "CREATE TABLE t (v INTEGER, w INTEGER);");
            options.Files = new List<string> { "01.sql", "02.sql" };
            var result = await SqlScriptRunner.RunAsync(options);

            Assert.IsTrue(result.Stopped);
            StringAssert.Contains(result.Failures[0].Error, "checksum");
            Assert.AreEqual(0, Query("SELECT v FROM t").Count, "02.sql must not run after a mismatch");
        }

        [TestMethod]
        public async Task Journal_ChangedScript_WithWarn_IsSkipped()
        {
            var path = Write("01.sql", "CREATE TABLE t (v INTEGER);");
            var options = Options("01.sql");
            options.JournalTable = Journal;
            options.JournalMismatch = JournalMismatchAction.Warn;
            await SqlScriptRunner.RunAsync(options);

            File.WriteAllText(path, "CREATE TABLE t (v INTEGER, w INTEGER);");
            var warnings = new List<string>();
            options.OnEvent = e => { if (e.Kind == ScriptRunEventKind.Warning) warnings.Add(e.Message); };
            var result = await SqlScriptRunner.RunAsync(options);

            Assert.IsTrue(result.Success);
            Assert.AreEqual(1, result.SkippedFiles.Count);
            Assert.AreEqual(1, warnings.Count);
        }

        [TestMethod]
        public async Task Journal_LineEndingChange_IsNotAChange()
        {
            var path = Write("01.sql", "CREATE TABLE t (v INTEGER);\nGO\nINSERT INTO t VALUES (1);\n");
            var options = Options("01.sql");
            options.JournalTable = Journal;
            await SqlScriptRunner.RunAsync(options);

            File.WriteAllText(path, "CREATE TABLE t (v INTEGER);\r\nGO\r\nINSERT INTO t VALUES (1);\r\n");
            var result = await SqlScriptRunner.RunAsync(options);

            Assert.IsTrue(result.Success);
            Assert.AreEqual(1, result.SkippedFiles.Count);
        }

        [TestMethod]
        public async Task Journal_InvalidTableName_Throws()
        {
            var options = Options("01.sql");
            options.JournalTable = "x; DROP TABLE y";
            await Assert.ThrowsAsync<ArgumentException>(() => SqlScriptRunner.RunAsync(options));
        }

        [TestMethod]
        public async Task TransactionPerFile_Failure_RollsBackTheWholeFile()
        {
            Write("01.sql", "CREATE TABLE t (v INTEGER);");
            Write("02.sql", "INSERT INTO t VALUES (1);\nGO\nINSERT INTO nope VALUES (2);");
            var options = Options("01.sql", "02.sql");
            options.TransactionPerFile = true;
            options.ErrorAction = ScriptErrorAction.Continue;

            var result = await SqlScriptRunner.RunAsync(options);

            Assert.AreEqual(1, result.RolledBackFiles.Count);
            Assert.AreEqual("02.sql", Path.GetFileName(result.RolledBackFiles[0]));
            Assert.AreEqual(0, Query("SELECT v FROM t").Count, "the INSERT from the failed file must be rolled back");
        }

        [TestMethod]
        public async Task TransactionPerFile_Cancellation_RollsBackTheCurrentFile()
        {
            Write("01.sql", "CREATE TABLE t (v INTEGER);");
            Write("02.sql", "INSERT INTO t VALUES (1);\nGO\nINSERT INTO t VALUES (2);");
            using var cts = new CancellationTokenSource();
            var options = Options("01.sql", "02.sql");
            options.TransactionPerFile = true;
            options.OnEvent = e =>
            {
                if (e.Kind == ScriptRunEventKind.StatementSucceeded && e.Statement!.Sql.Contains("VALUES (1)")) cts.Cancel();
            };

            await Assert.ThrowsAsync<OperationCanceledException>(() => SqlScriptRunner.RunAsync(options, cts.Token));

            Assert.AreEqual(0, Query("SELECT v FROM t").Count);
        }

        [TestMethod]
        public async Task TransactionPerFile_WithJournal_RecordsOnlyCommittedFiles()
        {
            Write("01.sql", "CREATE TABLE t (v INTEGER);");
            Write("02.sql", "INSERT INTO nope VALUES (1);");
            var options = Options("01.sql", "02.sql");
            options.TransactionPerFile = true;
            options.JournalTable = Journal;
            options.ErrorAction = ScriptErrorAction.Continue;

            await SqlScriptRunner.RunAsync(options);

            CollectionAssert.AreEqual(new[] { "01.sql" }, Query($"SELECT ScriptName FROM {Journal}"));
        }

        [TestMethod]
        public async Task Variables_AreSubstituted_WithEnvironmentFallback()
        {
            Environment.SetEnvironmentVariable("SR_TEST_ENV_VALUE", "42");
            try
            {
                Write("01.sql", "CREATE TABLE $(Table) (v INTEGER);\nGO\nINSERT INTO $(table) VALUES ($(SR_TEST_ENV_VALUE));");
                var options = Options("01.sql");
                options.Variables = new Dictionary<string, string> { ["Table"] = "things" };

                var result = await SqlScriptRunner.RunAsync(options);

                Assert.IsTrue(result.Success, string.Join("; ", result.Failures.Select(f => f.Error)));
                CollectionAssert.AreEqual(new[] { "42" }, Query("SELECT v FROM things"));
            }
            finally
            {
                Environment.SetEnvironmentVariable("SR_TEST_ENV_VALUE", null);
            }
        }

        [TestMethod]
        public async Task Variables_Missing_FailsTheStatement()
        {
            Write("01.sql", "CREATE TABLE $(NoSuchVariable_Xyz) (v INTEGER);");
            var options = Options("01.sql");
            options.Variables = new Dictionary<string, string>();

            var result = await SqlScriptRunner.RunAsync(options);

            Assert.IsFalse(result.Success);
            StringAssert.Contains(result.Failures[0].Error, "NoSuchVariable_Xyz");
            Assert.IsInstanceOfType<ScriptVariableException>(result.Failures[0].Exception);
        }

        [TestMethod]
        public async Task Variables_NotSet_LeavesTokensUntouched()
        {
            Write("01.sql", "CREATE TABLE t (v TEXT);\nGO\nINSERT INTO t VALUES ('$(not_a_variable)');");

            var result = await SqlScriptRunner.RunAsync(Options("01.sql"));

            Assert.IsTrue(result.Success);
            CollectionAssert.AreEqual(new[] { "$(not_a_variable)" }, Query("SELECT v FROM t"));
        }

        [TestMethod]
        public async Task DryRun_ExecutesNothing_AndReportsPlannedStatements()
        {
            Write("01.sql", "CREATE TABLE t (v INTEGER);\nGO\nINSERT INTO t VALUES ($(V));");
            var planned = new List<string>();
            var options = Options("01.sql");
            options.DryRun = true;
            options.Variables = new Dictionary<string, string> { ["V"] = "5" };
            options.OnEvent = e => { if (e.Kind == ScriptRunEventKind.StatementPlanned) planned.Add(e.Statement!.Sql); };

            var result = await SqlScriptRunner.RunAsync(options);

            Assert.IsTrue(result.Success);
            Assert.AreEqual(2, result.StatementsPlanned);
            Assert.AreEqual(0, result.StatementsSucceeded);
            CollectionAssert.AreEqual(new[] { "CREATE TABLE t (v INTEGER);", "INSERT INTO t VALUES (5);" }, planned);
            Assert.IsFalse(File.Exists(DbPath), "a dry run without a journal must not even connect");
        }

        [TestMethod]
        public async Task DryRun_ReportsMissingEmbeddedFiles()
        {
            Write("01.sql", "INSERT INTO t VALUES (<DnPJson>missing.json</DnPJson>);");
            var options = Options("01.sql");
            options.DryRun = true;
            options.ErrorAction = ScriptErrorAction.Continue;

            var result = await SqlScriptRunner.RunAsync(options);

            Assert.AreEqual(1, result.StatementsFailed);
        }

        [TestMethod]
        public async Task DryRun_WithJournal_SkipsAppliedFiles_WithoutWriting()
        {
            Write("01.sql", "CREATE TABLE t (v INTEGER);");
            var options = Options("01.sql");
            options.JournalTable = Journal;
            await SqlScriptRunner.RunAsync(options);

            Write("02.sql", "INSERT INTO t VALUES (1);");
            options.Files = new List<string> { "01.sql", "02.sql" };
            options.DryRun = true;
            var result = await SqlScriptRunner.RunAsync(options);

            Assert.AreEqual(1, result.SkippedFiles.Count);
            Assert.AreEqual(1, result.StatementsPlanned);
            Assert.AreEqual(0, Query("SELECT v FROM t").Count);
            CollectionAssert.AreEqual(new[] { "01.sql" }, Query($"SELECT ScriptName FROM {Journal}"));
        }

        [TestMethod]
        public async Task FailedStatement_CarriesProviderErrorCode()
        {
            Write("01.sql", "INSERT INTO nope VALUES (1);");

            var result = await SqlScriptRunner.RunAsync(Options("01.sql"));

            Assert.AreEqual("1", result.Failures[0].ErrorCode, "SQLITE_ERROR");
            Assert.IsNotNull(result.Failures[0].Exception);
        }

        [TestMethod]
        public async Task NegativeCommandTimeout_Throws()
        {
            var options = Options("01.sql");
            options.CommandTimeout = -1;
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => SqlScriptRunner.RunAsync(options));
        }

        [TestMethod]
        public async Task SemicolonSeparator_RunsEachStatementSeparately()
        {
            Write("01.sql", "CREATE TABLE t (v INTEGER);\nINSERT INTO t VALUES (1);\nINSERT INTO t VALUES (2);");
            var options = Options("01.sql");
            options.StatementSeparator = StatementSeparator.Semicolon;

            var result = await SqlScriptRunner.RunAsync(options);

            Assert.AreEqual(3, result.StatementsSucceeded);
        }

        private const string CreateWorkflows =
            "CREATE TABLE Workflows (Name TEXT PRIMARY KEY, JsonDefinition TEXT, IsProduction INTEGER, IsActive INTEGER, IsValid INTEGER, CreatedAt TEXT, UpdatedAt TEXT, Version INTEGER);";

        private const string InsertWorkflow =
            "INSERT INTO Workflows (Name, JsonDefinition, IsProduction, IsActive, IsValid, CreatedAt, UpdatedAt, Version) VALUES ('wf1', <DnPJson>wf.json</DnPJson>, 1, 1, 1, '2026-01-01', '2026-01-02', {0});";

        [TestMethod]
        public async Task WorkflowUpsert_Enabled_UpdatesExistingRow()
        {
            Write("wf.json", "{ \"steps\": [1, 2] }");
            Write("01.sql", CreateWorkflows);
            Write("02.sql", string.Format(InsertWorkflow, 1));
            Write("03.sql", string.Format(InsertWorkflow, 2));
            var options = Options("01.sql", "02.sql", "03.sql");
            options.EnableWorkflowUpsert = true;

            var result = await SqlScriptRunner.RunAsync(options);

            Assert.IsTrue(result.Success, string.Join("; ", result.Failures.Select(f => f.Error)));
            CollectionAssert.AreEqual(new[] { "2" }, Query("SELECT Version FROM Workflows"));
            CollectionAssert.AreEqual(new[] { "{\"steps\":[1,2]}" }, Query("SELECT JsonDefinition FROM Workflows"));
        }

        [TestMethod]
        public async Task WorkflowUpsert_Disabled_RunsAPlainInsert()
        {
            Write("wf.json", "{ \"steps\": [1] }");
            Write("01.sql", CreateWorkflows);
            Write("02.sql", string.Format(InsertWorkflow, 1));
            Write("03.sql", string.Format(InsertWorkflow, 2));
            var options = Options("01.sql", "02.sql", "03.sql");
            options.ErrorAction = ScriptErrorAction.Continue;

            var result = await SqlScriptRunner.RunAsync(options);

            Assert.AreEqual(1, result.StatementsFailed, "the second plain INSERT violates the primary key");
            CollectionAssert.AreEqual(new[] { "1" }, Query("SELECT Version FROM Workflows"));
        }
    }
}
