// -----------------------------------------------------------------------
//  <copyright file="ByteArraySnapshotDao.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Akka.Event;
using Akka.Persistence.Sql.Config;
using Akka.Persistence.Sql.Db;
using Akka.Persistence.Sql.Extensions;
using Akka.Persistence.Sql.Utility;
using Akka.Streams;
using Akka.Util;
using LinqToDB;
using LinqToDB.Async;

namespace Akka.Persistence.Sql.Snapshot
{
    public class ByteArraySnapshotDao : ISnapshotDao, IDisposable
    {
        // At least as loose as the default collations of the supported databases, which can ignore case and accents.
        private static readonly StringComparer LooseComparer = StringComparer.Create(
            CultureInfo.InvariantCulture,
            CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace | CompareOptions.IgnoreKanaType | CompareOptions.IgnoreWidth);

        private readonly AkkaPersistenceDataConnectionFactory _connectionFactory;
        private readonly ByteArrayDateTimeSnapshotSerializer _dateTimeSerializer;
        private readonly BatchedReadQueue<string, Func<SelectedSnapshot>>? _latestSnapshotQueue;
        private readonly ILoggingAdapter _logger;
        private readonly ByteArrayLongSnapshotSerializer _longSerializer;
        private readonly IsolationLevel _readIsolationLevel;
        private readonly CancellationTokenSource _shutdownCts;
        private readonly SnapshotConfig _snapshotConfig;
        private readonly IsolationLevel _writeIsolationLevel;

        public ByteArraySnapshotDao(
            AkkaPersistenceDataConnectionFactory connectionFactory,
            SnapshotConfig snapshotConfig,
            Akka.Serialization.Serialization serialization,
            IMaterializer materializer,
            ILoggingAdapter logger)
        {
            _logger = logger;
            _snapshotConfig = snapshotConfig;
            _connectionFactory = connectionFactory;

            _dateTimeSerializer = new ByteArrayDateTimeSnapshotSerializer(serialization, _snapshotConfig);
            _longSerializer = new ByteArrayLongSnapshotSerializer(serialization, _snapshotConfig);

            _writeIsolationLevel = snapshotConfig.WriteIsolationLevel;
            _readIsolationLevel = snapshotConfig.ReadIsolationLevel;

            _shutdownCts = new CancellationTokenSource();

            var batching = snapshotConfig.LatestSnapshotBatching;
            if (batching.Enabled)
            {
                _latestSnapshotQueue = new BatchedReadQueue<string, Func<SelectedSnapshot>>(
                    // The SQLite drivers take the write lock for every transaction and sleep when it is taken,
                    // so parallel reads are far slower than reads one after another.
                    parallelism: connectionFactory.IsSqlite ? 1 : batching.Parallelism,
                    maxBatchSize: batching.BatchSize,
                    read: ReadLatestSnapshotsAsync,
                    materializer: materializer,
                    shutdownToken: _shutdownCts.Token);
            }
        }

