using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Dnp.ScriptRunner.Tests
{
    // A throwaway SQLite database file and script folder per test
    public abstract class SqliteTestBase
    {
        protected string Dir { get; private set; } = string.Empty;
        protected string ConnectionString { get; private set; } = string.Empty;
        protected string DbPath => Path.Combine(Dir, "test.db");

        [TestInitialize]
        public void Setup()
        {
            Dir = Path.Combine(Path.GetTempPath(), "sr-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Dir);
            // Pooling off so the database file is released and can be deleted after each test
            ConnectionString = $"Data Source={DbPath};Pooling=False";
        }

        [TestCleanup]
        public void Cleanup()
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(Dir, recursive: true); } catch (IOException) { }
        }

        protected string Write(string relativePath, string content)
        {
            var full = Path.Combine(Dir, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
            return full;
        }

        protected ScriptRunOptions Options(params string[] files) => new(DatabaseProvider.Sqlite, ConnectionString)
        {
            ScriptDirectory = Dir,
            Files = files.ToList()
        };

        protected List<string> Query(string sql)
        {
            using var conn = new SqliteConnection(ConnectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            using var reader = cmd.ExecuteReader();
            var rows = new List<string>();
            while (reader.Read()) rows.Add(Convert.ToString(reader.GetValue(0))!);
            return rows;
        }
    }
}
