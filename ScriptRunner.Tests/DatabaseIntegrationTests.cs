using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MySql.Data.MySqlClient;
using Npgsql;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Dnp.ScriptRunner.Tests
{
    /// <summary>
    /// Runs the engine against real PostgreSQL, SQL Server and MySQL servers. Each provider's tests run only when its
    /// connection string is in the environment (SCRIPTRUNNER_TEST_POSTGRES, SCRIPTRUNNER_TEST_SQLSERVER,
    /// SCRIPTRUNNER_TEST_MYSQL), as in the database-tests workflow; otherwise they are reported as skipped.
    /// Every test uses its own uniquely named tables, so runs never see each other's data.
    /// </summary>
    [TestClass]
    [TestCategory("Database")]
    public sealed class DatabaseIntegrationTests
    {
        private static readonly ConcurrentDictionary<DatabaseProvider, Task> Reachable = new();

        private string _dir = string.Empty;
        private string _id = string.Empty;
        private readonly List<(DatabaseProvider Provider, string Table)> _tables = new();

        [TestInitialize]
        public void Setup()
        {
            _id = Guid.NewGuid().ToString("N")[..10];
            _dir = Path.Combine(Path.GetTempPath(), "sr-dbtests-" + _id);
            Directory.CreateDirectory(_dir);
        }

        [TestCleanup]
        public void Cleanup()
        {
            foreach (var (provider, table) in _tables)
            {
                try { Exec(provider, $"DROP TABLE IF EXISTS {table}"); } catch (DbException) { }
            }
            try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
        }

        // ---- tests ----

        [TestMethod]
        [DataRow(DatabaseProvider.PostgreSQL)]
        [DataRow(DatabaseProvider.SqlServer)]
        [DataRow(DatabaseProvider.MySQL)]
        public async Task Journal_AppliesEachScriptOnce(DatabaseProvider provider)
        {
            var cs = await ConnectionFor(provider);
            var items = Table(provider, "items");
            var journal = Table(provider, "journal");
            Write("001_create.sql", $"CREATE TABLE {items} (id INT NOT NULL PRIMARY KEY, name VARCHAR(50) NOT NULL)");
            Write("002_seed.sql", $"INSERT INTO {items} (id, name) VALUES (1, 'one')");

            var first = await SqlScriptRunner.RunAsync(Options(provider, cs, journal));
            AssertSucceeded(first);
            Assert.HasCount(2, first.ExecutedFiles);

            Write("003_more.sql", $"INSERT INTO {items} (id, name) VALUES (2, 'two')");
            var second = await SqlScriptRunner.RunAsync(Options(provider, cs, journal));
            AssertSucceeded(second);
            Assert.HasCount(1, second.ExecutedFiles);
            Assert.HasCount(2, second.SkippedFiles);

            Assert.AreEqual(2L, Scalar(provider, $"SELECT COUNT(*) FROM {items}"));
            CollectionAssert.AreEqual(
                new[] { "001_create.sql", "002_seed.sql", "003_more.sql" },
                Rows(provider, $"SELECT ScriptName FROM {journal} ORDER BY ScriptName"));
        }

        [TestMethod]
        [DataRow(DatabaseProvider.PostgreSQL)]
        [DataRow(DatabaseProvider.SqlServer)]
        [DataRow(DatabaseProvider.MySQL)]
        public async Task Journal_ChangedScriptStopsTheRun(DatabaseProvider provider)
        {
            var cs = await ConnectionFor(provider);
            var items = Table(provider, "items");
            var journal = Table(provider, "journal");
            Write("001_create.sql", $"CREATE TABLE {items} (id INT NOT NULL PRIMARY KEY)");
            AssertSucceeded(await SqlScriptRunner.RunAsync(Options(provider, cs, journal)));

            Write("001_create.sql", $"CREATE TABLE {items} (id INT NOT NULL PRIMARY KEY, extra INT NULL)");
            Write("002_seed.sql", $"INSERT INTO {items} (id) VALUES (1)");
            var result = await SqlScriptRunner.RunAsync(Options(provider, cs, journal));

            Assert.IsFalse(result.Success);
            Assert.IsEmpty(result.ExecutedFiles, "nothing may run after a checksum mismatch");
            Assert.AreEqual(0L, Scalar(provider, $"SELECT COUNT(*) FROM {items}"));
        }

        [TestMethod]
        [DataRow(DatabaseProvider.PostgreSQL)]
        [DataRow(DatabaseProvider.SqlServer)]
        [DataRow(DatabaseProvider.MySQL)]
        public async Task TransactionPerFile_RollsBackFailedFile(DatabaseProvider provider)
        {
            var cs = await ConnectionFor(provider);
            var items = Table(provider, "items");
            var journal = Table(provider, "journal");
            // The table exists before the run, so only data changes are tested here: those roll back on every provider
            Exec(provider, $"CREATE TABLE {items} (id INT NOT NULL PRIMARY KEY)");
            Write("001_bad.sql", $"INSERT INTO {items} (id) VALUES (1)\nGO\nINSERT INTO {items} (id) VALUES (1)");

            var options = Options(provider, cs, journal);
            options.TransactionPerFile = true;
            var result = await SqlScriptRunner.RunAsync(options);

            Assert.IsFalse(result.Success);
            CollectionAssert.Contains(result.RolledBackFiles.Select(Path.GetFileName).ToList(), "001_bad.sql");
            Assert.AreEqual(0L, Scalar(provider, $"SELECT COUNT(*) FROM {items}"), "the first insert must be rolled back");
            Assert.AreEqual(0L, Scalar(provider, $"SELECT COUNT(*) FROM {journal}"), "a failed file must not be journaled");
        }

        [TestMethod]
        [DataRow(DatabaseProvider.PostgreSQL)]
        [DataRow(DatabaseProvider.SqlServer)]
        public async Task TransactionPerFile_RollsBackDdl_WhereSupported(DatabaseProvider provider)
        {
            var cs = await ConnectionFor(provider);
            var items = Table(provider, "items");
            Write("001_bad.sql", $"CREATE TABLE {items} (id INT NOT NULL PRIMARY KEY)\nGO\nSELECT * FROM {Table(provider, "missing")}");

            var options = Options(provider, cs, journal: null);
            options.TransactionPerFile = true;
            var result = await SqlScriptRunner.RunAsync(options);

            Assert.IsFalse(result.Success);
            Assert.Throws<DbException>(() => Scalar(provider, $"SELECT COUNT(*) FROM {items}"),
                "the CREATE TABLE must be rolled back");
        }

        [TestMethod]
        [DataRow(DatabaseProvider.PostgreSQL, "42P01")]
        [DataRow(DatabaseProvider.SqlServer, "208")]
        [DataRow(DatabaseProvider.MySQL, "1146")]
        public async Task Failure_ReportsProviderErrorCode(DatabaseProvider provider, string expectedCode)
        {
            var cs = await ConnectionFor(provider);
            Write("001_bad.sql", $"SELECT * FROM {Table(provider, "missing")}");

            var result = await SqlScriptRunner.RunAsync(Options(provider, cs, journal: null));

            Assert.HasCount(1, result.Failures);
            Assert.AreEqual(expectedCode, result.Failures[0].ErrorCode);
        }

        [TestMethod]
        [DataRow(DatabaseProvider.PostgreSQL, StatementSeparator.Semicolon)]
        [DataRow(DatabaseProvider.SqlServer, StatementSeparator.GoOnly)]
        [DataRow(DatabaseProvider.MySQL, StatementSeparator.Semicolon)]
        public async Task SeparatorsAndVariables_Work(DatabaseProvider provider, StatementSeparator separator)
        {
            var cs = await ConnectionFor(provider);
            var items = Table(provider, "items");
            var sep = separator == StatementSeparator.GoOnly ? "\nGO\n" : ";\n";
            Write("001.sql",
                $"CREATE TABLE $(Table) (id INT NOT NULL PRIMARY KEY, name VARCHAR(50) NOT NULL){sep}" +
                $"-- a comment; with a semicolon\n" +
                $"INSERT INTO $(Table) (id, name) VALUES (1, 'a;b'){sep}" +
                $"INSERT INTO $(Table) (id, name) VALUES (2, '$(Name)'){sep}");

            var options = Options(provider, cs, journal: null);
            options.StatementSeparator = separator;
            options.Variables = new Dictionary<string, string> { ["Table"] = items, ["Name"] = "from-var" };
            var result = await SqlScriptRunner.RunAsync(options);

            AssertSucceeded(result);
            Assert.AreEqual(3, result.StatementsSucceeded);
            CollectionAssert.AreEqual(new[] { "a;b", "from-var" }, Rows(provider, $"SELECT name FROM {items} ORDER BY id"));
        }

        // ---- helpers ----

        private static string? EnvironmentConnection(DatabaseProvider provider) => Environment.GetEnvironmentVariable(provider switch
        {
            DatabaseProvider.PostgreSQL => "SCRIPTRUNNER_TEST_POSTGRES",
            DatabaseProvider.SqlServer => "SCRIPTRUNNER_TEST_SQLSERVER",
            DatabaseProvider.MySQL => "SCRIPTRUNNER_TEST_MYSQL",
            _ => throw new ArgumentOutOfRangeException(nameof(provider))
        });

        /// <summary>The provider's connection string, after waiting for the server to accept connections; skips the test when none is configured.</summary>
        private static async Task<string> ConnectionFor(DatabaseProvider provider)
        {
            var cs = EnvironmentConnection(provider);
            if (string.IsNullOrWhiteSpace(cs))
                Assert.Inconclusive($"No {provider} test database configured.");
            await Reachable.GetOrAdd(provider, p => WaitUntilReachable(p, cs!));
            return cs!;
        }

        // Containers can report healthy before the server accepts logins (SQL Server especially), so retry for a while
        private static async Task WaitUntilReachable(DatabaseProvider provider, string cs)
        {
            var deadline = DateTime.UtcNow.AddMinutes(2);
            while (true)
            {
                try
                {
                    using var conn = Open(provider, cs);
                    return;
                }
                catch (Exception) when (DateTime.UtcNow < deadline)
                {
                    await Task.Delay(TimeSpan.FromSeconds(2));
                }
            }
        }

        private static DbConnection Open(DatabaseProvider provider, string cs)
        {
            DbConnection conn = provider switch
            {
                DatabaseProvider.PostgreSQL => new NpgsqlConnection(cs),
                DatabaseProvider.SqlServer => new SqlConnection(cs),
                DatabaseProvider.MySQL => new MySqlConnection(cs),
                _ => throw new ArgumentOutOfRangeException(nameof(provider))
            };
            conn.Open();
            return conn;
        }

        /// <summary>A unique lower-case table name for this test, dropped afterwards.</summary>
        private string Table(DatabaseProvider provider, string name)
        {
            var table = $"sr_{_id}_{name}";
            _tables.Add((provider, table));
            return table;
        }

        private void Write(string name, string content) => File.WriteAllText(Path.Combine(_dir, name), content);

        private ScriptRunOptions Options(DatabaseProvider provider, string cs, string? journal) => new(provider, cs)
        {
            ScriptDirectory = _dir,
            JournalTable = journal,
            CommandTimeout = 60
        };

        private static void AssertSucceeded(ScriptRunResult result) =>
            Assert.IsTrue(result.Success, string.Join(Environment.NewLine, result.Failures.Select(f => $"{f.FilePath} #{f.StatementNumber}: {f.Error}")));

        private static void Exec(DatabaseProvider provider, string sql)
        {
            using var conn = Open(provider, EnvironmentConnection(provider)!);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        private static long Scalar(DatabaseProvider provider, string sql)
        {
            using var conn = Open(provider, EnvironmentConnection(provider)!);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            return Convert.ToInt64(cmd.ExecuteScalar());
        }

        private static string[] Rows(DatabaseProvider provider, string sql)
        {
            using var conn = Open(provider, EnvironmentConnection(provider)!);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            using var reader = cmd.ExecuteReader();
            var rows = new List<string>();
            while (reader.Read()) rows.Add(Convert.ToString(reader.GetValue(0))!.Trim());
            return rows.ToArray();
        }
    }
}
