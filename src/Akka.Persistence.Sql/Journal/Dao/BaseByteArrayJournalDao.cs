// -----------------------------------------------------------------------
//  <copyright file="BaseByteArrayJournalDao.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Event;
using Akka.Persistence.Sql.Config;
using Akka.Persistence.Sql.Db;
using Akka.Persistence.Sql.Extensions;
using Akka.Persistence.Sql.Journal.Types;
using Akka.Persistence.Sql.Serialization;
using Akka.Persistence.Sql.Utility;
using Akka.Streams;
using Akka.Streams.Dsl;
using Akka.Streams.Supervision;
using LanguageExt;
using LinqToDB;
using LinqToDB.Async;
using LinqToDB.Data;
using LinqToDB.DataProvider;
using LinqToDB.DataProvider.SqlServer;
using LinqToDB.Internal.DataProvider.PostgreSQL;
using LinqToDB.Internal.DataProvider.SqlServer;
using static LanguageExt.Prelude;

namespace Akka.Persistence.Sql.Journal.Dao
{
    public abstract class BaseByteArrayJournalDao : BaseJournalDaoWithReadMessages, IJournalDaoWithUpdates
    {
        private readonly Flow<JournalRow, Util.Try<ReplayCompletion>, NotUsed> _deserializeFlowMapped;
        private readonly TagMode _tagWriteMode;
        private readonly TagTableQueryableInsertMode _tagTableQueryableInsertMode;
        private static readonly ArrayPool<JournalRow> JournalRowPool = ArrayPool<JournalRow>.Shared;
        private readonly int _journalInsertParametersPerRow;
        // The experimental tag-insert settings as configured; whether the provider supports them is only known
        // once a connection exists (see GetProviderTagInsertFeatures).
        private readonly bool _singleStatementTagInsertRequested;
        private readonly bool _unnestTagsRequested;
        private readonly bool _tagsAsJsonRequested;
        private ProviderTagInsertFeatures? _providerTagInsertFeatures;
        private int _asQueryableInsertMaxParameters;
        protected readonly JournalConfig JournalConfig;

        protected readonly ILoggingAdapter Logger;
        protected readonly FlowPersistentRepresentationSerializer<JournalRow> Serializer;

        protected readonly ISourceQueueWithComplete<WriteQueueEntry> WriteQueue;

        protected BaseByteArrayJournalDao(
            IAdvancedScheduler scheduler,
            IMaterializer materializer,
            AkkaPersistenceDataConnectionFactory connectionFactory,
            JournalConfig config,
            Akka.Serialization.Serialization serializer,
            ILoggingAdapter logger,
            string? selfUuid,
            CancellationToken shutdownToken)
            : base(scheduler, materializer, connectionFactory, config, shutdownToken)
        {
            Logger = logger;
            JournalConfig = config;
            Serializer = new ByteArrayJournalSerializer(config, serializer, config.PluginConfig.TagSeparator, selfUuid);
            _deserializeFlowMapped = Serializer.DeserializeFlow().Select(MessageWithBatchMapper());
            _tagWriteMode = JournalConfig.PluginConfig.TagMode;
            // Resolve provider support from the actual connection: DataOptions can override the HOCON name.
            _tagTableQueryableInsertMode =
                _tagWriteMode == TagMode.TagTable
                    ? JournalConfig.DaoConfig.TagTableQueryableInsertMode
                    : TagTableQueryableInsertMode.Off;
            _journalInsertParametersPerRow = JournalInsertParametersPerRow(
                _tagTableQueryableInsertMode,
                JournalConfig.TableConfig.EventJournalTable.UseWriterUuidColumn);
            _singleStatementTagInsertRequested =
                _tagTableQueryableInsertMode != TagTableQueryableInsertMode.Off &&
                JournalConfig.DaoConfig.TagTableQueryableSingleStatement;
            _unnestTagsRequested =
                _singleStatementTagInsertRequested && JournalConfig.DaoConfig.TagTableQueryableSingleStatementUnnest;
            _tagsAsJsonRequested =
                _tagTableQueryableInsertMode != TagTableQueryableInsertMode.Off &&
                JournalConfig.DaoConfig.TagTableQueryableTagsAsJson;

            // Due to C# rules we have to initialize WriteQueue here
            // Keeping it here vs init function prevents accidental moving of init
            // to where variables aren't set yet.
            WriteQueue = Source
                .Queue<WriteQueueEntry>(JournalConfig.DaoConfig.BufferSize, OverflowStrategy.DropNew)
                .BatchWeighted(
                    JournalConfig.DaoConfig.BatchSize,
                    cf => cf.Rows.Count,
                    r => new WriteQueueSet(ImmutableList.Create([r.Tcs]), r.Rows, ImmutableList.Create([r.CancellationToken])),
                    (oldRows, newRows) =>
                        new WriteQueueSet(
                            oldRows.Tcs.Add(newRows.Tcs),
                            oldRows.Rows.Concat(newRows.Rows),
                            oldRows.CancellationTokens.Add(newRows.CancellationToken)))
                .SelectAsync(
                    JournalConfig.DaoConfig.Parallelism,
                    async promisesAndRows =>
                    {
                        try
                        {
                            await WriteJournalRows(promisesAndRows.Rows, promisesAndRows.CancellationTokens);
                            foreach (var taskCompletionSource in promisesAndRows.Tcs)
                                taskCompletionSource.TrySetResult(NotUsed.Instance);
                        }
                        catch (Exception e)
                        {
                            foreach (var taskCompletionSource in promisesAndRows.Tcs)
                                taskCompletionSource.TrySetException(e);
                        }

                        return NotUsed.Instance;
                    })
                .AddAttributes(ActorAttributes.CreateSupervisionStrategy(Deciders.RestartingDecider))
                .ToMaterialized(
                    Sink.Ignore<NotUsed>(),
                    Keep.Left).Run(Materializer);
        }

