/*
 * Copyright (c) 2026 Doughnuts Publishing
 * All rights reserved.
 *
 * Author: Doughnuts Publishing
 * Licensed under the MIT License. See LICENSE in project root for license details.
 */

using System;
using System.Data;
using System.Data.Common;
using System.Globalization;

namespace Dnp.ScriptRunner
{
    /// <summary>Outcome of one command: null <see cref="Error"/> means success.</summary>
    internal readonly record struct ExecResult(Exception? Error, string? ErrorCode)
    {
        public static ExecResult Ok => default;
        public bool Succeeded => Error == null;
    }

    /// <summary>Values of one row of the Workflows table, parsed from an INSERT INTO Workflows statement.</summary>
    internal sealed record WorkflowRecord(string Name, string JsonDefinition, int IsProduction, int IsActive, int IsValid,
        DateTime CreatedAt, DateTime UpdatedAt, int Version);

    /// <summary>
    /// Shared ADO.NET plumbing for every provider: opening, executing (async, cancellable, with a timeout),
    /// transactions and parameterized commands. Each provider supplies its connection type and its schema generators.
    /// </summary>
    internal abstract class DbExecutorBase : IDisposable
    {
        private DbConnection? _connection;
        private DbTransaction? _transaction;

        /// <summary>Creates (but does not open) the provider connection. Providers also keep a typed reference.</summary>
        protected abstract DbConnection CreateConnection(string connectionString);

        /// <summary>Prefix for named parameters ('@' for most providers, ':' for Oracle).</summary>
        protected virtual string ParameterPrefix => "@";

        /// <summary>DbType used for timestamp parameters.</summary>
        protected virtual DbType TimestampDbType => DbType.DateTime;

        /// <summary>False where DDL statements commit implicitly (MySQL, Oracle), so a rollback cannot undo them.</summary>
        public virtual bool SupportsTransactionalDdl => true;

        /// <summary>Provider error number or SQLSTATE for a database exception.</summary>
        protected virtual string? GetErrorCode(DbException ex) =>
            ex.SqlState ?? (ex.ErrorCode != 0 ? ex.ErrorCode.ToString(CultureInfo.InvariantCulture) : null);

        /// <summary>Lets a provider set a JSON-specific parameter type (e.g. jsonb on PostgreSQL).</summary>
        protected virtual void ConfigureJsonParameter(DbParameter parameter) => parameter.DbType = DbType.String;

        protected DbConnection Connection => _connection ?? throw new InvalidOperationException("Connection is not open.");

        public void Open(string connectionString)
        {
            _connection = CreateConnection(connectionString);
            _connection.Open();
        }

        public async Task OpenAsync(string connectionString, CancellationToken cancellationToken)
        {
            _connection = CreateConnection(connectionString);
            await _connection.OpenAsync(cancellationToken);
        }

        public bool InTransaction => _transaction != null;

        public async Task BeginTransactionAsync(CancellationToken cancellationToken)
        {
            if (_transaction != null) throw new InvalidOperationException("A transaction is already active.");
            _transaction = await Connection.BeginTransactionAsync(cancellationToken);
        }

        public async Task CommitAsync(CancellationToken cancellationToken)
        {
            if (_transaction == null) return;
            try { await _transaction.CommitAsync(cancellationToken); }
            finally { await DisposeTransactionAsync(); }
        }

        public async Task RollbackAsync()
        {
            if (_transaction == null) return;
            // Never cancel a rollback: it is what puts the database back in a consistent state
            try { await _transaction.RollbackAsync(CancellationToken.None); }
            finally { await DisposeTransactionAsync(); }
        }

        private async Task DisposeTransactionAsync()
        {
            var tx = _transaction;
            _transaction = null;
            if (tx != null) await tx.DisposeAsync();
        }

        /// <summary>Creates a command bound to the current transaction (if any).</summary>
        protected DbCommand CreateCommand(string sql, int timeoutSeconds)
        {
            var cmd = Connection.CreateCommand();
            cmd.CommandText = sql;
            cmd.CommandTimeout = timeoutSeconds;
            cmd.Transaction = _transaction;
            return cmd;
        }

        /// <summary>
        /// Runs a statement. Database errors are returned, not thrown; cancellation always throws
        /// <see cref="OperationCanceledException"/>, whatever exception the driver used to signal it.
        /// </summary>
        public async Task<ExecResult> ExecuteNonQueryAsync(string sql, int timeoutSeconds, CancellationToken cancellationToken)
        {
            await using var cmd = CreateCommand(sql, timeoutSeconds);
            try
            {
                await cmd.ExecuteNonQueryAsync(cancellationToken);
                return ExecResult.Ok;
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }
            catch (DbException ex)
            {
                return new ExecResult(ex, GetErrorCode(ex));
            }
            catch (Exception ex)
            {
                return new ExecResult(ex, null);
            }
        }

