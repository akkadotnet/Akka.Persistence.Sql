// -----------------------------------------------------------------------
//  <copyright file="SqlReadJournal.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Event;
using Akka.Persistence.Journal;
using Akka.Persistence.Query;
using Akka.Persistence.Sql.Config;
using Akka.Persistence.Sql.Db;
using Akka.Persistence.Sql.Extensions;
using Akka.Persistence.Sql.Journal;
using Akka.Persistence.Sql.Journal.Dao;
using Akka.Persistence.Sql.Journal.Types;
using Akka.Persistence.Sql.Query.Dao;
using Akka.Persistence.Sql.Query.InternalProtocol;
using Akka.Persistence.Sql.Utility;
using Akka.Streams;
using Akka.Streams.Dsl;
using Akka.Util;

namespace Akka.Persistence.Sql.Query
{
    public class SqlReadJournal :
        IPersistenceIdsQuery,
        ICurrentPersistenceIdsQuery,
        IEventsByPersistenceIdQuery,
        ICurrentEventsByPersistenceIdQuery,
        IEventsByTagQuery,
        ICurrentEventsByTagQuery,
        IAllEventsQuery,
        ICurrentAllEventsQuery
    {
        // ReSharper disable once UnusedMember.Global
        [Obsolete(message: "Use SqlPersistence.Get(ActorSystem).DefaultConfig instead")]
        public static readonly Configuration.Config DefaultConfiguration = SqlWriteJournal.DefaultConfiguration;

        private readonly Source<long, ICancelable> _delaySource;
        private readonly EventAdapters _eventAdapters;
        private readonly IActorRef _journalSequenceActor;
        private readonly DbStateHolder _customQueryState;
        private readonly ActorMaterializer _mat;
        private readonly ReadJournalConfig _readJournalConfig;
        private readonly ByteArrayReadJournalDao _readJournalDao;
        private readonly ExtendedActorSystem _system;
        private readonly IActorRef _queryPermitter;
        private readonly ILoggingAdapter _log;
        private readonly ByteArrayJournalSerializer _serializer;

        public SqlReadJournal(
            ExtendedActorSystem system,
            Configuration.Config config)
        {
            _readJournalConfig = new ReadJournalConfig(config);

            var setup = system.Settings.Setup;
            var singleSetup = setup.Get<DataOptionsSetup>();
            if (singleSetup.HasValue)
                _readJournalConfig = singleSetup.Value.Apply(_readJournalConfig);
            
            var multiSetup = setup.Get<MultiDataOptionsSetup>();
            if (multiSetup.HasValue && multiSetup.Value.TryGetDataOptionsFor(_readJournalConfig.PluginId, out var dataOptions))
                _readJournalConfig = _readJournalConfig.WithDataOptions(dataOptions!);

            _eventAdapters = Persistence.Instance.Apply(system).AdaptersFor(_readJournalConfig.WritePluginId);
            
            // Fix for https://github.com/akkadotnet/Akka.Persistence.Sql/issues/344
            var writeJournal = Persistence.Instance.Apply(system).JournalFor(_readJournalConfig.WritePluginId);
            // we want to block, we want to crash if the journal is not available
            var started = writeJournal.Ask<Initialized>(IsInitialized.Instance, TimeSpan.FromSeconds(5)).Result;
            
            _system = system;

            var connFact = new AkkaPersistenceDataConnectionFactory(_readJournalConfig);

            _mat = Materializer.CreateSystemMaterializer(
                context: system,
                settings: ActorMaterializerSettings.Create(system),
                namePrefix: $"l2db-query-mat-{Guid.NewGuid():N}");

            _log = Logging.GetLogger(system, $"{_readJournalConfig.PluginId}-{nameof(SqlReadJournal)}");
            _queryPermitter = system.SystemActorOf(
                Props.Create(() => new QueryThrottler(_readJournalConfig.MaxConcurrentQueries)), 
                $"{_readJournalConfig.PluginId}-query-permitter");

            _serializer = new ByteArrayJournalSerializer(
                journalConfig: _readJournalConfig,
                serializer: system.Serialization,
                separator: _readJournalConfig.PluginConfig.TagSeparator,
                writerUuid: null);

            _customQueryState = new DbStateHolder(
                connectionFactory: connFact,
                isolationLevel: _readJournalConfig.ReadIsolationLevel,
                shutdownToken: default,
                mode: _readJournalConfig.PluginConfig.TagMode,
                queryPermitter: _queryPermitter,
                queryThrottleTimeout: _readJournalConfig.QueryThrottleTimeout);

            _readJournalDao = new ByteArrayReadJournalDao(
                scheduler: system.Scheduler.Advanced,
                materializer: _mat,
                connectionFactory: connFact,
                readJournalConfig: _readJournalConfig,
                serializer: _serializer,
                _queryPermitter,
                // TODO: figure out a way to signal shutdown to the query executor here
                default);

            _journalSequenceActor = system.SystemActorOf(
                props: Props.Create(
                    () => new JournalSequenceActor(
                        _readJournalDao,
                        _readJournalConfig.JournalSequenceRetrievalConfiguration)),
                name: $"{_readJournalConfig.PluginId}-{_readJournalConfig.TableConfig.EventJournalTable.Name}-akka-persistence-sql-sequence-actor");

            _delaySource = Source.Tick(TimeSpan.FromSeconds(0), _readJournalConfig.RefreshInterval, 0L).Take(1);
        }

        public static string Identifier => "akka.persistence.query.journal.sql";

        /// <summary>
        ///     Escape hatch for building custom queries on top of this read journal. Not part of the
        ///     supported API; see <see cref="AdvancedReadJournal" />.
        /// </summary>
        [Experimental(ExperimentalApis.AdvancedAccess)]
        public AdvancedReadJournal Advanced => new(this);

        public Source<EventEnvelope, NotUsed> AllEvents(Offset offset)
            => offset is FromEnd fe
                ? ResolveFromEnd(null, fe.Count, start => Events(start, null))
                : Events(
                    offset is Sequence s
                        ? s.Value
                        : 0,
                    null);

        public Source<EventEnvelope, NotUsed> CurrentAllEvents(Offset offset)
            => offset is FromEnd fe
                ? ResolveFromEnd(null, fe.Count, CurrentAllEventsFrom)
                : CurrentAllEventsFrom(
                    offset is Sequence s
                        ? s.Value
                        : 0);

        private Source<EventEnvelope, NotUsed> CurrentAllEventsFrom(long offset)
            => AsyncSource<long>
                .FromEnumerable(
                    state: _readJournalDao,
                    func: async (input, token) => new[] { await input.MaxJournalSequenceAsync(token) })
                .ConcatMany(maxInDb => Events(offset, maxInDb));

        public Source<EventEnvelope, NotUsed> CurrentEventsByPersistenceId(
            string persistenceId,
            long fromSequenceNr,
            long toSequenceNr)
            => EventsByPersistenceIdSource(
                persistenceId: persistenceId,
                fromSequenceNr: fromSequenceNr,
                toSequenceNr: toSequenceNr,
                refreshInterval: Option<(TimeSpan, IScheduler)>.None);

        public Source<EventEnvelope, NotUsed> CurrentEventsByTag(string tag, Offset offset)
            => offset is FromEnd fe
                ? ResolveFromEnd(tag, fe.Count, start => CurrentEventsByTag(tag, start))
                : CurrentEventsByTag(tag, (offset as Sequence)?.Value ?? 0);

        public Source<string, NotUsed> CurrentPersistenceIds()
            => _readJournalDao.AllPersistenceIdsSource(long.MaxValue);

        public Source<EventEnvelope, NotUsed> EventsByPersistenceId(
            string persistenceId,
            long fromSequenceNr,
            long toSequenceNr)
            => EventsByPersistenceIdSource(
                persistenceId: persistenceId,
                fromSequenceNr: fromSequenceNr,
                toSequenceNr: toSequenceNr,
                refreshInterval: Option<(TimeSpan, IScheduler)>.Create(
                    (_readJournalConfig.RefreshInterval, _system.Scheduler)));

        public Source<EventEnvelope, NotUsed> EventsByTag(string tag, Offset offset)
            => offset is FromEnd fe
                ? ResolveFromEnd(tag, fe.Count, start => EventsByTag(tag, start, null))
                : EventsByTag(
                    tag,
                    offset is Sequence s
                        ? s.Value
                        : 0,
                    null);

        // Resolves a FromEnd(N) offset into a concrete exclusive start offset, then defers to the normal
        // forward-streaming query. Mirrors the existing async MaxJournalSequence resolution pattern.
        private Source<EventEnvelope, NotUsed> ResolveFromEnd(
            string tag,
            int count,
            Func<long, Source<EventEnvelope, NotUsed>> continuation)
            => AsyncSource<long>
                .FromEnumerable(
                    state: new { dao = _readJournalDao, tag, count },
                    func: async (input, token) => new[] { await input.dao.FromEndStartOffsetAsync(input.tag, input.count, token) })
                .ConcatMany(continuation);

        public Source<string, NotUsed> PersistenceIds()
            => Source
                .Repeat(0L)
                .ConcatMany(
                    _ =>
                        _delaySource
                            .MapMaterializedValue(_ => NotUsed.Instance)
                            .ConcatMany(_ => CurrentPersistenceIds()))
                .StatefulSelectMany<string, string, NotUsed>(
                    () =>
                    {
                        var knownIds = ImmutableHashSet<string>.Empty;

                        IEnumerable<string> Next(string id)
                        {
                            var xs = ImmutableHashSet<string>.Empty.Add(id).Except(knownIds);
                            knownIds = knownIds.Add(id);
                            return xs;
                        }

                        return Next;
                    });

        internal Task<T> ExecuteCustomQueryAsync<T>(
            Func<AkkaDataConnection, CancellationToken, Task<T>> query,
            CancellationToken token)
            => _customQueryState.ConnectionFactory.ExecuteQueryWithTransactionAsync(_customQueryState, token, query);

        internal async Task<long> GetMaxOrderingIdAsync(CancellationToken token)
            => (await AskMaxOrderingIdAsync(token)).Max;

        internal EventEnvelope[] ToEnvelopes(JournalRow row)
        {
            var (representation, tags, ordering) = _serializer.DeserializeRow(row).Get();
            return ToEnvelopes(representation, tags, ordering);
        }

        private Task<MaxOrderingId> AskMaxOrderingIdAsync(CancellationToken token)
            => _journalSequenceActor.Ask<MaxOrderingId>(
                GetMaxOrderingId.Instance,
                _readJournalConfig.JournalSequenceRetrievalConfiguration.AskTimeout,
                token);

        private EventEnvelope[] ToEnvelopes(IPersistentRepresentation representation, string[] tags, long ordering)
            => AdaptEvents(representation)
                .Select(
                    r =>
                        new EventEnvelope(
                            offset: new Sequence(ordering),
                            persistenceId: r.PersistenceId,
                            sequenceNr: r.SequenceNr,
                            @event: r.Payload,
                            timestamp: r.Timestamp,
                            tags: tags))
                .ToArray();

        private IImmutableList<IPersistentRepresentation> AdaptEvents(
            IPersistentRepresentation persistentRepresentation)
            => _eventAdapters
                .Get(persistentRepresentation.Payload.GetType())
                .FromJournal(persistentRepresentation.Payload, persistentRepresentation.Manifest)
                .Events
                .Select(persistentRepresentation.WithPayload)
                .ToImmutableList();

        private Source<EventEnvelope, NotUsed> EventsByPersistenceIdSource(
            string persistenceId,
            long fromSequenceNr,
            long toSequenceNr,
            Option<(TimeSpan, IScheduler)> refreshInterval)
            => _readJournalDao
                .MessagesWithBatch(persistenceId, fromSequenceNr, toSequenceNr, _readJournalConfig.MaxBufferSize, refreshInterval)
                .SelectAsync(1, representationAndOrdering => Task.FromResult(representationAndOrdering.Get()))
                .SelectMany(r => AdaptEvents(r.Representation).Select(_ => new { representation = r.Representation, ordering = r.Ordering, tags = r.Tags}))
                .Select(
                    r =>
                        new EventEnvelope(
                            offset: new Sequence(r.ordering),
                            persistenceId: r.representation.PersistenceId,
                            sequenceNr: r.representation.SequenceNr,
                            @event: r.representation.Payload,
                            timestamp: r.representation.Timestamp, 
                            tags: r.tags));

        private Source<EventEnvelope[], NotUsed> CurrentJournalEvents(long offset, long max, MaxOrderingId latestOrdering)
        {
            if (latestOrdering.Max < offset)
                return Source.Empty<EventEnvelope[]>();

            return _readJournalDao
                .Events(offset, latestOrdering.Max, max)
                .SelectAsync(1, r => Task.FromResult(r.Get()))
                .Select(
                    a =>
                    {
                        var (representation, tags, ordering) = a;
                        return ToEnvelopes(representation, tags, ordering);
                    });
        }

        private Source<EventEnvelope, NotUsed> CurrentJournalEventsByTag(
            string tag,
            long offset,
            long max,
            MaxOrderingId latestOrdering)
        {
            if (latestOrdering.Max < offset)
                return Source.Empty<EventEnvelope>();

            return _readJournalDao
                .EventsByTag(tag, offset, latestOrdering.Max, max)
                .SelectAsync(1, r => Task.FromResult(r.Get()))
                .SelectMany(
                    a =>
                    {
                        var (representation, tags, ordering) = a;
                        return ToEnvelopes(representation, tags, ordering);
                    });
        }

        private Source<EventEnvelope, NotUsed> EventsByTag(string tag, long offset, long? terminateAfterOffset)
            => Source.From(
                () => PollEventsAsync(
                    offset,
                    terminateAfterOffset,
                    (from, queryUntil) => CurrentJournalEventsByTag(tag, from, _readJournalConfig.MaxBufferSize, queryUntil),
                    xs => xs));

        private Source<EventEnvelope, NotUsed> CurrentEventsByTag(string tag, long offset)
            => AsyncSource<long>
                .FromEnumerable(
                    state: new { readJournalDao = _readJournalDao },
                    func: async (input, token) => new[] { await input.readJournalDao.MaxJournalSequenceAsync(token) })
                .ConcatMany(maxInDb => EventsByTag(tag, offset, maxInDb));

        private Source<EventEnvelope, NotUsed> Events(long offset, long? terminateAfterOffset)
            => Source.From(
                () => PollEventsAsync(
                    offset,
                    terminateAfterOffset,
                    (from, queryUntil) => CurrentJournalEvents(from, _readJournalConfig.MaxBufferSize, queryUntil),
                    xs => xs.SelectMany(x => x)));

        // Polls the journal in batches. The token is cancelled when the stream stops, which cancels the
        // in-flight batch query and any pending refresh delay.
        private async IAsyncEnumerable<EventEnvelope> PollEventsAsync<T>(
            long offset,
            long? terminateAfterOffset,
            Func<long, MaxOrderingId, Source<T, NotUsed>> batchSource,
            Func<IReadOnlyList<T>, IEnumerable<EventEnvelope>> envelopesOf,
            [EnumeratorCancellation] CancellationToken token = default)
        {
            var batchSize = _readJournalConfig.MaxBufferSize;

            while (true)
            {
                var queryUntil = await AskMaxOrderingIdAsync(token);

                var xs = new List<T>();
                await foreach (var x in batchSource(offset, queryUntil).RunAsAsyncEnumerable(_mat).WithCancellation(token))
                    xs.Add(x);

                // Cancellation completes the batch stream early: never mistake that for a short batch.
                token.ThrowIfCancellationRequested();

                var hasMoreEvents = xs.Count == batchSize;
                var envelopes = envelopesOf(xs).ToImmutableList();

                var shouldStop = terminateAfterOffset is long end &&
                    ((!hasMoreEvents && end <= queryUntil.Max) ||
                     envelopes.Exists(r => r.Offset is Sequence s && s.Value >= end));

                var nextStartingOffset = xs.Count == 0
                    ? Math.Max(offset, queryUntil.Max)
                    : envelopes.Select(r => r.Offset as Sequence)
                        .Max(t => t?.Value ?? long.MinValue);

                foreach (var envelope in envelopes)
                    yield return envelope;

                if (shouldStop)
                    yield break;

                offset = nextStartingOffset;
                if (!hasMoreEvents)
                    await QueryDelay.WaitAsync(_readJournalConfig.RefreshInterval, _system.Scheduler, token);
            }
        }
    }
}
