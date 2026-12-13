using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Collections.Generic;
using System.Linq;

namespace Dnp.ScriptRunner.Tests
{
    [TestClass]
    public class SqlHelpersTests
    {
        private static string[] Split(string sql, StatementSeparator mode) => SqlHelpers.SplitStatements(sql, mode).ToArray();

        [TestMethod]
        public void GoOnly_IsTheDefaultBehavior()
        {
            CollectionAssert.AreEqual(new[] { "A; B;", "C;" }, Split("A; B;\nGO\nC;", StatementSeparator.GoOnly));
        }

        [TestMethod]
        public void Semicolon_SplitsAndDropsTheSeparator()
        {
            CollectionAssert.AreEqual(new[] { "SELECT 1", "SELECT 2" }, Split("SELECT 1;\nSELECT 2;", StatementSeparator.Semicolon));
        }

        [TestMethod]
        public void Semicolon_IgnoresSemicolonsInLiteralsIdentifiersAndComments()
        {
            var sql = "INSERT INTO t VALUES ('a;b', 'it''s;');\n" +
                      "SELECT \"x;y\", [p;q], `m;n` FROM t; -- trailing; comment\n" +
                      "/* block ; comment */ SELECT 3;";
            var parts = Split(sql, StatementSeparator.Semicolon);
            Assert.AreEqual(3, parts.Length);
            Assert.AreEqual("INSERT INTO t VALUES ('a;b', 'it''s;')", parts[0]);
            Assert.AreEqual("SELECT \"x;y\", [p;q], `m;n` FROM t", parts[1]);
            // A comment after a ';' belongs to the next statement
            StringAssert.StartsWith(parts[2], "-- trailing; comment");
        }

        [TestMethod]
        public void Semicolon_SkipsCommentOnlyPieces()
        {
            CollectionAssert.AreEqual(new[] { "SELECT 1" }, Split("SELECT 1;\n-- the end\n", StatementSeparator.Semicolon));
        }

        [TestMethod]
        public void Semicolon_KeepsDollarQuotedBodiesTogether()
        {
            var sql = "CREATE FUNCTION f() RETURNS int AS $$ BEGIN RETURN 1; END; $$ LANGUAGE plpgsql;\n" +
                      "CREATE FUNCTION g() RETURNS int AS $body$ SELECT 1; $body$ LANGUAGE sql;\nSELECT f();";
            var parts = Split(sql, StatementSeparator.Semicolon);
            Assert.AreEqual(3, parts.Length);
            StringAssert.EndsWith(parts[0], "LANGUAGE plpgsql");
        }

        [TestMethod]
        public void Semicolon_KeepsBeginEndBlocksTogether()
        {
            var sql = "CREATE TRIGGER trg AFTER INSERT ON t BEGIN\n  UPDATE c SET n = n + 1;\n  INSERT INTO log VALUES (CASE WHEN 1 = 1 THEN 'a' ELSE 'b' END);\nEND;\nSELECT 1;";
            var parts = Split(sql, StatementSeparator.Semicolon);
            Assert.AreEqual(2, parts.Length);
            StringAssert.EndsWith(parts[0], "END");
        }

        [TestMethod]
        public void Semicolon_EndIfDoesNotCloseTheBlock()
        {
            var sql = "CREATE PROCEDURE p() BEGIN IF x THEN SELECT 1; END IF; SELECT 2; END;\nSELECT 3;";
            Assert.AreEqual(2, Split(sql, StatementSeparator.Semicolon).Length);
        }

        [TestMethod]
        public void Semicolon_BeginTransactionIsNotABlock()
        {
            var sql = "BEGIN TRANSACTION;\nINSERT INTO t VALUES (1);\nCOMMIT;\nBEGIN;\nSELECT 1;";
            Assert.AreEqual(5, Split(sql, StatementSeparator.Semicolon).Length);
        }

        [TestMethod]
        public void OracleSlash_TrimsSemicolonsFromPlainSql()
        {
            CollectionAssert.AreEqual(
                new[] { "CREATE TABLE t (v NUMBER)", "INSERT INTO t VALUES (1)" },
                Split("CREATE TABLE t (v NUMBER);\nINSERT INTO t VALUES (1);\n", StatementSeparator.OracleSlash));
        }

        [TestMethod]
        public void OracleSlash_KeepsPlSqlBlocksWhole()
        {
            var sql = "CREATE TABLE t (v NUMBER);\n" +
                      "DECLARE\n  n NUMBER;\nBEGIN\n  SELECT COUNT(*) INTO n FROM t;\nEND;\n/\n" +
                      "CREATE OR REPLACE PROCEDURE p AS\n  x NUMBER;\nBEGIN\n  x := 1;\nEND;\n/\n" +
                      "INSERT INTO t VALUES (q'[it's; fine]');";
            var parts = Split(sql, StatementSeparator.OracleSlash);
            Assert.AreEqual(4, parts.Length);
            Assert.AreEqual("CREATE TABLE t (v NUMBER)", parts[0]);
            StringAssert.StartsWith(parts[1], "DECLARE");
            StringAssert.EndsWith(parts[1], "END;");
            StringAssert.StartsWith(parts[2], "CREATE OR REPLACE PROCEDURE p");
            StringAssert.EndsWith(parts[2], "END;");
            Assert.AreEqual("INSERT INTO t VALUES (q'[it's; fine]')", parts[3]);
        }

        [TestMethod]
        [DataRow("# Release 2026.12: schema changes", "")]
        [DataRow("   -- indented comment", "")]
        [DataRow("01_schema.sql   # creates the core tables", "01_schema.sql")]
        [DataRow("01_schema.sql -- creates the core tables", "01_schema.sql")]
        [DataRow(">> nested/list.txt  # reference data", ">> nested/list.txt")]
        [DataRow("issue#42_fix.sql", "issue#42_fix.sql")]
        [DataRow("a--b.sql", "a--b.sql")]
        [DataRow("  02_data.sql  ", "02_data.sql")]
        public void StripListComment_RemovesFullLineAndTrailingComments(string line, string expected)
        {
            Assert.AreEqual(expected, ScriptHelpers.StripListComment(line));
        }

        [TestMethod]
        public void ReplaceVariables_ReplacesCaseInsensitively()
        {
            var vars = new Dictionary<string, string> { ["Schema"] = "dbo" };
            Assert.AreEqual("SELECT * FROM dbo.t, dbo.u", ScriptHelpers.ReplaceVariables("SELECT * FROM $(Schema).t, $(SCHEMA).u", vars, useEnvironment: false));
        }

        [TestMethod]
        public void ReplaceVariables_ListsEveryMissingName()
        {
            var ex = Assert.Throws<ScriptVariableException>(() =>
                ScriptHelpers.ReplaceVariables("$(A) $(B) $(A)", new Dictionary<string, string>(), useEnvironment: false));
            CollectionAssert.AreEqual(new[] { "A", "B" }, ex.MissingNames.ToArray());
        }
    }
}
