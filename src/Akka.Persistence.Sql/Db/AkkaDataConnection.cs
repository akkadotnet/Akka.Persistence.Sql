// -----------------------------------------------------------------------
//  <copyright file="AkkaDataConnection.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Akka.Persistence.Sql.Journal.Types;
using Akka.Persistence.Sql.Snapshot;
using LinqToDB;
using LinqToDB.Data;
using LinqToDB.DataProvider;
using LinqToDB.DataProvider.SqlServer;
using LinqToDB.Data.RetryPolicy;
using LinqToDB.Internal.DataProvider.SqlServer;
using LinqToDB.Linq;
using LinqToDB.SchemaProvider;

namespace Akka.Persistence.Sql.Db
{
    public class AkkaDataConnection : IDisposable, IAsyncDisposable
    {
        private readonly DataConnection _connection;
        private readonly string _providerName;

        public AkkaDataConnection(
            string providerName,
            DataConnection connection)
        {
            _providerName = providerName.ToLower();
            _connection = connection;

            UseDateTime = _providerName.ToLowerInvariant().Contains("sqlserver");
        }

        public bool UseDateTime { get; }

        public IDataProvider DataProvider => _connection.DataProvider;

        internal bool SupportsTagTableQueryableInsert
            => DataProvider.Name.StartsWith(LinqToDB.ProviderName.SqlServer, StringComparison.OrdinalIgnoreCase)
               || DataProvider.Name.StartsWith(LinqToDB.ProviderName.PostgreSQL, StringComparison.OrdinalIgnoreCase)
               || DataProvider.Name.StartsWith(LinqToDB.ProviderName.SQLite, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Checks whether the resolved data provider supports SQL-level string aggregation
        /// (STRING_AGG for SQL Server 2017+, GROUP_CONCAT for MySQL/SQLite).
        /// Uses LinqToDB's auto-detected <see cref="SqlServerVersion"/> when available.
        /// </summary>
        internal bool SupportsStringAggregate
        {
            get
            {
                if (_connection.DataProvider is SqlServerDataProvider sqlServerProvider)
                    return sqlServerProvider.Version >= SqlServerVersion.v2017;

                // All non-SQL Server providers (PostgreSQL, MySQL, SQLite) support StringAggregate
                return true;
            }
        }

        public ValueTask DisposeAsync()
            => _connection.DisposeAsync();

        public void Dispose()
            => _connection.Dispose();

        public AkkaDataConnection Clone()
        {
            // Preserve LinqToDB 5's connection isolation, mapping and retry-policy instance.
            // Fluent methods avoid cross-TFM init-only setter signatures in LinqToDB's option records.
            var sourceConnection = _connection.TryGetDbConnection();
            var connectionOptions = _connection.Options.ConnectionOptions;
            var connectionFactory = connectionOptions.DbConnection is null && connectionOptions.DbTransaction is null
                ? connectionOptions.ConnectionFactory
                : null;
            var clonedConnection = TryCloneConnection(sourceConnection)
                                   ?? connectionFactory?.Invoke(_connection.Options)
                                   ?? _connection.DataProvider.CreateConnection(_connection.ConnectionString ?? sourceConnection?.ConnectionString!);
            var options = _connection.Options
                .UseConnection(_connection.DataProvider, clonedConnection, disposeConnection: true)
                .UseConnectionFactory(null!)
                .UseDataProviderFactory(null!)
                .UseMappingSchema(_connection.MappingSchema)
                .UseCommandTimeout(_connection.CommandTimeout < 0 ? null : _connection.CommandTimeout)
                .UseFactory(null)
                .UseRetryPolicy(_connection.RetryPolicy);

            var clone = new DataConnection(options)
            {
                InlineParameters = _connection.InlineParameters,
                ThrowOnDisposed = _connection.ThrowOnDisposed,
                OnTraceConnection = _connection.OnTraceConnection,
            };
            if (_connection.QueryHints.Count > 0)
                clone.QueryHints.AddRange(_connection.QueryHints);

            return new AkkaDataConnection(_providerName, clone);
        }

        private static DbConnection? TryCloneConnection(DbConnection? connection)
        {
            if (connection is not ICloneable cloneable)
                return null;

            try
            {
                return (DbConnection?)cloneable.Clone();
            }
            catch (Exception)
            {
                // LinqToDB 5 fell back to the connection factory/string when a driver could not clone.
                return null;
            }
        }

        /// <summary>
        ///     Called for every command attempt that failed, also when the retry policy repeats it successfully.
        ///     Needs <see cref="ObserveFailedAttempts" />.
        /// </summary>
        internal Action? AttemptFailed { get; set; }

        /// <summary>
        ///     Has to be called before the connection is opened, because LinqToDB reads the retry policy then.
        /// </summary>
        internal void ObserveFailedAttempts()
        {
            if (_connection.RetryPolicy is { } policy)
                _connection.RetryPolicy = new ObservedRetryPolicy(policy, () => AttemptFailed?.Invoke());
        }

        internal IRetryPolicy? DetachRetryPolicy()
        {
            var retryPolicy = _connection.RetryPolicy;
            _connection.RetryPolicy = null;
            return retryPolicy;
        }

        public DatabaseSchema GetSchema()
            => _connection.DataProvider.GetSchemaProvider().GetSchema(_connection);

        public ITable<T> CreateTable<T>() where T : notnull
            => _connection.CreateTable<T>();

        public async Task CreateTableAsync<T>(
            TableOptions tableOptions,
            string? statementFooter = default,
            CancellationToken cancellationToken = default) where T : notnull
            => await _connection.CreateTableAsync<T>(
                tableOptions: tableOptions,
                statementFooter: statementFooter,
                token: cancellationToken);

        public ITable<T> GetTable<T>() where T : class
            => _connection.GetTable<T>();

        public IQueryable<T> AsQueryable<T>(IEnumerable<T> set) where T : class
            => set.AsQueryable(_connection);

        public IQueryable<T> AsQueryable<T>(
            IEnumerable<T> set,
            Expression<Func<IAsQueryableBuilder<T>, IAsQueryableExceptBuilder<T>>> inlineOpts)
            where T : class
            => set.AsQueryable(_connection, inlineOpts);

        public IQueryable<T> SelectQuery<T>(Expression<Func<T>> expr) where T : class
            => _connection.SelectQuery(expr);

        public async Task<DataConnectionTransaction> BeginTransactionAsync(
            IsolationLevel isolationLevel,
            CancellationToken cancellationToken = default)
            => await _connection.BeginTransactionAsync(isolationLevel, cancellationToken);

        public async Task<int> InsertAsync(
            JournalRow journalRow,
            CancellationToken cancellationToken = default)
            => journalRow.PooledMessage is null
                ? await _connection.InsertAsync(journalRow, token: cancellationToken)
                : await _connection.InsertAsync(new PooledJournalRow(journalRow), token: cancellationToken);

        public async Task<long> InsertWithInt64IdentityAsync(
            JournalRow journalRow,
            CancellationToken cancellationToken = default)
            => journalRow.PooledMessage is null
                ? await _connection.InsertWithInt64IdentityAsync(journalRow, token: cancellationToken)
                : await _connection.InsertWithInt64IdentityAsync(new PooledJournalRow(journalRow), token: cancellationToken);

        public async Task<int> InsertOrReplaceAsync(
            DateTimeSnapshotRow dateTimeSnapshotRow,
            CancellationToken cancellationToken = default)
            => await _connection.InsertOrReplaceAsync(dateTimeSnapshotRow, token: cancellationToken);

        public async Task<int> InsertOrReplaceAsync(
            LongSnapshotRow longSnapshotRow,
            CancellationToken cancellationToken = default)
            => await _connection.InsertOrReplaceAsync(longSnapshotRow, token: cancellationToken);

        public async Task CommitTransactionAsync(
            CancellationToken cancellationToken = default)
            => await _connection.CommitTransactionAsync(cancellationToken);

        public async Task RollbackTransactionAsync(
            CancellationToken cancellationToken = default)
            => await _connection.RollbackTransactionAsync(cancellationToken);
    }
}