        /// <summary>
        /// Builds a parameterized command. Write placeholders as {0}, {1}... in <paramref name="sqlFormat"/>; they become
        /// provider-style named parameters (@p0 or :p0) bound in order.
        /// </summary>
        protected DbCommand CreateParameterizedCommand(string sqlFormat, int timeoutSeconds, params object?[] values)
        {
            var names = new object[values.Length];
            for (var i = 0; i < values.Length; i++) names[i] = ParameterPrefix + "p" + i;

            var cmd = CreateCommand(string.Format(CultureInfo.InvariantCulture, sqlFormat, names), timeoutSeconds);
            for (var i = 0; i < values.Length; i++)
            {
                var p = cmd.CreateParameter();
                p.ParameterName = (string)names[i];
                p.Value = values[i] ?? DBNull.Value;
                if (values[i] is DateTime) p.DbType = TimestampDbType;
                cmd.Parameters.Add(p);
            }
            return cmd;
        }

        /// <summary>Runs a parameterized statement (see <see cref="CreateParameterizedCommand"/>). Throws on error.</summary>
        public async Task ExecuteAsync(string sqlFormat, int timeoutSeconds, CancellationToken cancellationToken, params object?[] values)
        {
            await using var cmd = CreateParameterizedCommand(sqlFormat, timeoutSeconds, values);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        /// <summary>Runs a query and returns every row as an array of column values. Throws on error.</summary>
        public async Task<List<object?[]>> QueryAsync(string sql, int timeoutSeconds, CancellationToken cancellationToken)
        {
            await using var cmd = CreateCommand(sql, timeoutSeconds);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            var rows = new List<object?[]>();
            while (await reader.ReadAsync(cancellationToken))
            {
                var row = new object?[reader.FieldCount];
                for (var i = 0; i < row.Length; i++) row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                rows.Add(row);
            }
            return rows;
        }

        /// <summary>
        /// Inserts or updates a row of the Workflows table by Name. Runs inside the current transaction when there is
        /// one, otherwise in its own.
        /// </summary>
        public async Task<ExecResult> ExecuteUpsertWorkflowAsync(WorkflowRecord w, int timeoutSeconds, CancellationToken cancellationToken)
        {
            var ownTransaction = !InTransaction;
            try
            {
                if (ownTransaction) await BeginTransactionAsync(cancellationToken);

                bool exists;
                await using (var check = CreateParameterizedCommand("SELECT COUNT(*) FROM Workflows WHERE Name = {0}", timeoutSeconds, w.Name))
                {
                    exists = Convert.ToInt32(await check.ExecuteScalarAsync(cancellationToken) ?? 0, CultureInfo.InvariantCulture) > 0;
                }

                // Parameter order matches placeholder order, so providers that bind by position (Oracle) work too
                await using var cmd = exists
                    ? CreateParameterizedCommand(
                        "UPDATE Workflows SET JsonDefinition = {0}, IsProduction = {1}, IsActive = {2}, IsValid = {3}, UpdatedAt = {4}, Version = {5} WHERE Name = {6}",
                        timeoutSeconds, w.JsonDefinition, w.IsProduction, w.IsActive, w.IsValid, w.UpdatedAt, w.Version, w.Name)
                    : CreateParameterizedCommand(
                        "INSERT INTO Workflows (Name, JsonDefinition, IsProduction, IsActive, IsValid, CreatedAt, UpdatedAt, Version) VALUES ({0}, {1}, {2}, {3}, {4}, {5}, {6}, {7})",
                        timeoutSeconds, w.Name, w.JsonDefinition, w.IsProduction, w.IsActive, w.IsValid, w.CreatedAt, w.UpdatedAt, w.Version);
                ConfigureJsonParameter(cmd.Parameters[exists ? 0 : 1]);
                await cmd.ExecuteNonQueryAsync(cancellationToken);

                if (ownTransaction) await CommitAsync(cancellationToken);
                return ExecResult.Ok;
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                if (ownTransaction) await RollbackAsync();
                throw new OperationCanceledException(cancellationToken);
            }
            catch (Exception ex)
            {
                if (ownTransaction) await RollbackAsync();
                return new ExecResult(ex, ex is DbException db ? GetErrorCode(db) : null);
            }
        }

        // Generates a schema create script (DDL) for all user tables reachable via the current connection
        public abstract string GenerateSchemaScript();

        // Generates INSERT statements for the current data in all user tables reachable via the current connection
        public abstract string GenerateDataScript();

        public void Dispose()
        {
            try
            {
                _transaction?.Dispose();
                _connection?.Close();
                _connection?.Dispose();
            }
            catch
            {
                // Closing a broken connection can throw; nothing useful to do with that during disposal
            }
        }
    }
}
