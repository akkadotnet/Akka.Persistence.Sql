// -----------------------------------------------------------------------
//  <copyright file="LatestSnapshotBatchingSpecBase.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Akka.Configuration;
using Akka.Event;
using Akka.Persistence.Sql.Config;
using Akka.Persistence.Sql.Db;
using Akka.Persistence.Sql.Snapshot;
using Akka.Persistence.Sql.Tests.Common.Containers;
using Akka.Persistence.Sql.Utility;
using Akka.Streams;
using LinqToDB;
using LinqToDB.Async;
using LinqToDB.Data;
using LinqToDB.Interceptors;
using Xunit;

namespace Akka.Persistence.Sql.Tests
{
    /// <summary>
    ///     Checks that combining reads of the latest snapshots returns the same answers as separate reads.
    /// </summary>
    public abstract class LatestSnapshotBatchingSpecBase : Akka.TestKit.Xunit.TestKit
    {
        private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);
        private readonly ITestContainer _container;

        protected LatestSnapshotBatchingSpecBase(ITestOutputHelper output, ITestContainer container)
            : base(SqlPersistence.DefaultConfiguration, output: output)
        {
            _container = container;
            if (!container.InitializeDbAsync().Wait(TimeSpan.FromSeconds(10)))
                throw new Exception("Failed to clean up database in 10 seconds");
        }

        /// <summary>
        ///     Makes a Turkish collation the default of the current database, or null if there is no such default.
        /// </summary>
        protected virtual string? TurkishCollationSql => null;

        /// <summary>
        ///     Low, so that most readers have to wait and share a batch.
        /// </summary>
        protected virtual string Parallelism => "2";

        [Fact(DisplayName = "Concurrent readers should each get their own latest snapshot, or none")]
        public async Task ConcurrentReaders()
        {
            var statements = new StatementRecorder();
            using var dao = await CreateDao(statements);
            // Ids with an odd number have no snapshot, so every batch has readers with and without a result.
            foreach (var i in Enumerable.Range(0, 100).Where(i => i % 2 == 0))
            foreach (var sequenceNr in new long[] { 5, 100, 20 })
                await Save(dao, $"pid-{i}", sequenceNr);
            statements.Clear();

            var results = await Task.WhenAll(
                    Enumerable.Range(0, 200).Select(i => dao.LatestSnapshotAsync($"pid-{i % 100}", CancellationToken.None)))
                .WaitAsync(Deadline);

            for (var i = 0; i < results.Length; i++)
            {
                var id = i % 100;
                if (id % 2 == 1)
                {
                    Assert.False(results[i].HasValue);
                    continue;
                }

                Assert.True(results[i].HasValue);
                Assert.Equal($"pid-{id}", results[i].Value.Metadata.PersistenceId);
                Assert.Equal(100, results[i].Value.Metadata.SequenceNr);
                Assert.Equal($"pid-{id}@100", results[i].Value.Snapshot);
            }

            Assert.InRange(statements.Count, 1, 100);
            Assert.All(statements.Texts, sql => Assert.DoesNotContain("pid-", sql));
        }

        [Fact(DisplayName = "Batches of any size should only use a few different statements")]
        public async Task StatementTexts()
        {
            var statements = new StatementRecorder();
            using var dao = await CreateDao(statements);
            var ids = Enumerable.Range(0, 60).Select(i => $"pid-{i}").ToArray();
            foreach (var id in ids)
                await Save(dao, id, 1);
            statements.Clear();

            for (var readers = 1; readers <= ids.Length; readers++)
            {
                var expected = ids.TakeLast(readers).ToArray();
                Assert.Equal(expected.Select(id => $"{id}@1"), await Task.WhenAll(expected.Select(id => Read(dao, id))).WaitAsync(Deadline));
            }

            // 1, 2, 4, 8, 16 and 25 ids. LinqToDB only keeps 16 compiled queries that differ in the number of ids.
            Assert.InRange(statements.Texts.Distinct().Count(), 2, 6);
        }

        [Fact(DisplayName = "Ids that are used to fill up batches should not affect other readers")]
        public async Task UnusedIds()
        {
            using var dao = await CreateDao();
            await Save(dao, $"{KeyFilter.UnusedKey}1", 1);
            await Save(dao, $"{KeyFilter.UnusedKey}2", 1);
            await Save(dao, "pid", 1);

            for (var round = 0; round < 20; round++)
            {
                var ids = new[] { "none", "none-1", "none-2", "none-3", "none-4", "pid", $"{KeyFilter.UnusedKey}1" };
                Assert.Equal(
                    [null, null, null, null, null, "pid@1", $"{KeyFilter.UnusedKey}1@1"],
                    await Task.WhenAll(ids.Select(id => Read(dao, id))).WaitAsync(Deadline));
                Assert.Equal(new string?[5], await Task.WhenAll(ids.Take(5).Select(id => Read(dao, id))).WaitAsync(Deadline));
            }
        }

        [Fact(DisplayName = "Batched readers should get the same snapshots as separate readers for ids the database compares loosely")]
        public async Task LooselyComparedIds()
        {
            using var batched = await CreateDao();
            using var separate = await CreateDao(batching: false);
            await Save(separate, "Upper", 1);
            await Save(separate, "José", 1);
            await Save(separate, "both", 1);
            await Save(separate, "BOTH", 2);

            var ids = new[] { "upper", "UPPER", "Upper", "both", "BOTH", "Both", "Upper ", "none", "José", "Jose" };
            var expected = new string?[ids.Length];
            for (var i = 0; i < ids.Length; i++)
                expected[i] = await Read(separate, ids[i]);

            for (var round = 0; round < 20; round++)
                Assert.Equal(expected, await Task.WhenAll(ids.Select(id => Read(batched, id))).WaitAsync(Deadline));
        }

