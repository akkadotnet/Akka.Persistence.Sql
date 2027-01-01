// -----------------------------------------------------------------------
//  <copyright file="LatestSnapshotKeyTableSpecBase.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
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
using Akka.Streams;
using LinqToDB;
using LinqToDB.Data;
using LinqToDB.Interceptors;
using Xunit;

namespace Akka.Persistence.Sql.Tests
{
    /// <summary>
    ///     Checks batched reads of the latest snapshots on databases that get all ids in one parameter. The table has
    ///     custom names, and a collation that is not the default of the database.
    /// </summary>
    public abstract class LatestSnapshotKeyTableSpecBase : Akka.TestKit.Xunit.TestKit
    {
        private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);
        private readonly ITestContainer _container;
        private bool _tableCreated;

        protected LatestSnapshotKeyTableSpecBase(ITestOutputHelper output, ITestContainer container)
            : base(SqlPersistence.DefaultConfiguration, output: output)
        {
            _container = container;
            if (!container.InitializeDbAsync().Wait(TimeSpan.FromSeconds(10)))
                throw new Exception("Failed to clean up database in 10 seconds");
        }

        /// <summary>
        ///     Part of the statement that reads the ids from the parameter.
        /// </summary>
        protected abstract string KeyTableSql { get; }

        /// <summary>
        ///     Creates the table "my snapshots" with a case insensitive "the id".
        /// </summary>
        protected abstract string[] CreateTableSql { get; }

        protected virtual string Parallelism => "2";

        [Fact(DisplayName = "Batches of any size should use the same statement")]
        public async Task SameStatement()
        {
            var statements = new StatementRecorder();
            using var dao = await CreateDao(statements);
            var ids = Enumerable.Range(0, 60).Select(i => $"pid-{i}").ToArray();
            foreach (var id in ids)
            foreach (var sequenceNr in new long[] { 5, 100, 20 })
                await Save(dao, id, sequenceNr);
            statements.Clear();

            for (var readers = 1; readers <= ids.Length; readers++)
            {
                var expected = ids.TakeLast(readers).ToArray();
                Assert.Equal(expected.Select(id => $"{id}@100"), await ReadAll(dao, expected));
            }

            // The other statement is the original one, for a single id.
            var texts = statements.Texts.Where(sql => sql.Contains("my snapshots")).Distinct().ToArray();
            Assert.Equal(2, texts.Length);
            Assert.Single(texts, sql => sql.Contains(KeyTableSql, StringComparison.OrdinalIgnoreCase));
            Assert.All(texts, sql => Assert.DoesNotContain("pid-", sql));
        }

        [Fact(DisplayName = "The collation of the table should decide which ids are equal")]
        public async Task TableCollation()
        {
            using var batched = await CreateDao();
            using var separate = await CreateDao(batching: false);
            await Save(separate, "Upper", 1);
            await Save(separate, "other", 1);

            var ids = new[] { "none", "upper", "UPPER", "Upper", "OTHER", "Uppe" };
            var expected = new[] { null, "Upper@1", "Upper@1", "Upper@1", "other@1", null };
            foreach (var (id, snapshot) in ids.Zip(expected))
                Assert.Equal(snapshot, await Read(separate, id));

            for (var round = 0; round < 20; round++)
                Assert.Equal(expected, await ReadAll(batched, ids));
        }

        [Fact(DisplayName = "Ids with special characters should not be changed or cut off")]
        public async Task SpecialCharacters()
        {
            using var batched = await CreateDao();
            using var separate = await CreateDao(batching: false);
            string[] saved = ["a", "quote\"'", "back\\slash\\u0041", "<&+>", "\u00e9\ud83d\ude00", "tab\t", new string('x', 255)];
            foreach (var id in saved)
                await Save(separate, id, 1);

            var ids = saved.Append(new string('x', 256)).Append("").Append("null").ToList();
            // PostgreSQL has no NUL character in strings, and Npgsql refuses invalid ones.
            if (!_container.ProviderName.StartsWith(ProviderName.PostgreSQL))
                ids.AddRange(["a\0", "a\0b", "a\ud800"]);
            var expected = new string?[ids.Count];
            for (var i = 0; i < ids.Count; i++)
                expected[i] = await Read(separate, ids[i]);
            Assert.Equal(saved.Select(id => $"{id}@1"), expected.Take(saved.Length));

            for (var round = 0; round < 20; round++)
                Assert.Equal(expected, await ReadAll(batched, ids.ToArray()));
        }

        [Fact(DisplayName = "Long ids should not be cut off")]
        public async Task LongIds()
        {
            using var batched = await CreateDao();
            using var separate = await CreateDao(batching: false);
            await Save(separate, "a", 1);

            // Without the end it would be equal to "a" on SQL Server, which ignores trailing spaces.
            var longId = "a" + new string(' ', 3999) + "b";
            Assert.Null(await Read(separate, longId));
            for (var round = 0; round < 20; round++)
            {
                Assert.Equal(
                    [null, null, "a@1", null, null, null],
                    await ReadAll(batched, ["none-1", "none-2", "a", longId, longId + "c", longId + "d"]));
            }
        }

        protected async Task Execute(params string[] statements)
        {
            await using var connection = new DataConnection(new DataOptions().UseConnectionString(_container.ProviderName, _container.ConnectionString));
            foreach (var sql in statements)
                await connection.ExecuteAsync(sql);
        }

        protected static async Task<string?> Read(ByteArraySnapshotDao dao, string persistenceId)
        {
            var snapshot = await dao.LatestSnapshotAsync(persistenceId, CancellationToken.None);
            return snapshot.HasValue ? (string)snapshot.Value.Snapshot : null;
        }

        protected static Task<string?[]> ReadAll(ByteArraySnapshotDao dao, string[] persistenceIds)
            => Task.WhenAll(persistenceIds.Select(id => Read(dao, id))).WaitAsync(Deadline);

        protected static Task Save(ByteArraySnapshotDao dao, string persistenceId, long sequenceNr)
            => dao.SaveAsync(
                new SnapshotMetadata(persistenceId, sequenceNr, DateTime.UtcNow),
                $"{persistenceId}@{sequenceNr}",
                CancellationToken.None);

        protected async Task<ByteArraySnapshotDao> CreateDao(IInterceptor? interceptor = null, bool batching = true)
        {
            // Not created by the plugin, which can not set a collation.
            if (!_tableCreated)
                await Execute(CreateTableSql);
            _tableCreated = true;

            var config = new SnapshotConfig(
                ConfigurationFactory.ParseString(
                        $$"""
                          connection-string = "{{_container.ConnectionString}}"
                          provider-name = "{{_container.ProviderName}}"
                          latest-snapshot-batching {
                              enabled = {{(batching ? "on" : "off")}}
                              parallelism = {{Parallelism}}
                          }
                          default.snapshot {
                              table-name = "my snapshots"
                              columns {
                                  persistence-id = "the id"
                                  sequence-number = "the number"
                              }
                          }
                          """)
                    .WithFallback(SqlPersistence.DefaultSnapshotConfiguration));
            var options = new DataOptions().UseConnectionString(_container.ProviderName, _container.ConnectionString);
            if (interceptor is not null)
                options = options.UseInterceptor(interceptor);

            return new ByteArraySnapshotDao(
                new AkkaPersistenceDataConnectionFactory(config.WithDataOptions(options)),
                config,
                Sys.Serialization,
                ActorMaterializer.Create(Sys),
                Logging.GetLogger(Sys, this));
        }

        protected sealed class StatementRecorder : CommandInterceptor
        {
            private readonly ConcurrentQueue<string> _texts = new();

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