        internal void CompleteWriteQueue() => WriteQueue.Complete();

        public async Task<IImmutableList<Exception>> AsyncWriteMessages(
            IEnumerable<AtomicWrite> messages,
            CancellationToken cancellationToken,
            long timeStamp = 0)
        {
            var serializedTries = Serializer.Serialize(messages, timeStamp);

            // Fold our List of Lists into a single sequence
            var rows = Seq(FlattenListOfListsToList(serializedTries));

            // Wait for the write to go through. If Task fails, write will be captured as WriteMessagesFailure.
            await QueueWriteJournalRows(rows, cancellationToken);

            // If we get here, we build an ImmutableList containing our rejections.
            // These will be captured as WriteMessagesRejected
            return BuildWriteRejections(serializedTries);
        }

        public async Task Delete(string persistenceId, long maxSequenceNr, CancellationToken cancellationToken)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, ShutdownToken);
            long maxMarkedDeletion;

            // no need to use transaction
            await using (var connection = ConnectionFactory.GetConnection())
            {
                maxMarkedDeletion = await MaxMarkedForDeletionMaxPersistenceIdQuery(connection, persistenceId, maxSequenceNr).FirstOrDefaultAsync(cts.Token);
            }

            if (maxMarkedDeletion is 0)
                return;
            