        [Fact(DisplayName = "Batched readers should find ids that only the collation of the database considers equal")]
        public async Task DatabaseCollation()
        {
            if (TurkishCollationSql is null)
                return;

            await using (var connection = new DataConnection(new DataOptions().UseConnectionString(_container.ProviderName, _container.ConnectionString + ";Pooling=false")))
                await connection.ExecuteAsync(TurkishCollationSql);
            using var batched = await CreateDao();
            using var separate = await CreateDao(batching: false);
            await Save(separate, "I", 1);

            // The Turkish dotless i is the lower case of I, which no culture independent comparison knows.
            // With 4 readers and 2 read slots, the last two usually share a batch.
            var ids = new[] { "none", "other", "I", "\u0131" };
            Assert.Equal("I@1", await Read(separate, "\u0131"));
            for (var round = 0; round < 20; round++)
                Assert.Equal([null, null, "I@1", "I@1"], await Task.WhenAll(ids.Select(id => Read(batched, id))).WaitAsync(Deadline));
        }

        [Fact(DisplayName = "Readers of the same id should not share a mutable snapshot")]
        public async Task SameId()
        {
            using var dao = await CreateDao();
            await dao.SaveAsync(new SnapshotMetadata("pid", 1, DateTime.UtcNow), new byte[] { 1, 2, 3 }, CancellationToken.None);

            var snapshots = await Task.WhenAll(
                    Enumerable.Range(0, 50).Select(_ => dao.LatestSnapshotAsync("pid", CancellationToken.None)))
                .WaitAsync(Deadline);

            // Akka's serializer for byte arrays returns the array it is given.
            Assert.Equal(50, snapshots.Select(s => s.Value.Snapshot).Distinct(ReferenceEqualityComparer.Instance).Count());
            Assert.All(snapshots, s => Assert.Equal(new byte[] { 1, 2, 3 }, s.Value.Snapshot));
        }

        [Fact(DisplayName = "A snapshot that can not be deserialized should only fail its own reader")]
        public async Task BrokenSnapshot()
        {
            using var dao = await CreateDao();
            foreach (var i in Enumerable.Range(0, 50))
                await Save(dao, $"pid-{i}", 1);
            await using (var connection = CreateFactory().GetConnection())
            {
                if (connection.UseDateTime)
                    await connection.GetTable<DateTimeSnapshotRow>().Where(r => r.PersistenceId == "pid-7").Set(r => r.SerializerId, 987654).UpdateAsync();
                else
                    await connection.GetTable<LongSnapshotRow>().Where(r => r.PersistenceId == "pid-7").Set(r => r.SerializerId, 987654).UpdateAsync();
            }

            var reads = Enumerable.Range(0, 50).Select(i => dao.LatestSnapshotAsync($"pid-{i}", CancellationToken.None)).ToArray();

            for (var i = 0; i < reads.Length; i++)
            {
                if (i == 7)
                    await Assert.ThrowsAnyAsync<Exception>(() => reads[i].WaitAsync(Deadline));
                else
                    Assert.Equal($"pid-{i}@1", (await reads[i].WaitAsync(Deadline)).Value.Snapshot);
            }
        }

        private static async Task<string?> Read(ByteArraySnapshotDao dao, string persistenceId)
        {
            var snapshot = await dao.LatestSnapshotAsync(persistenceId, CancellationToken.None);
            return snapshot.HasValue ? (string)snapshot.Value.Snapshot : null;
        }

        private static Task Save(ByteArraySnapshotDao dao, string persistenceId, long sequenceNr)
            => dao.SaveAsync(
                new SnapshotMetadata(persistenceId, sequenceNr, DateTime.UtcNow),
                $"{persistenceId}@{sequenceNr}",
                CancellationToken.None);

        private async Task<ByteArraySnapshotDao> CreateDao(IInterceptor? interceptor = null, bool batching = true)
        {
            var config = Config(batching);
            var dao = new ByteArraySnapshotDao(
                CreateFactory(interceptor),
                config,
                Sys.Serialization,
                ActorMaterializer.Create(Sys),
                Logging.GetLogger(Sys, this));
            await dao.InitializeTables();
            return dao;
        }

        private AkkaPersistenceDataConnectionFactory CreateFactory(IInterceptor? interceptor = null)
        {
            var options = new DataOptions().UseConnectionString(_container.ProviderName, _container.ConnectionString);
            if (interceptor is not null)
                options = options.UseInterceptor(interceptor);
            return new AkkaPersistenceDataConnectionFactory(Config(true).WithDataOptions(options));
        }

        private SnapshotConfig Config(bool batching)
            => new(
                ConfigurationFactory.ParseString(
                        $$"""
                          connection-string = "{{_container.ConnectionString}}"
                          provider-name = "{{_container.ProviderName}}"
                          latest-snapshot-batching {
                              enabled = {{(batching ? "on" : "off")}}
                              parallelism = {{Parallelism}}
                          }
                          """)
                    .WithFallback(SqlPersistence.DefaultSnapshotConfiguration));

        private sealed class StatementRecorder : CommandInterceptor
        {
            private readonly ConcurrentQueue<string> _texts = new();

            public int Count => _texts.Count;
            public string[] Texts => _texts.ToArray();
            public void Clear() => _texts.Clear();

            public override DbCommand CommandInitialized(CommandEventData eventData, DbCommand command)
            {
                _texts.Enqueue(command.CommandText);
                return command;
            }
        }
    }
}
