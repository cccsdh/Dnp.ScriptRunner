using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Dnp.ScriptRunner.Tests
{
    // End-to-end tests of SqlScriptRunner against a throwaway SQLite database file. No server required.
    [TestClass]
    public class RunEngineTests
    {
        private string _dir = string.Empty;
        private string _connectionString = string.Empty;

        [TestInitialize]
        public void Setup()
        {
            _dir = Path.Combine(Path.GetTempPath(), "sr-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
            // Pooling off so the database file is released and can be deleted after each test
            _connectionString = $"Data Source={Path.Combine(_dir, "test.db")};Pooling=False";
        }

        [TestCleanup]
        public void Cleanup()
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
        }

        private string Write(string relativePath, string content)
        {
            var full = Path.Combine(_dir, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
            return full;
        }

        private ScriptRunOptions Options(params string[] files) => new(DatabaseProvider.Sqlite, _connectionString)
        {
            ScriptDirectory = _dir,
            Files = files.ToList()
        };

        private List<string> Query(string sql)
        {
            using var conn = new SqliteConnection(_connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            using var reader = cmd.ExecuteReader();
            var rows = new List<string>();
            while (reader.Read()) rows.Add(Convert.ToString(reader.GetValue(0))!);
            return rows;
        }

        [TestMethod]
        public async Task FolderRun_ExecutesSqlFilesInNameOrder()
        {
            Write("02_insert_b.sql", "INSERT INTO log (name) VALUES ('b');");
            Write("01_create.sql", "CREATE TABLE log (id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT);");
            Write("03_insert_c.sql", "INSERT INTO log (name) VALUES ('c');");

            var result = await SqlScriptRunner.RunAsync(Options());

            Assert.IsTrue(result.Success);
            CollectionAssert.AreEqual(
                new[] { "01_create.sql", "02_insert_b.sql", "03_insert_c.sql" },
                result.ExecutedFiles.Select(Path.GetFileName).ToArray());
            CollectionAssert.AreEqual(new[] { "b", "c" }, Query("SELECT name FROM log ORDER BY id"));
        }

        [TestMethod]
        public async Task ListFile_FollowsNestedReferences_AndRunsEachFileOnce()
        {
            Write("01_create.sql", "CREATE TABLE log (name TEXT);");
            Write("sub/02_insert.sql", "INSERT INTO log VALUES ('x');");
            Write("main.txt", "01_create.sql\n>> sub/sub.txt\n");
            // The nested list refers back to the main list: the cycle must not re-run anything
            Write("sub/sub.txt", "02_insert.sql\n>> ../main.txt\n");

            var result = await SqlScriptRunner.RunAsync(Options("main.txt"));

            Assert.IsTrue(result.Success);
            Assert.AreEqual(2, result.ExecutedFiles.Count);
            CollectionAssert.AreEqual(new[] { "x" }, Query("SELECT name FROM log"));
        }

        [TestMethod]
        public async Task GoSeparatedBatches_RunAsSeparateStatements()
        {
            Write("01.sql", "CREATE TABLE t (v INTEGER);\nGO\nINSERT INTO t VALUES (1);\ngo\nINSERT INTO t VALUES (2);\n");

            var result = await SqlScriptRunner.RunAsync(Options("01.sql"));

            Assert.IsTrue(result.Success);
            Assert.AreEqual(3, result.StatementsSucceeded);
        }

        [TestMethod]
        public async Task EmbeddedJsonTag_IsInlinedAsNormalizedLiteral()
        {
            Write("data/doc.json", "{\n  \"name\": \"O'Brien\",\n  \"n\": 1\n}");
            Write("01.sql", "CREATE TABLE docs (body TEXT);\nGO\nINSERT INTO docs VALUES (<DnPJson>data/doc.json</DnPJson>);");

            var result = await SqlScriptRunner.RunAsync(Options("01.sql"));

            Assert.IsTrue(result.Success, string.Join("; ", result.Failures.Select(f => f.Error)));
            CollectionAssert.AreEqual(new[] { "{\"name\":\"O\\u0027Brien\",\"n\":1}" }, Query("SELECT body FROM docs"));
        }

        [TestMethod]
        public async Task EmbeddedTag_MissingFile_FailsTheStatement()
        {
            Write("01.sql", "CREATE TABLE docs (body TEXT);\nGO\nINSERT INTO docs VALUES (<DnPJson>missing.json</DnPJson>);");
            var options = Options("01.sql");
            options.ErrorAction = ScriptErrorAction.Continue;

            var result = await SqlScriptRunner.RunAsync(options);

            Assert.IsFalse(result.Success);
            Assert.AreEqual(1, result.StatementsFailed);
            StringAssert.Contains(result.Failures[0].Error, "missing.json");
            Assert.AreEqual(0, Query("SELECT body FROM docs").Count);
        }

        [TestMethod]
        public async Task ErrorAction_Stop_StopsTheWholeRun()
        {
            Write("01.sql", "CREATE TABLE t (v INTEGER);\nGO\nINSERT INTO nope VALUES (1);\nGO\nINSERT INTO t VALUES (1);");
            Write("02.sql", "INSERT INTO t VALUES (2);");
            var options = Options("01.sql", "02.sql");
            options.ErrorAction = ScriptErrorAction.Stop;

            var result = await SqlScriptRunner.RunAsync(options);

            Assert.IsTrue(result.Stopped);
            Assert.AreEqual(1, result.StatementsSucceeded);
            Assert.AreEqual(1, result.StatementsFailed);
            Assert.AreEqual(1, result.ExecutedFiles.Count);
            Assert.AreEqual(0, Query("SELECT v FROM t").Count);
        }

        [TestMethod]
        public async Task ErrorAction_SkipFile_MovesToTheNextFile()
        {
            Write("01.sql", "CREATE TABLE t (v INTEGER);\nGO\nINSERT INTO nope VALUES (1);\nGO\nINSERT INTO t VALUES (1);");
            Write("02.sql", "INSERT INTO t VALUES (2);");
            var options = Options("01.sql", "02.sql");
            options.ErrorAction = ScriptErrorAction.SkipFile;

            var result = await SqlScriptRunner.RunAsync(options);

            Assert.IsFalse(result.Stopped);
            Assert.IsFalse(result.Success);
            CollectionAssert.AreEqual(new[] { "2" }, Query("SELECT v FROM t"));
        }

        [TestMethod]
        public async Task ErrorAction_Continue_RunsRemainingStatements()
        {
            Write("01.sql", "CREATE TABLE t (v INTEGER);\nGO\nINSERT INTO nope VALUES (1);\nGO\nINSERT INTO t VALUES (1);");
            Write("02.sql", "INSERT INTO t VALUES (2);");
            var options = Options("01.sql", "02.sql");
            options.ErrorAction = ScriptErrorAction.Continue;

            var result = await SqlScriptRunner.RunAsync(options);

            Assert.AreEqual(3, result.StatementsSucceeded);
            Assert.AreEqual(1, result.StatementsFailed);
            CollectionAssert.AreEqual(new[] { "1", "2" }, Query("SELECT v FROM t ORDER BY v"));
        }

        [TestMethod]
        public async Task OnError_Callback_OverridesErrorAction()
        {
            Write("01.sql", "CREATE TABLE t (v INTEGER);\nGO\nINSERT INTO nope VALUES (1);\nGO\nINSERT INTO t VALUES (1);");
            ScriptStatementResult? seen = null;
            var options = Options("01.sql");
            options.ErrorAction = ScriptErrorAction.Stop;
            options.OnError = failed => { seen = failed; return ScriptErrorAction.Continue; };

            var result = await SqlScriptRunner.RunAsync(options);

            Assert.IsNotNull(seen);
            Assert.AreEqual(2, seen.StatementNumber);
            Assert.AreEqual(3, seen.StatementCount);
            Assert.IsFalse(result.Stopped);
            CollectionAssert.AreEqual(new[] { "1" }, Query("SELECT v FROM t"));
        }

        [TestMethod]
        public async Task CancelledToken_Throws()
        {
            Write("01.sql", "CREATE TABLE t (v INTEGER);");
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            await Assert.ThrowsAsync<OperationCanceledException>(() => SqlScriptRunner.RunAsync(Options("01.sql"), cts.Token));
        }

        [TestMethod]
        public async Task Events_AreRaisedForFilesAndStatements()
        {
            Write("01.sql", "CREATE TABLE t (v INTEGER);");
            var kinds = new List<ScriptRunEventKind>();
            var options = Options("01.sql");
            options.OnEvent = e => kinds.Add(e.Kind);

            await SqlScriptRunner.RunAsync(options);

            CollectionAssert.AreEqual(new[]
            {
                ScriptRunEventKind.ConnectionOpened,
                ScriptRunEventKind.SqlFileStarted,
                ScriptRunEventKind.StatementSucceeded,
                ScriptRunEventKind.RunCompleted
            }, kinds);
        }

        [TestMethod]
        public async Task RunSqlAsync_ExecutesInlineSql()
        {
            var result = await SqlScriptRunner.RunSqlAsync(Options(), "CREATE TABLE t (v INTEGER);\nGO\nINSERT INTO t VALUES (7);");

            Assert.IsTrue(result.Success);
            CollectionAssert.AreEqual(new[] { "7" }, Query("SELECT v FROM t"));
        }

        [TestMethod]
        public async Task NoDirectoryAndNoFiles_Throws()
        {
            var options = new ScriptRunOptions(DatabaseProvider.Sqlite, _connectionString);
            await Assert.ThrowsAsync<ArgumentException>(() => SqlScriptRunner.RunAsync(options));
        }
    }
}