            await ConnectionFactory.ExecuteReplaySafeWithTransactionRetryAsync(
                WriteIsolationLevel,
                cts.Token,
                async (connection, token) =>
                {
                    var journalTable = connection.GetTable<JournalRow>();
                    await journalTable
                        .Where(
                            r =>
                                r.PersistenceId == persistenceId &&
                                r.SequenceNumber == maxMarkedDeletion)
                        .Set(r => r.Deleted, true)
                        .UpdateAsync(token);

                    await journalTable
                        .Where(
                            r =>
                                r.PersistenceId == persistenceId &&
                                r.SequenceNumber < maxMarkedDeletion)
                        .DeleteAsync(token);

                    if (JournalConfig.DaoConfig.SqlCommonCompatibilityMode)
                    {
                        await connection
                            .GetTable<JournalMetaData>()
                            .InsertOrUpdateAsync(
                                insertSetter: () => new JournalMetaData
                                {
                                    PersistenceId = persistenceId,
                                    SequenceNumber = maxMarkedDeletion,
                                },
                                onDuplicateKeyUpdateSetter: jmd => new JournalMetaData(),
                                keySelector: () => new JournalMetaData
                                {
                                    PersistenceId = persistenceId,
                                    SequenceNumber = maxMarkedDeletion,
                                },
                                token: token);

                        await connection
                            .GetTable<JournalMetaData>()
                            .Where(
                                r =>
                                    r.PersistenceId == persistenceId &&
                                    r.SequenceNumber < maxMarkedDeletion)
                            .DeleteAsync(token);
                    }

                    if (JournalConfig.PluginConfig.TagMode != TagMode.Csv)
                    {
                        await connection
                            .GetTable<JournalTagRow>()
                            .Where(
                                r =>
                                    r.SequenceNumber < maxMarkedDeletion &&
                                    r.PersistenceId == persistenceId)
                            .DeleteAsync(token);
                    }
                },
                Logger);
        }

        public async Task<Done> Update(string persistenceId, long sequenceNr, object payload)
        {
            var write = new Persistent(payload, sequenceNr, persistenceId);
            var serialize = Serializer.Serialize(write);

            if (!serialize.IsSuccess)
            {
                throw new ArgumentException(
                    $"Failed to serialize {write.GetType()} for update of {persistenceId}] @ {sequenceNr}",
                    serialize.Failure.Value);
            }

            await ConnectionFactory.ExecuteWithTransactionAsync(
                WriteIsolationLevel,
                ShutdownToken,
                async (connection, token) =>
                {
                    await connection
                        .GetTable<JournalRow>()
                        .Where(
                            r =>
                                r.PersistenceId == persistenceId &&
                                r.SequenceNumber == write.SequenceNr)
                        .Set(r => r.Message, serialize.Get().Message)
                        .UpdateAsync(token);
                });

            return Done.Instance;
        }

        public async Task<long> HighestSequenceNr(string persistenceId, long fromSequenceNr, CancellationToken cancellationToken)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, ShutdownToken);
            return await ConnectionFactory.ExecuteWithTransactionAsync(
                ReadIsolationLevel,
                cts.Token,
                async (connection, token) => (await MaxSeqNumberForPersistenceIdQuery(connection, persistenceId, fromSequenceNr).MaxAsync(token))
                    .GetValueOrDefault(0));
        }

        /// <summary>
        ///     The query runs when the returned source is materialized, and is cancelled if the materialized
        ///     stream stops before it completes.
        /// </summary>
        /// <param name="persistenceId"></param>
        /// <param name="fromSequenceNr"></param>
        /// <param name="toSequenceNr"></param>
        /// <param name="max"></param>
        /// <returns></returns>
        public override Task<Source<Util.Try<ReplayCompletion>, NotUsed>> Messages(
            string persistenceId,
            long fromSequenceNr,
            long toSequenceNr,
            long max)
            => Task.FromResult(
                AsyncSource<JournalRow>
                    .FromEnumerable(
                        this,
                        async (dao, cancellationToken) =>
                        {
                            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, dao.ShutdownToken);
                            return await dao.ConnectionFactory.ExecuteWithTransactionAsync(
                                dao.ReadIsolationLevel,
                                cts.Token,
                                async (connection, token) =>
                                {
                                    IQueryable<JournalRow> query = connection
                                        .GetTable<JournalRow>()
                                        .Where(
                                            r =>
                                                r.PersistenceId == persistenceId &&
                                                r.SequenceNumber >= fromSequenceNr &&
                                                r.SequenceNumber <= toSequenceNr &&
                                                r.Deleted == false)
                                        .OrderBy(r => r.SequenceNumber);

                                    if (max <= int.MaxValue)
                                        query = query.Take((int)max);

                                    return await query.ToListAsync(token);
                                });
                        })
                    .Via(_deserializeFlowMapped));

        private async Task QueueWriteJournalRows(Seq<JournalRow> xs, CancellationToken cancellationToken)
        {
            var promise = new TaskCompletionSource<NotUsed>(TaskCreationOptions.RunContinuationsAsynchronously);

            // Send promise and rows into queue. If the Queue takes it,
            // It will write the Promise state when finished writing (or failing)
            var result = await WriteQueue.OfferAsync(new WriteQueueEntry(promise, xs, cancellationToken));

            switch (result)
            {
                case QueueOfferResult.Enqueued:
                    break;

                case QueueOfferResult.Failure f:
                    promise.TrySetException(new Exception("Failed to write journal row batch", f.Cause));
                    break;

                case QueueOfferResult.Dropped:
                    promise.TrySetException(
                        new Exception(
                            $"Failed to enqueue journal row batch write, the queue buffer was full ({JournalConfig.DaoConfig.BufferSize} elements)"));
                    break;

                case QueueOfferResult.QueueClosed:
                    promise.TrySetException(
                        new Exception(
                            "Failed to enqueue journal row batch write, the queue was closed."));
                    break;
            }

            await promise.Task.WaitAsync(ShutdownToken);
        }

        private async Task WriteJournalRows(Seq<JournalRow> xs, ImmutableList<CancellationToken> cancellationTokens)
        {
            switch (xs.Count)
            {
                case 0:
                    break;

                // hot path:
                // If we only have one row, penalty for BulkCopy
                // Isn't worth it due to insert caching/etc.
                case 1 when _tagWriteMode == TagMode.Csv || xs.Head().TagArray.Length == 0:
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ShutdownToken, cancellationTokens[0]);
                    await ConnectionFactory.ExecuteWithTransactionAsync(
                        WriteIsolationLevel,
                        cts.Token,
                        async (connection, token) => await connection.InsertAsync(xs.Head, token));
                    break;
                }

                default:
                    await InsertMultiple(xs, cancellationTokens);
                    break;
            }
        }

        private async Task InsertMultiple(Seq<JournalRow> xs, ImmutableList<CancellationToken> cancellationTokens)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationTokens.Add(ShutdownToken).ToArray());
            await ConnectionFactory.ExecuteWithTransactionAsync(
                WriteIsolationLevel,
                cts.Token,
                async (connection, token) =>
                {
                    if (_tagWriteMode == TagMode.Csv)
                    {
                        await BulkInsertNoTagTableTags(connection, xs, JournalConfig.DaoConfig, token);
                    }
                    else
                    {
                        switch (connection.SupportsTagTableQueryableInsert
                                    ? _tagTableQueryableInsertMode
                                    : TagTableQueryableInsertMode.Off)
                        {
                            case TagTableQueryableInsertMode.Parameterized:
                            case TagTableQueryableInsertMode.Inline:
                                // The fast path exists to correlate tag rows with generated orderings.
                                // Without any tags a plain BulkCopy is cheaper: no query building and
                                // no OUTPUT/RETURNING results to read back. For a single tagged row,
                                // one insert returning its identity plus the tag BulkCopy is cheaper too.
                                if (!xs.Exists(static r => r.TagArray.Length > 0))
                                    await BulkInsertNoTagTableTags(connection, xs, JournalConfig.DaoConfig, token);
                                else if (xs.Count == 1)
                                    await InsertWithOrderingAndBulkInsertTags(connection, xs, JournalConfig.DaoConfig, token);
                                else
                                    await RunFastInsertEventParams(connection, xs, token);
                                break;

                            default: // Off
                            {
                                var config = JournalConfig.DaoConfig;
                                var tail = xs;
                                while (tail.Count > 0)
                                {
                                    (var noTags, tail) = tail.Span(r => r.TagArray.Length == 0);
                                    if (noTags.Count > 0)
                                        await BulkInsertNoTagTableTags(connection, noTags, config, token);

                                    (var hasTags, tail) = tail.Span(r => r.TagArray.Length > 0);
                                    if (hasTags.Count > 0)
                                        await InsertWithOrderingAndBulkInsertTags(connection, hasTags, config, token);
                                }
                                break;
                            }
                        }
                    }
                });
        }

        public sealed class JournalRowIns
        {
            public string PersistenceId { get; set; }
            public long SequenceNumber { get; set; }
            public byte[] Message { get; set; }
            public string Manifest { get; set; }
            public long Timestamp { get; set; }
            public int? Identifier { get; set; }
            public string? WriterUuid { get; set; }
        }

        protected async Task RunFastInsertEventParams(AkkaDataConnection connection, Seq<JournalRow> xs, CancellationToken token)
        {
            var roundTripByteLimit = JournalConfig.DaoConfig.AsQueryableInsertSqlLengthLimit;
            var features = GetProviderTagInsertFeatures(connection);
            // The UNNEST tag arrays are a fixed number of parameters on every command.
            var maxParameters = Math.Max(
                1,
                GetAsQueryableInsertMaxParameters(connection) - (features.UnnestTags ? UnnestTagParameters : 0));
            var parametersPerRow = _journalInsertParametersPerRow;
            // The parameter check below never lets a command hold more rows than this.
            var rowLimit = Math.Min(xs.Length, Math.Max(1, maxParameters / parametersPerRow));
            var currRows = 0;
            var currParameters = 0;
            var currBytes = 0;
            var tagDict = new Dictionary<(string PersistenceId, long SequenceNumber), string[]>();
            JournalRow[]? insertList = null;
            try
            {
                insertList = JournalRowPool.Rent(rowLimit);
                foreach (var journalRow in xs)
                {
                    // Each flush is a separate command inside the caller's transaction, so splitting
                    // a large atomic write here still commits or rolls back as a whole.
                    // A single row is always sent, even if it alone exceeds a (misconfigured) tiny limit.
                    var rowParameters = features.SingleStatement
                        ? parametersPerRow + journalRow.TagArray.Length * features.TagInsertParametersPerRow
                        : parametersPerRow;
                    if (currRows > 0 &&
                        (currParameters + rowParameters > maxParameters ||
                         journalRow.Message.Length * 2 + currBytes > roundTripByteLimit))
                    {
                        await FlushFastInsert(connection, features, insertList, currRows, currParameters > maxParameters, tagDict, token);
                        tagDict.Clear();
                        currRows = 0;
                        currParameters = 0;
                        currBytes = 0;
                    }

                    tagDict[(journalRow.PersistenceId, journalRow.SequenceNumber)] = journalRow.TagArray;
                    insertList[currRows++] = journalRow;
                    currParameters += rowParameters;
                    currBytes += journalRow.Message.Length * 2 + journalRow.Manifest.Length;
                }

                if (currRows > 0)
                    await FlushFastInsert(connection, features, insertList, currRows, currParameters > maxParameters, tagDict, token);
            }
            finally
            {
                if (insertList is not null)
                {
#if NET6_0_OR_GREATER
                    System.Array.Clear(insertList);
#else
                    System.Array.Clear(insertList, 0, insertList.Length);
#endif
                    JournalRowPool.Return(insertList);
                }
            }
        }

        /// <param name="overParameterLimit">
        /// The chunk needs more parameters than one command may hold. Only a chunk of one row can, when that row's
        /// tags alone exceed the limit in the single-statement <c>VALUES</c> form; it then goes through the
        /// two-command path, whose tag insert is split by the parameter limit.
        /// </param>
        private Task FlushFastInsert(
            AkkaDataConnection connection,
            ProviderTagInsertFeatures features,
            JournalRow[] insertList,
            int count,
            bool overParameterLimit,
            Dictionary<(string PersistenceId, long SequenceNumber), string[]> tagDict,
            CancellationToken token)
        {
            var query = BuildAsQueryable(
                connection,
                insertList.Take(count).Select(static jr => new JournalRowIns
                {
                    PersistenceId = jr.PersistenceId,
                    SequenceNumber = jr.SequenceNumber,
                    Message = jr.Message,
                    Manifest = jr.Manifest,
                    Timestamp = jr.Timestamp,
                    Identifier = jr.Identifier,
                    WriterUuid = jr.WriterUuid,
                }));

            return features.SingleStatement && !overParameterLimit
                ? InsertJournalEntriesAndTagsInOneStatement(connection, features, insertList, count, query, token)
                : InsertJournalEntriesWithTags(connection, JournalConfig.DaoConfig, token, tagDict, query);
        }

        public sealed class TagRowIns
        {
            public string PersistenceId { get; set; }
            public long SequenceNumber { get; set; }
            public string Tag { get; set; }
        }

        private static readonly System.Linq.Expressions.Expression<Func<JournalRowIns, JournalRow>> JournalRowWithWriterUuid =
            input => new JournalRow
            {
                PersistenceId = input.PersistenceId,
                SequenceNumber = input.SequenceNumber,
                Message = input.Message,
                Deleted = false,
                Manifest = input.Manifest,
                Timestamp = input.Timestamp,
                Identifier = input.Identifier,
                WriterUuid = input.WriterUuid,
            };

        private static readonly System.Linq.Expressions.Expression<Func<JournalRowIns, JournalRow>> JournalRowWithoutWriterUuid =
            input => new JournalRow
            {
                PersistenceId = input.PersistenceId,
                SequenceNumber = input.SequenceNumber,
                Message = input.Message,
                Deleted = false,
                Manifest = input.Manifest,
                Timestamp = input.Timestamp,
                Identifier = input.Identifier,
            };

        /// <summary>
        /// PostgreSQL only (<c>tagtable-asqueryable-single-statement</c>): inserts the journal rows and their
        /// tag rows in one statement, <c>WITH t AS (INSERT INTO journal ... RETURNING ...) INSERT INTO tags
        /// SELECT ... FROM t JOIN (VALUES ...) ON (persistence_id, sequence_nr)</c>, instead of reading the
        /// generated orderings back and sending the tags in a second command.
        /// </summary>
        private async Task InsertJournalEntriesAndTagsInOneStatement(
            AkkaDataConnection connection,
            ProviderTagInsertFeatures features,
            JournalRow[] insertList,
            int count,
            IQueryable<JournalRowIns> journalRows,
            CancellationToken token)
        {
            var setter = JournalConfig.TableConfig.EventJournalTable.UseWriterUuidColumn
                ? JournalRowWithWriterUuid
                : JournalRowWithoutWriterUuid;

            var tagCount = 0;
            for (var i = 0; i < count; i++)
                tagCount += insertList[i].TagArray.Length;

            if (tagCount == 0)
            {
                await journalRows.InsertAsync(connection.GetTable<JournalRow>(), setter, token);
                return;
            }

            IQueryable<TagRowIns> tagSource;
            if (features.UnnestTags)
            {
                var pids = new string[tagCount];
                var seqs = new long[tagCount];
                var tagValues = new string[tagCount];
                var n = 0;
                for (var i = 0; i < count; i++)
                {
                    var row = insertList[i];
                    foreach (var tag in row.TagArray)
                    {
                        pids[n] = row.PersistenceId;
                        seqs[n] = row.SequenceNumber;
                        tagValues[n++] = tag;
                    }
                }

                tagSource = connection.FromSql<TagRowIns>(
                    $"SELECT * FROM UNNEST({pids}, {seqs}, {tagValues}) AS u(\"PersistenceId\", \"SequenceNumber\", \"Tag\")");
            }
            else
            {
                var tagRows = new List<TagRowIns>(tagCount);
                for (var i = 0; i < count; i++)
                {
                    var row = insertList[i];
                    foreach (var tag in row.TagArray)
                        tagRows.Add(new TagRowIns { PersistenceId = row.PersistenceId, SequenceNumber = row.SequenceNumber, Tag = tag });
                }

                tagSource = BuildTagAsQueryable(connection, tagRows);
            }

            var inserted = journalRows
                .InsertWithOutputQuery(connection.GetTable<JournalRow>(), setter)
                .Select(static r => new { r.Ordering, r.PersistenceId, r.SequenceNumber });

            var tags =
                from e in inserted
                join t in tagSource
                    on new { e.PersistenceId, e.SequenceNumber } equals new { t.PersistenceId, t.SequenceNumber }
                select new { e.Ordering, e.PersistenceId, e.SequenceNumber, t.Tag };

            await tags.InsertAsync(
                connection.GetTable<JournalTagRow>(),
                static x => new JournalTagRow
                {
                    OrderingId = x.Ordering,
                    PersistenceId = x.PersistenceId,
                    SequenceNumber = x.SequenceNumber,
                    TagValue = x.Tag,
                },
                token);
        }

        private IQueryable<TagRowIns> BuildTagAsQueryable(AkkaDataConnection connection, IEnumerable<TagRowIns> rows)
            => _tagTableQueryableInsertMode switch
            {
                TagTableQueryableInsertMode.Parameterized =>
                    connection.AsQueryable(rows, static b => b.Parameterize()),

                // Same rule as the journal rows: strings stay parameters, the sequence number is inlined.
                _ =>
                    connection.AsQueryable(
                        rows,
                        static b => b.Inline().Except(
                            a => a.PersistenceId,
                            a => a.Tag)),
            };

        /// <summary>
        /// Number of SQL parameters per tag row in the single-statement insert (see <see cref="BuildTagAsQueryable"/>).
        /// </summary>
        internal static int TagInsertParametersPerRow(TagTableQueryableInsertMode mode)
            => mode == TagTableQueryableInsertMode.Inline ? 2 : 3;

        /// <summary>
        /// Number of SQL parameters of the UNNEST tag source (persistence ids, sequence numbers, tags),
        /// whatever the number of tag rows.
        /// </summary>
        internal const int UnnestTagParameters = 3;

        /// <summary>
        /// Which experimental tag-insert settings apply, decided from the connection's provider rather than the
        /// HOCON <c>provider-name</c>, because <see cref="JournalConfig.WithDataOptions"/> can select another
        /// provider. Resolved on first use, like <see cref="GetAsQueryableInsertMaxParameters"/>.
        /// </summary>
        private ProviderTagInsertFeatures GetProviderTagInsertFeatures(AkkaDataConnection connection)
            => _providerTagInsertFeatures ??= ResolveProviderTagInsertFeatures(connection.DataProvider);

        private ProviderTagInsertFeatures ResolveProviderTagInsertFeatures(IDataProvider provider)
        {
            // Only PostgreSQL accepts INSERT ... RETURNING inside a CTE (InsertWithOutputQuery).
            var singleStatement = _singleStatementTagInsertRequested && provider is PostgreSQLDataProvider;
            // OPENJSON needs SQL Server 2016 (the database's compatibility level is not checked).
            var tagsAsJson = _tagsAsJsonRequested &&
                             provider is SqlServerDataProvider { Version: >= SqlServerVersion.v2016 };

            if (_singleStatementTagInsertRequested && !singleStatement)
                Logger.Warning(
                    "tagtable-asqueryable-single-statement is on but the provider is {0}; it only applies to PostgreSQL and is ignored.",
                    provider.Name);
            if (_tagsAsJsonRequested && !tagsAsJson)
                Logger.Warning(
                    "tagtable-asqueryable-tags-as-json is on but the provider is {0}; it only applies to SQL Server 2016 or later and is ignored.",
                    provider.Name);

            var unnest = singleStatement && _unnestTagsRequested;
            return new ProviderTagInsertFeatures(
                singleStatement,
                unnest,
                unnest ? 0 : TagInsertParametersPerRow(_tagTableQueryableInsertMode),
                tagsAsJson);
        }

        private sealed class ProviderTagInsertFeatures
        {
            public ProviderTagInsertFeatures(bool singleStatement, bool unnestTags, int tagInsertParametersPerRow, bool tagsAsJson)
            {
                SingleStatement = singleStatement;
                UnnestTags = unnestTags;
                TagInsertParametersPerRow = tagInsertParametersPerRow;
                TagsAsJson = tagsAsJson;
            }

            /// <summary><c>tagtable-asqueryable-single-statement</c> applies (PostgreSQL).</summary>
            public bool SingleStatement { get; }

            /// <summary><c>tagtable-asqueryable-single-statement-unnest</c> applies.</summary>
            public bool UnnestTags { get; }

            /// <summary>Parameters per tag row in the single-statement command; 0 with UNNEST.</summary>
            public int TagInsertParametersPerRow { get; }

            /// <summary><c>tagtable-asqueryable-tags-as-json</c> applies (SQL Server 2016+).</summary>
            public bool TagsAsJson { get; }
        }

        /// <summary>
        /// Maximum number of parameters in one fast-path command: LinqToDB's BulkCopy limit for the
        /// provider, or <c>tagtable-asqueryable-insert-max-parameters</c> when that is set. The configured
        /// value replaces the LinqToDB limit in both directions and is not checked against what the
        /// database accepts. Applies to the journal insert and to the tag-table BulkCopy that follows it.
        /// </summary>
        private int GetAsQueryableInsertMaxParameters(AkkaDataConnection connection)
        {
            if (_asQueryableInsertMaxParameters > 0)
                return _asQueryableInsertMaxParameters;

            var configured = JournalConfig.DaoConfig.AsQueryableInsertMaxParameters;
            return _asQueryableInsertMaxParameters = configured > 0
                ? configured
                : ProviderParameterLimits.MaxParameters(connection.DataProvider);
        }

        /// <summary>
        /// Number of SQL parameters LinqToDB emits per journal row for the given mode
        /// (see <see cref="BuildAsQueryable"/>). Parameterized sends every inserted column as a
        /// parameter; Inline only the columns listed in its <c>Except()</c> (Message, Manifest,
        /// PersistenceId, WriterUuid), with SequenceNumber, Timestamp and Identifier as literals.
        /// <c>Deleted</c> is always a literal.
        /// </summary>
        internal static int JournalInsertParametersPerRow(TagTableQueryableInsertMode mode, bool useWriterUuid)
            => mode switch
            {
                TagTableQueryableInsertMode.Inline => useWriterUuid ? 4 : 3,
                _ => useWriterUuid ? 7 : 6,
            };

        /// <summary>
        /// Builds an <see cref="IQueryable{T}"/> for tag-table fast-path inserts using the
        /// correct LinqToDB <c>AsQueryable</c> overload for the configured
        /// <see cref="TagTableQueryableInsertMode"/>.
        /// <list type="bullet">
        ///   <item><see cref="TagTableQueryableInsertMode.Parameterized"/> — all values as SQL parameters (safest)</item>
        ///   <item><see cref="TagTableQueryableInsertMode.Inline"/> — scalar values as SQL literals,
        ///     byte-heavy columns (<c>Message</c>, <c>Manifest</c>, <c>WriterUuid</c>, <c>PersistenceId</c>)
        ///     excluded from inlining via <c>Except()</c></item>
        /// </list>
        /// </summary>
        private IQueryable<JournalRowIns> BuildAsQueryable(
            AkkaDataConnection connection,
            IEnumerable<JournalRowIns> rows)
            => _tagTableQueryableInsertMode switch
            {
                TagTableQueryableInsertMode.Parameterized =>
                    connection.AsQueryable(rows, static b => b.Parameterize()),

                // Inline: exclude byte-heavy columns from SQL literal embedding to stay within
                // the tagtable-asqueryable-insert-sql-length-limit budget.
                _ =>
                    connection.AsQueryable(
                        rows,
                        static b => b.Inline().Except(
                            a => a.Message,
                            a => a.Manifest,
                            a => a.WriterUuid,
                            a => a.PersistenceId)),
            };

        private async Task InsertJournalEntriesWithTags(
            AkkaDataConnection connection,
            BaseByteArrayJournalDaoConfig journalConfigDaoConfig,
            CancellationToken token,
            Dictionary<(string PersistenceId, long SequenceNumber), string[]> tagDict,
            IQueryable<JournalRowIns> query)
        {
            var inserted = await (this.JournalConfig.TableConfig.EventJournalTable.UseWriterUuidColumn
                ? query.InsertWithOutputListAsync(
                        connection.GetTable<JournalRow>(),
                        (input) =>
                            new JournalRow()
                            {
                                PersistenceId = input.PersistenceId,
                                SequenceNumber = input.SequenceNumber,
                                Message = input.Message,
                                Deleted = false,
                                Manifest = input.Manifest,
                                Timestamp = input.Timestamp,
                                Identifier = input.Identifier,
                                WriterUuid = input.WriterUuid,
                            },
                        (inserted) => new { inserted.Ordering, inserted.PersistenceId, inserted.SequenceNumber },
                        token)
                :
                query.InsertWithOutputListAsync(
                        connection.GetTable<JournalRow>(),
                        (input) =>
                            new JournalRow()
                            {
                                PersistenceId = input.PersistenceId,
                                SequenceNumber = input.SequenceNumber,
                                Message = input.Message,
                                Deleted = false,
                                Manifest = input.Manifest,
                                Timestamp = input.Timestamp,
                                Identifier = input.Identifier,
                            },
                        (inserted) => new { inserted.Ordering, inserted.PersistenceId, inserted.SequenceNumber }, token)
                );

            var tagsToInsert = inserted.SelectMany(a =>
            {
                if (tagDict.TryGetValue((a.PersistenceId, a.SequenceNumber), out var tags))
                {
                    return tags.Select(t => new JournalTagRow()
                    {
                        OrderingId = a.Ordering,
                        PersistenceId = a.PersistenceId,
                        SequenceNumber = a.SequenceNumber,
                        TagValue = t,
                    });
                }
                else
                    return Enumerable.Empty<JournalTagRow>();
            });

            if (GetProviderTagInsertFeatures(connection).TagsAsJson)
            {
                await InsertTagsAsJson(connection, tagsToInsert, token);
                return;
            }

            await connection.GetTable<JournalTagRow>()
                .BulkCopyAsync(
                    new BulkCopyOptions()
                        .WithBulkCopyType(BulkCopyType.MultipleRows)
                        .WithUseParameters(journalConfigDaoConfig.PreferParametersOnMultiRowInsert)
                        .WithMaxParametersForBatch(_asQueryableInsertMaxParameters)
                        .WithMaxBatchSize(journalConfigDaoConfig.DbRoundTripTagBatchSize),
                    tagsToInsert,
                    token);
        }

        /// <summary>
        /// SQL Server only (<c>tagtable-asqueryable-tags-as-json</c>): inserts the tag rows from a single JSON
        /// parameter, so the command text does not depend on the tag values or on how many there are.
        /// </summary>
        private static async Task InsertTagsAsJson(
            AkkaDataConnection connection,
            IEnumerable<JournalTagRow> tags,
            CancellationToken token)
        {
            var buffer = new ArrayBufferWriter<byte>(4096);
            var any = false;
            using (var json = new Utf8JsonWriter(buffer))
            {
                json.WriteStartArray();
                foreach (var tag in tags)
                {
                    any = true;
                    json.WriteStartObject();
                    json.WriteNumber("o", tag.OrderingId);
                    json.WriteString("p", tag.PersistenceId);
                    json.WriteNumber("s", tag.SequenceNumber);
                    json.WriteString("t", tag.TagValue);
                    json.WriteEndObject();
                }

                json.WriteEndArray();
            }

            if (!any)
                return;

            var payload = new DataParameter("tags", Encoding.UTF8.GetString(buffer.WrittenSpan), DataType.NVarChar);

            // OPENJSON returns NULL for a value longer than its column, so the string columns are wider than
            // the table's: an over-long tag then fails with the usual truncation error.
            await connection
                .FromSql<TagRowJson>(
                    $"SELECT * FROM OPENJSON({payload}) WITH (OrderingId bigint '$.o', PersistenceId nvarchar(4000) '$.p', SequenceNumber bigint '$.s', Tag nvarchar(4000) '$.t')")
                .InsertAsync(
                    connection.GetTable<JournalTagRow>(),
                    static x => new JournalTagRow
                    {
                        OrderingId = x.OrderingId,
                        PersistenceId = x.PersistenceId,
                        SequenceNumber = x.SequenceNumber,
                        TagValue = x.Tag,
                    },
                    token);
        }

        public sealed class TagRowJson
        {
            public long OrderingId { get; set; }
            public string PersistenceId { get; set; }
            public long SequenceNumber { get; set; }
            public string Tag { get; set; }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static async Task InsertWithOrderingAndBulkInsertTags(
            AkkaDataConnection connection,
            Seq<JournalRow> xs,
            BaseByteArrayJournalDaoConfig config,
            CancellationToken token)
        {
            var tagsToInsert = new List<JournalTagRow>(xs.Count);

            // We could not do bulk copy and retrieve the inserted ids
            // Issue: https://github.com/linq2db/linq2db/issues/2960
            // We're forced to insert the rows one by one.
            foreach (var journalRow in xs)
            {
                var dbId = await connection.InsertWithInt64IdentityAsync(journalRow, token);

                tagsToInsert.AddRange(
                    journalRow.TagArray.Select(
                        s1 => new JournalTagRow
                        {
                            OrderingId = dbId,
                            TagValue = s1,
                            PersistenceId = journalRow.PersistenceId,
                            SequenceNumber = journalRow.SequenceNumber,
                        }));
            }

            await connection
                .GetTable<JournalTagRow>()
                .BulkCopyAsync(
                    new BulkCopyOptions()
                        .WithBulkCopyType(BulkCopyType.MultipleRows)
                        .WithUseParameters(config.PreferParametersOnMultiRowInsert)
                        .WithMaxBatchSize(config.DbRoundTripTagBatchSize),
                    tagsToInsert,
                    token);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static async Task BulkInsertNoTagTableTags(
            AkkaDataConnection connection,
            Seq<JournalRow> xs,
            BaseByteArrayJournalDaoConfig config,
            CancellationToken token)
            => await connection
                .GetTable<JournalRow>()
                .BulkCopyAsync(
                    new BulkCopyOptions()
                        .WithBulkCopyType(
                            xs.Count > config.MaxRowByRowSize
                                ? BulkCopyType.Default
                                : BulkCopyType.MultipleRows)
                        .WithUseParameters(config.PreferParametersOnMultiRowInsert)
                        .WithMaxBatchSize(config.DbRoundTripBatchSize),
                    xs,
                    token);

        // By using a custom flatten here, we avoid an Enumerable/LINQ allocation
        // And are able to have a little more control over default capacity of array.
        private static IEnumerable<JournalRow> FlattenListOfListsToList(List<Util.Try<JournalRow[]>> source)
        {
            var rows = new List<JournalRow>(
                source.Count > 4
                    ? source.Count
                    : 4);

            foreach (var t in source)
            {
                var item = t.Success.Value;
                if (item is not null)
                    rows.AddRange(item);
            }

            return rows;
        }

        protected static ImmutableList<Exception> BuildWriteRejections(List<Util.Try<JournalRow[]>> serializedTries)
        {
            var builderEx = new Exception[serializedTries.Count];
            for (var i = 0; i < serializedTries.Count; i++)
                builderEx[i] = serializedTries[i].Failure.Value;

            return ImmutableList.CreateRange(builderEx);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static IQueryable<long> MaxMarkedForDeletionMaxPersistenceIdQuery(
            AkkaDataConnection connection,
            string persistenceId, 
            long maxSequenceNr)
            => connection
                .GetTable<JournalRow>()
                .Where(r => r.PersistenceId == persistenceId && r.SequenceNumber <= maxSequenceNr)
                .OrderByDescending(r => r.SequenceNumber)
                .Select(r => r.SequenceNumber)
                .Take(1);

        private IQueryable<long?> MaxSeqNumberForPersistenceIdQuery(
            AkkaDataConnection connection,
            string persistenceId,
            long minSequenceNumber = 0)
        {
            if (minSequenceNumber != 0)
            {
                return JournalConfig.DaoConfig.SqlCommonCompatibilityMode
                    ? MaxSeqForPersistenceIdQueryableCompatibilityModeWithMinId(
                        connection,
                        persistenceId,
                        minSequenceNumber)
                    : MaxSeqForPersistenceIdQueryableNativeModeMinId(
                        connection,
                        persistenceId,
                        minSequenceNumber);
            }

            return JournalConfig.DaoConfig.SqlCommonCompatibilityMode
                ? MaxSeqForPersistenceIdQueryableCompatibilityMode(connection, persistenceId)
                : MaxSeqForPersistenceIdQueryableNativeMode(connection, persistenceId);
        }

        private static IQueryable<long?> MaxSeqForPersistenceIdQueryableNativeMode(
            AkkaDataConnection connection,
            string persistenceId)
            => connection
                .GetTable<JournalRow>()
                .Where(r => r.PersistenceId == persistenceId)
                .Select(r => (long?)r.SequenceNumber);

        private static IQueryable<long?> MaxSeqForPersistenceIdQueryableNativeModeMinId(
            AkkaDataConnection connection,
            string persistenceId,
            long minSequenceNumber)
            => connection
                .GetTable<JournalRow>()
                .Where(
                    r =>
                        r.PersistenceId == persistenceId &&
                        r.SequenceNumber > minSequenceNumber)
                .Select(r => (long?)r.SequenceNumber);

        private static IQueryable<long?> MaxSeqForPersistenceIdQueryableCompatibilityModeWithMinId(
            AkkaDataConnection connection,
            string persistenceId,
            long minSequenceNumber)
            => connection
                .GetTable<JournalRow>()
                .Where(
                    r =>
                        r.PersistenceId == persistenceId &&
                        r.SequenceNumber > minSequenceNumber)
                .Select(r => LinqToDB.Sql.Ext.Max<long?>(r.SequenceNumber).ToValue())
                .Union(
                    connection
                        .GetTable<JournalMetaData>()
                        .Where(
                            r =>
                                r.SequenceNumber > minSequenceNumber &&
                                r.PersistenceId == persistenceId)
                        .Select(r => LinqToDB.Sql.Ext.Max<long?>(r.SequenceNumber).ToValue()));

        private static IQueryable<long?> MaxSeqForPersistenceIdQueryableCompatibilityMode(
            AkkaDataConnection connection,
            string persistenceId)
            => connection
                .GetTable<JournalRow>()
                .Where(r => r.PersistenceId == persistenceId)
                .Select(r => LinqToDB.Sql.Ext.Max<long?>(r.SequenceNumber).ToValue())
                .Union(
                    connection
                        .GetTable<JournalMetaData>()
                        .Where(r => r.PersistenceId == persistenceId)
                        .Select(r => LinqToDB.Sql.Ext.Max<long?>(r.SequenceNumber).ToValue()));

        private static Func<Util.Try<(IPersistentRepresentation, string[], long)>, Util.Try<ReplayCompletion>> MessageWithBatchMapper()
            => x => x.IsSuccess
                ? new Util.Try<ReplayCompletion>(new ReplayCompletion(x.Success.Value))
                : new Util.Try<ReplayCompletion>(x.Failure.Value);
    }
}