        public async Task DeleteAllSnapshotsAsync(
            string persistenceId,
            CancellationToken cancellationToken)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownCts.Token);
            await _connectionFactory.ExecuteWithTransactionAsync(
                _writeIsolationLevel,
                cts.Token,
                async (connection, token) =>
                {
                    if (connection.UseDateTime)
                    {
                        await connection
                            .GetTable<DateTimeSnapshotRow>()
                            .Where(r => r.PersistenceId == persistenceId)
                            .DeleteAsync(token);
                    }
                    else
                    {
                        await connection
                            .GetTable<LongSnapshotRow>()
                            .Where(r => r.PersistenceId == persistenceId)
                            .DeleteAsync(token);
                    }
                });
        }

        public async Task DeleteUpToMaxSequenceNrAsync(
            string persistenceId,
            long maxSequenceNr,
            CancellationToken cancellationToken)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownCts.Token);
            await _connectionFactory.ExecuteWithTransactionAsync(
                _writeIsolationLevel,
                cts.Token,
                async (connection, token) =>
                {
                    if (connection.UseDateTime)
                    {
                        await connection
                            .GetTable<DateTimeSnapshotRow>()
                            .Where(
                                r =>
                                    r.PersistenceId == persistenceId &&
                                    r.SequenceNumber <= maxSequenceNr)
                            .DeleteAsync(token);
                    }
                    else
                    {
                        await connection
                            .GetTable<LongSnapshotRow>()
                            .Where(
                                r =>
                                    r.PersistenceId == persistenceId &&
                                    r.SequenceNumber <= maxSequenceNr)
                            .DeleteAsync(token);
                    }
                });
        }

        public async Task DeleteUpToMaxTimestampAsync(
            string persistenceId,
            DateTime maxTimestamp,
            CancellationToken cancellationToken)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownCts.Token);
            await _connectionFactory.ExecuteWithTransactionAsync(
                _writeIsolationLevel,
                cts.Token,
                async (connection, token) =>
                {
                    if (connection.UseDateTime)
                    {
                        await connection
                            .GetTable<DateTimeSnapshotRow>()
                            .Where(
                                r =>
                                    r.PersistenceId == persistenceId &&
                                    r.Created <= maxTimestamp)
                            .DeleteAsync(token);
                    }
                    else
                    {
                        await connection
                            .GetTable<LongSnapshotRow>()
                            .Where(
                                r =>
                                    r.PersistenceId == persistenceId &&
                                    r.Created <= maxTimestamp.Ticks)
                            .DeleteAsync(token);
                    }
                });
        }

        public async Task DeleteUpToMaxSequenceNrAndMaxTimestampAsync(
            string persistenceId,
            long maxSequenceNr,
            DateTime maxTimestamp,
            CancellationToken cancellationToken)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownCts.Token);
            await _connectionFactory.ExecuteWithTransactionAsync(
                _writeIsolationLevel,
                cts.Token,
                async (connection, token) =>
                {
                    if (connection.UseDateTime)
                    {
                        await connection
                            .GetTable<DateTimeSnapshotRow>()
                            .Where(
                                r =>
                                    r.PersistenceId == persistenceId &&
                                    r.SequenceNumber <= maxSequenceNr &&
                                    r.Created <= maxTimestamp)
                            .DeleteAsync(token);
                    }
                    else
                    {
                        await connection
                            .GetTable<LongSnapshotRow>()
                            .Where(
                                r =>
                                    r.PersistenceId == persistenceId &&
                                    r.SequenceNumber <= maxSequenceNr &&
                                    r.Created <= maxTimestamp.Ticks)
                            .DeleteAsync(token);
                    }
                });
        }

        public async Task<Option<SelectedSnapshot>> LatestSnapshotAsync(
            string persistenceId,
            CancellationToken cancellationToken)
        {
            Func<SelectedSnapshot>? deserialize;
            if (_latestSnapshotQueue is not null)
            {
                deserialize = await _latestSnapshotQueue.ReadAsync(persistenceId, cancellationToken);
            }
            else
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownCts.Token);
                deserialize = await _connectionFactory.ExecuteWithTransactionAsync(
                    _readIsolationLevel,
                    cts.Token,
                    (connection, token) => ReadLatestSnapshotAsync(connection, persistenceId, token));
            }

            // Deserialized here and not in the queue: it does not hold up other reads, a snapshot that can not be
            // deserialized only fails its own caller, and callers never share a (possibly mutable) snapshot instance.
            return deserialize is not null
                ? deserialize()
                : Option<SelectedSnapshot>.None;
        }

        private async Task<Func<SelectedSnapshot>?> ReadLatestSnapshotAsync(
            AkkaDataConnection connection,
            string persistenceId,
            CancellationToken token)
        {
            if (connection.UseDateTime)
            {
                var row = await connection
                    .GetTable<DateTimeSnapshotRow>()
                    .Where(r => r.PersistenceId == persistenceId)
                    .OrderByDescending(t => t.SequenceNumber)
                    .FirstOrDefaultAsync(token);

                return row != null
                    ? () => _dateTimeSerializer.Deserialize(row).Get()
                    : null;
            }
            else
            {
                var row = await connection
                    .GetTable<LongSnapshotRow>()
                    .Where(r => r.PersistenceId == persistenceId)
                    .OrderByDescending(t => t.SequenceNumber)
                    .FirstOrDefaultAsync(token);

                return row != null
                    ? () => _longSerializer.Deserialize(row).Get()
                    : null;
            }
        }

        private Task<IReadOnlyDictionary<string, Func<SelectedSnapshot>>> ReadLatestSnapshotsAsync(
            IReadOnlyList<string> persistenceIds,
            CancellationToken cancellationToken)
            => _connectionFactory.ExecuteWithTransactionAsync<IReadOnlyDictionary<string, Func<SelectedSnapshot>>>(
                _readIsolationLevel,
                cancellationToken,
                async (connection, token) =>
                {
                    var snapshots = new Dictionary<string, Func<SelectedSnapshot>>(persistenceIds.Count);

                    // A lone reader runs the same query as without batching.
                    if (persistenceIds.Count == 1)
                    {
                        await AddLatestSnapshot(persistenceIds[0]);
                        return snapshots;
                    }

                    if (connection.UseDateTime)
                    {
                        foreach (var row in await LatestDateTimeRows(connection, persistenceIds).ToListAsync(token))
                            snapshots[row.PersistenceId] = () => _dateTimeSerializer.Deserialize(row).Get();
                    }
                    else
                    {
                        foreach (var row in await LatestLongRows(connection, persistenceIds).ToListAsync(token))
                            snapshots[row.PersistenceId] = () => _longSerializer.Deserialize(row).Get();
                    }

                    foreach (var persistenceId in MatchedByCollationOnly(persistenceIds, snapshots.Keys))
                        await AddLatestSnapshot(persistenceId);

                    return snapshots;

                    async Task AddLatestSnapshot(string persistenceId)
                    {
                        var snapshot = await ReadLatestSnapshotAsync(connection, persistenceId, token);
                        if (snapshot is not null)
                            snapshots[persistenceId] = snapshot;
                    }
                });

        /// <summary>
        ///     SQL Server only. Every id has its own indexed top 1 query, so the cost does not depend on the number of
        ///     older snapshots. Separately looking up the latest sequence numbers could also miss a snapshot that is
        ///     replaced in between, because the default isolation level does not read from a consistent view.
        /// </summary>
        private static IQueryable<DateTimeSnapshotRow> LatestDateTimeRows(
            AkkaDataConnection connection,
            IReadOnlyList<string> persistenceIds)
        {
            var table = connection.GetTable<DateTimeSnapshotRow>();
            return persistenceIds
                .Select(
                    persistenceId => table
                        .Where(r => r.PersistenceId == persistenceId)
                        .OrderByDescending(r => r.SequenceNumber)
                        .Take(1))
                .Aggregate((queries, query) => queries.Concat(query));
        }

        /// <summary>
        ///     All other databases. Only reads the payload of the latest snapshots. Preferred over one top 1 query per
        ///     id, which had far less predictable run times on PostgreSQL, and over window functions, which MySQL 5.7
        ///     does not have.
        /// </summary>
        private static IQueryable<LongSnapshotRow> LatestLongRows(
            AkkaDataConnection connection,
            IReadOnlyList<string> persistenceIds)
        {
            var table = connection.GetTable<LongSnapshotRow>();
            return table
                .Where(KeyFilter.AnyOf((LongSnapshotRow r) => r.PersistenceId, persistenceIds))
                .GroupBy(r => r.PersistenceId)
                .Select(g => new { PersistenceId = g.Key, SequenceNumber = g.Max(r => r.SequenceNumber) })
                .Join(
                    table,
                    latest => new { latest.PersistenceId, latest.SequenceNumber },
                    row => new { row.PersistenceId, row.SequenceNumber },
                    (_, row) => row);
        }

        /// <summary>
        ///     The database may treat ids as equal that are different strings in .NET, for example with the case
        ///     insensitive default collations of SQL Server and MySQL. The rows of such ids can not be assigned to
        ///     their readers, who have to run their own query to get the same answer as without batching.
        /// </summary>
        private static List<string> MatchedByCollationOnly(
            IReadOnlyList<string> requestedIds,
            ICollection<string> returnedIds)
        {
            var missing = requestedIds.Where(id => !returnedIds.Contains(id)).ToList();
            if (missing.Count == 0 || returnedIds.Count == 0)
                return [];

            if (returnedIds.Except(requestedIds).Any())
                return missing;

            var similarIds = returnedIds.Select(id => id.TrimEnd()).ToHashSet(LooseComparer);
            return missing.Where(id => similarIds.Contains(id.TrimEnd())).ToList();
        }

        public async Task<Option<SelectedSnapshot>> SnapshotForMaxTimestampAsync(
            string persistenceId,
            DateTime timestamp,
            CancellationToken cancellationToken)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownCts.Token);
            return await _connectionFactory.ExecuteWithTransactionAsync(
                _readIsolationLevel,
                cts.Token,
                async (connection, token) =>
                {
                    if (connection.UseDateTime)
                    {
                        var row = await connection
                            .GetTable<DateTimeSnapshotRow>()
                            .Where(
                                r =>
                                    r.PersistenceId == persistenceId &&
                                    r.Created <= timestamp)
                            .OrderByDescending(t => t.SequenceNumber)
                            .FirstOrDefaultAsync(token);

                        return row != null
                            ? _dateTimeSerializer.Deserialize(row).Get()
                            : Option<SelectedSnapshot>.None;
                    }
                    else
                    {
                        var row = await connection
                            .GetTable<LongSnapshotRow>()
                            .Where(
                                r =>
                                    r.PersistenceId == persistenceId &&
                                    r.Created <= timestamp.Ticks)
                            .OrderByDescending(t => t.SequenceNumber)
                            .FirstOrDefaultAsync(token);

                        return row != null
                            ? _longSerializer.Deserialize(row).Get()
                            : Option<SelectedSnapshot>.None;
                    }
                });
        }

        public async Task<Option<SelectedSnapshot>> SnapshotForMaxSequenceNrAsync(
            string persistenceId,
            long sequenceNr,
            CancellationToken cancellationToken)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownCts.Token);
            return await _connectionFactory.ExecuteWithTransactionAsync(
                _readIsolationLevel,
                cts.Token,
                async (connection, token) =>
                {
                    if (connection.UseDateTime)
                    {
                        var row = await connection
                            .GetTable<DateTimeSnapshotRow>()
                            .Where(
                                r =>
                                    r.PersistenceId == persistenceId &&
                                    r.SequenceNumber <= sequenceNr)
                            .OrderByDescending(t => t.SequenceNumber)
                            .FirstOrDefaultAsync(token);

                        return row != null
                            ? _dateTimeSerializer.Deserialize(row).Get()
                            : Option<SelectedSnapshot>.None;
                    }
                    else
                    {
                        var row = await connection
                            .GetTable<LongSnapshotRow>()
                            .Where(
                                r =>
                                    r.PersistenceId == persistenceId &&
                                    r.SequenceNumber <= sequenceNr)
                            .OrderByDescending(t => t.SequenceNumber)
                            .FirstOrDefaultAsync(token);

                        return row != null
                            ? _longSerializer.Deserialize(row).Get()
                            : Option<SelectedSnapshot>.None;
                    }
                });
        }

        public async Task<Option<SelectedSnapshot>> SnapshotForMaxSequenceNrAndMaxTimestampAsync(
            string persistenceId,
            long sequenceNr,
            DateTime timestamp,
            CancellationToken cancellationToken)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownCts.Token);
            return await _connectionFactory.ExecuteWithTransactionAsync(
                _readIsolationLevel,
                cts.Token,
                async (connection, token) =>
                {
                    if (connection.UseDateTime)
                    {
                        var row = await connection
                            .GetTable<DateTimeSnapshotRow>()
                            .Where(
                                r =>
                                    r.PersistenceId == persistenceId &&
                                    r.SequenceNumber <= sequenceNr &&
                                    r.Created <= timestamp)
                            .OrderByDescending(t => t.SequenceNumber)
                            .FirstOrDefaultAsync(token);

                        return row != null
                            ? _dateTimeSerializer.Deserialize(row).Get()
                            : Option<SelectedSnapshot>.None;
                    }
                    else
                    {
                        var row = await connection
                            .GetTable<LongSnapshotRow>()
                            .Where(
                                r =>
                                    r.PersistenceId == persistenceId &&
                                    r.SequenceNumber <= sequenceNr &&
                                    r.Created <= timestamp.Ticks)
                            .OrderByDescending(t => t.SequenceNumber)
                            .FirstOrDefaultAsync(token);

                        return row != null
                            ? _longSerializer.Deserialize(row).Get()
                            : Option<SelectedSnapshot>.None;
                    }
                });
        }

        public async Task DeleteAsync(
            string persistenceId,
            long sequenceNr,
            DateTime timestamp,
            CancellationToken cancellationToken)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownCts.Token);
            await _connectionFactory.ExecuteWithTransactionAsync(
                _writeIsolationLevel,
                cts.Token,
                async (connection, token) =>
                {
                    if (connection.UseDateTime)
                    {
                        var query = connection.GetTable<DateTimeSnapshotRow>()
                                .Where(
                                    r =>
                                        r.PersistenceId == persistenceId &&
                                        r.SequenceNumber == sequenceNr);
                        
                        if (timestamp > DateTime.MinValue)
                            query = query.Where(r => r.Created <= timestamp);
                        
                        await query
                            .DeleteAsync(token);
                    }
                    else
                    {
                        var query = connection
                            .GetTable<LongSnapshotRow>()
                            .Where(
                                r =>
                                    r.PersistenceId == persistenceId &&
                                    r.SequenceNumber == sequenceNr);
                        
                        if (timestamp > DateTime.MinValue)
                            query = query.Where(r => r.Created <= timestamp.Ticks);
                        
                        await query
                            .DeleteAsync(token);
                    }
                });
        }

        public async Task SaveAsync(
            SnapshotMetadata snapshotMetadata,
            object snapshot,
            CancellationToken cancellationToken)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownCts.Token);
            await _connectionFactory.ExecuteWithTransactionAsync(
                _writeIsolationLevel,
                cts.Token,
                async (connection, token) =>
                {
                    if (connection.UseDateTime)
                    {
                        await connection
                            .InsertOrReplaceAsync(
                                _dateTimeSerializer
                                    .Serialize(snapshotMetadata, snapshot)
                                    .Get(),
                                token);
                    }
                    else
                    {
                        await connection
                            .InsertOrReplaceAsync(
                                _longSerializer
                                    .Serialize(snapshotMetadata, snapshot)
                                    .Get(),
                                token);
                    }
                });
        }

        public async Task InitializeTables()
        {
            await using var connection = _connectionFactory.GetConnection();
            var footer = _snapshotConfig.GenerateSnapshotFooter();
            if (connection.UseDateTime)
            {
                await connection.CreateTableAsync<DateTimeSnapshotRow>(TableOptions.CreateIfNotExists, footer);
            }
            else
            {
                await connection.CreateTableAsync<LongSnapshotRow>(TableOptions.CreateIfNotExists, footer);
            }
        }

        public void Dispose()
        {
            try
            {
                _shutdownCts.Cancel();
            }
            finally
            {
                _latestSnapshotQueue?.Dispose();
                _shutdownCts.Dispose();
            }
        }
    }
}
