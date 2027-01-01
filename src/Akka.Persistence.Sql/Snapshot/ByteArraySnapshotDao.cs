// -----------------------------------------------------------------------
//  <copyright file="ByteArraySnapshotDao.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Data;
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
        private readonly AkkaPersistenceDataConnectionFactory _connectionFactory;
        private readonly ByteArrayDateTimeSnapshotSerializer _dateTimeSerializer;
        private readonly BatchedReadQueue<string, Func<SelectedSnapshot>>? _latestSnapshotQueue;
        private readonly ILoggingAdapter _logger;
        private readonly ByteArrayLongSnapshotSerializer _longSerializer;
        private readonly IsolationLevel _readIsolationLevel;
        private readonly CancellationTokenSource _shutdownCts;
        private readonly SnapshotConfig _snapshotConfig;
        private readonly IsolationLevel _writeIsolationLevel;
        private volatile KeyTableKind _keyTableKind = KeyTableKind.Unknown;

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
                var parallelism = batching.ParallelismFor(connectionFactory.IsSqlite);
                _latestSnapshotQueue = new BatchedReadQueue<string, Func<SelectedSnapshot>>(
                    parallelism: parallelism,
                    maxBatchSize: batching.BatchSize,
                    read: ReadLatestSnapshotsAndLogFailureAsync,
                    // Drivers can do a lot of work before their first await. SqlClient, for example, waits for the
                    // server when it begins a transaction. The SQLite drivers never run asynchronously, but that
                    // does not matter for one read at a time.
                    offloadReads: !connectionFactory.IsSqlite || parallelism > 1,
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

            if (deserialize is null)
                return Option<SelectedSnapshot>.None;

            // Deserialized here and not in the queue: it does not hold up other reads, a snapshot that can not be
            // deserialized only fails its own caller, and callers do not share the deserialized instance.
            var snapshot = deserialize();

            // Akka's serializer for byte arrays returns the payload itself, which callers with the same id do share.
            return _latestSnapshotQueue is not null && snapshot.Snapshot is byte[] bytes
                ? new SelectedSnapshot(snapshot.Metadata, bytes.ToArray())
                : snapshot;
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

        private async Task<IReadOnlyDictionary<string, Func<SelectedSnapshot>>> ReadLatestSnapshotsAndLogFailureAsync(
            IReadOnlyList<string> persistenceIds,
            CancellationToken cancellationToken)
        {
            try
            {
                return await ReadLatestSnapshotsAsync(persistenceIds, cancellationToken);
            }
            catch (Exception e) when (persistenceIds.Count > 1 && !cancellationToken.IsCancellationRequested)
            {
                // The ids are then read separately. If that works, nobody else sees this error.
                _logger.Warning(e, "Failed to read the latest snapshots of {0} persistence ids in one batch.", persistenceIds.Count);
                throw;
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

                    if (_keyTableKind == KeyTableKind.Unknown)
                        _keyTableKind = await KeyTable.DetectAsync(connection, token);

                    if (KeyTable.CanContain(_keyTableKind, persistenceIds))
                    {
                        await AddLatestRowsByPosition(connection, persistenceIds, snapshots, token);
                        return snapshots;
                    }

                    if (connection.UseDateTime)
                    {
                        await AddLatestDateTimeRows(connection, persistenceIds, snapshots, token);
                        return snapshots;
                    }

                    // The database may treat ids as equal that are different strings in .NET, for example with the
                    // case insensitive default collation of MySQL. It then returns one row for several ids, so ids
                    // without a row have to be read again, until the database confirms that they have none.
                    var missing = persistenceIds;
                    while (missing.Count > 0 && await AddLatestLongRows(connection, missing, snapshots, token))
                    {
                        var stillMissing = missing.Where(id => !snapshots.ContainsKey(id)).ToList();
                        if (stillMissing.Count == missing.Count)
                        {
                            foreach (var persistenceId in stillMissing)
                                await AddLatestSnapshot(persistenceId);
                            break;
                        }

                        missing = stillMissing;
                    }

                    return snapshots;

                    async Task AddLatestSnapshot(string persistenceId)
                    {
                        var snapshot = await ReadLatestSnapshotAsync(connection, persistenceId, token);
                        if (snapshot is not null)
                            snapshots[persistenceId] = snapshot;
                    }
                });

        /// <summary>
        ///     Databases that can read all ids from one parameter. The statement is the same for any number of ids.
        /// </summary>
        private async Task AddLatestRowsByPosition(
            AkkaDataConnection connection,
            IReadOnlyList<string> persistenceIds,
            Dictionary<string, Func<SelectedSnapshot>> snapshots,
            CancellationToken token)
        {
            var ids = KeyTable.Create(connection, _keyTableKind, persistenceIds);

            if (connection.UseDateTime)
            {
                var table = connection.GetTable<DateTimeSnapshotRow>();
                var query =
                    from id in ids
                    from row in table
                        .Where(r => r.PersistenceId == id.Value)
                        .OrderByDescending(r => r.SequenceNumber)
                        .Take(1)
                    select new { id.Position, Row = row };

                foreach (var found in await query.ToListAsync(token))
                    snapshots[persistenceIds[(int)found.Position]] = () => _dateTimeSerializer.Deserialize(found.Row).Get();
            }
            else
            {
                var table = connection.GetTable<LongSnapshotRow>();
                var query = _keyTableKind == KeyTableKind.SqliteJson
                    // SQLite has no LATERAL, which the other query needs.
                    ? from id in ids
                      from row in table.Where(
                          r => r.PersistenceId == id.Value &&
                               r.SequenceNumber == table.Where(l => l.PersistenceId == id.Value).Max(l => l.SequenceNumber))
                      select new { id.Position, Row = row }
                    : from id in ids
                      from row in table
                          .Where(r => r.PersistenceId == id.Value)
                          .OrderByDescending(r => r.SequenceNumber)
                          .Take(1)
                      select new { id.Position, Row = row };

                foreach (var found in await query.ToListAsync(token))
                    snapshots[persistenceIds[(int)found.Position]] = () => _longSerializer.Deserialize(found.Row).Get();
            }
        }

        /// <summary>
        ///     SQL Server only, if it can not read all ids from one parameter. Every id has its own indexed top 1 query, so the cost does not depend on the number of
        ///     older snapshots. Separately looking up the latest sequence numbers could also miss a snapshot that is
        ///     replaced in between, because the default isolation level does not read from a consistent view.
        /// </summary>
        private async Task AddLatestDateTimeRows(
            AkkaDataConnection connection,
            IReadOnlyList<string> persistenceIds,
            Dictionary<string, Func<SelectedSnapshot>> snapshots,
            CancellationToken token)
        {
            var table = connection.GetTable<DateTimeSnapshotRow>();
            var rows = await KeyFilter.PadToFixedSize(persistenceIds, _snapshotConfig.LatestSnapshotBatching.BatchSize)
                .Select(
                    (persistenceId, index) => table
                        .Where(r => r.PersistenceId == persistenceId)
                        .OrderByDescending(r => r.SequenceNumber)
                        .Take(1)
                        .Select(r => new { Index = index, Row = r }))
                .Aggregate((queries, query) => queries.Concat(query))
                .ToListAsync(token);

            // The id of the row can be a different string than the requested id, depending on the collation.
            // An id that was only added to get a fixed number of ids could still have a snapshot.
            foreach (var row in rows.Where(row => row.Index < persistenceIds.Count))
                snapshots[persistenceIds[row.Index]] = () => _dateTimeSerializer.Deserialize(row.Row).Get();
        }

        /// <summary>
        ///     All other databases that can not read all ids from one parameter. Only reads the payload of the latest snapshots. Preferred over one top 1 query per
        ///     id, which was slower on MySQL and had far less predictable run times on PostgreSQL, and over window
        ///     functions, which MySQL 5.7 does not have.
        /// </summary>
        /// <returns>
        ///     False if none of the ids has a snapshot. Otherwise, <paramref name="snapshots"/> can also contain ids
        ///     that were not requested, or not contain a requested id that has a snapshot.
        /// </returns>
        private async Task<bool> AddLatestLongRows(
            AkkaDataConnection connection,
            IReadOnlyList<string> persistenceIds,
            Dictionary<string, Func<SelectedSnapshot>> snapshots,
            CancellationToken token)
        {
            var table = connection.GetTable<LongSnapshotRow>();
            var ids = KeyFilter.PadToFixedSize(persistenceIds, _snapshotConfig.LatestSnapshotBatching.BatchSize);
            var rows = await table
                .Where(KeyFilter.AnyOf((LongSnapshotRow r) => r.PersistenceId, ids))
                .GroupBy(r => r.PersistenceId)
                .Select(g => new { PersistenceId = g.Key, SequenceNumber = g.Max(r => r.SequenceNumber) })
                .Join(
                    table,
                    latest => new { latest.PersistenceId, latest.SequenceNumber },
                    row => new { row.PersistenceId, row.SequenceNumber },
                    (_, row) => row)
                .ToListAsync(token);

            foreach (var row in rows)
                snapshots[row.PersistenceId] = () => _longSerializer.Deserialize(row).Get();
            return rows.Count > 0;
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
