// -----------------------------------------------------------------------
//  <copyright file="SqliteAdvancedAccessSpec.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

#pragma warning disable AKSQL001 // The escape hatch is what is being tested

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Akka.Persistence.Query;
using Akka.Persistence.Sql.Config;
using Akka.Persistence.Sql.Db;
using Akka.Persistence.Sql.Journal.Types;
using Akka.Persistence.Sql.Query;
using Akka.Persistence.Sql.Tests.Common.Containers;
using Akka.Persistence.Sql.Tests.Sqlite;
using FluentAssertions;
using FluentAssertions.Extensions;
using LinqToDB;
using LinqToDB.Async;
using LinqToDB.Data;
using Xunit;

namespace Akka.Persistence.Sql.Tests.Query.Sqlite
{
    [Collection(nameof(SqlitePersistenceSpec))]
    public class SqliteTagTableAdvancedAccessSpec : SqliteAdvancedAccessSpecBase
    {
        public SqliteTagTableAdvancedAccessSpec(ITestOutputHelper output, SqliteContainer fixture)
            : base(TagMode.TagTable, output, fixture) { }

        [Fact]
        public async Task Journal_and_tags_can_be_joined_in_a_custom_query()
        {
            await PersistAsync("a green apple", "plain", "a black car", "a blue car");
            var max = await AwaitMaxOrderingAsync(4);

            var payloads = await ReadJournal.Advanced.QueryAsync(
                async (connection, token) =>
                {
                    var advanced = connection.Advanced;
                    var rows = await advanced.Journal
                        .Where(
                            r => r.Ordering <= max && !r.Deleted &&
                                 advanced.Tags.Any(t => t.OrderingId == r.Ordering && t.TagValue.StartsWith("bl")))
                        .OrderBy(r => r.Ordering)
                        .ToListAsync(token);
                    return rows.SelectMany(ReadJournal.Advanced.ToEnvelopes).Select(e => e.Event).ToList();
                });

            payloads.Should().Equal("a black car", "a blue car");
        }
    }

    [Collection(nameof(SqlitePersistenceSpec))]
    public class SqliteCsvAdvancedAccessSpec : SqliteAdvancedAccessSpecBase
    {
        public SqliteCsvAdvancedAccessSpec(ITestOutputHelper output, SqliteContainer fixture)
            : base(TagMode.Csv, output, fixture) { }

        [Fact]
        public async Task Tags_throws_instead_of_querying_a_table_that_is_not_mapped()
        {
            var act = () => ReadJournal.Advanced.QueryAsync((c, _) => Task.FromResult(c.Advanced.Tags));

            (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*JournalTagRow*Csv*");
        }

        [Fact]
        public async Task ToEnvelopes_reads_tags_from_the_journal_row()
        {
            await PersistAsync("a green apple");

            var row = await SingleRowAsync();

            ReadJournal.Advanced.ToEnvelopes(row).Single().Tags.Should().BeEquivalentTo("green", "apple");
        }
    }

    public abstract class SqliteAdvancedAccessSpecBase : Akka.TestKit.Xunit.TestKit
    {
        private readonly SqliteContainer _fixture;

        protected SqliteAdvancedAccessSpecBase(TagMode tagMode, ITestOutputHelper output, SqliteContainer fixture)
            : base(CreateConfig(tagMode, fixture), output: output)
        {
            _fixture = fixture;
            ReadJournal = Sys.ReadJournalFor<SqlReadJournal>(SqlReadJournal.Identifier);
        }

        protected SqlReadJournal ReadJournal { get; }

        [Fact]
        public async Task ToEnvelopes_applies_event_adapters_and_keeps_row_metadata()
        {
            await PersistAsync("duplicated");

            var row = await SingleRowAsync();
            var envelopes = ReadJournal.Advanced.ToEnvelopes(row);

            envelopes.Select(e => e.Event).Should().Equal("duplicated-1", "duplicated-2");
            envelopes.Should().OnlyContain(
                e => e.PersistenceId == "p-1" && e.SequenceNr == 1 && ((Sequence)e.Offset).Value == row.Ordering);
        }

        [Fact]
        public async Task GetMaxOrderingId_catches_up_with_the_journal()
        {
            await PersistAsync("one", "two", "three");

            (await AwaitMaxOrderingAsync(3)).Should().Be(3);
        }

        [Fact]
        public async Task Query_commits_when_it_completes_and_rolls_back_when_it_throws()
        {
            await PersistAsync("one", "two");

            var failing = () => ReadJournal.Advanced.QueryAsync<int>(
                async (connection, token) =>
                {
                    await connection.Advanced.Journal.DeleteAsync(token);
                    throw new InvalidOperationException("boom");
                });
            await failing.Should().ThrowAsync<InvalidOperationException>().WithMessage("boom");
            (await CountAsync()).Should().Be(2);

            await ReadJournal.Advanced.QueryAsync(
                (connection, token) => connection.Advanced.Journal.DeleteAsync(r => r.SequenceNumber == 1, token));
            (await CountAsync()).Should().Be(1);
        }

        [Fact]
        public async Task Query_waits_for_a_max_concurrent_queries_slot()
        {
            var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondStarted = false;

            var first = ReadJournal.Advanced.QueryAsync(
                async (_, _) =>
                {
                    firstStarted.SetResult();
                    await releaseFirst.Task;
                    return 1;
                });
            await firstStarted.Task.WaitAsync(10.Seconds());

            var second = ReadJournal.Advanced.QueryAsync(
                (_, _) =>
                {
                    Volatile.Write(ref secondStarted, true);
                    return Task.FromResult(2);
                });

            await Task.Delay(300);
            Volatile.Read(ref secondStarted).Should().BeFalse();

            releaseFirst.SetResult();
            (await first).Should().Be(1);
            (await second.WaitAsync(10.Seconds())).Should().Be(2);
        }

        [Fact]
        public async Task Connection_supports_recursive_ctes_and_raw_sql()
        {
            await PersistAsync("one", "two");

            var (numbers, rawCount) = await ReadJournal.Advanced.QueryAsync(
                async (connection, token) =>
                {
                    var advanced = connection.Advanced;
                    var db = advanced.Connection;
                    var cte = db.GetCte<Number>(
                        self => db.SelectQuery(() => new Number { Value = 1 })
                            .Concat(self.Where(n => n.Value < 3).Select(n => new Number { Value = n.Value + 1 })));

                    return (
                        await cte.Select(n => n.Value).ToListAsync(token),
                        await db.ExecuteAsync<long>($"SELECT COUNT(*) FROM {advanced.Journal.TableName}", token));
                });

            numbers.Should().BeEquivalentTo(new[] { 1, 2, 3 });
            rawCount.Should().Be(2);
        }

        [Fact]
        public void Journal_is_mapped_on_cloned_connections_but_not_on_snapshot_connections()
        {
            var journalFactory = new AkkaPersistenceDataConnectionFactory(
                new ReadJournalConfig(Sys.Settings.Config.GetConfig(SqlReadJournal.Identifier)));
            using var connection = journalFactory.GetConnection();
            using var clone = connection.Clone();
            clone.Advanced.Journal.TableName.Should().Be(connection.Advanced.Journal.TableName).And.Be("journal");

            var snapshotFactory = new AkkaPersistenceDataConnectionFactory(
                new SnapshotConfig(
                    ConfigurationFactory.ParseString(
                        $"provider-name = \"{_fixture.ProviderName}\", connection-string = \"{_fixture.ConnectionString}\"")
                    .WithFallback(SqlPersistence.DefaultSnapshotConfiguration)));
            using var snapshot = snapshotFactory.GetConnection();
            snapshot.Invoking(c => c.Advanced.Journal).Should().Throw<InvalidOperationException>();
        }

        protected async Task PersistAsync(params string[] events)
        {
            var probe = CreateTestProbe();
            Persistence.Instance.Apply(Sys).JournalFor(null).Tell(
                new WriteMessages(
                    events.Select(
                        (e, i) => new AtomicWrite(new Persistent(e, i + 1, "p-1", sender: ActorRefs.NoSender))),
                    probe.Ref,
                    1));
            await probe.ExpectMsgAsync<WriteMessagesSuccessful>();
        }

        protected async Task<long> AwaitMaxOrderingAsync(long expected)
        {
            long max = 0;
            await AwaitAssertAsync(
                async () => (max = await ReadJournal.Advanced.GetMaxOrderingIdAsync()).Should().Be(expected),
                10.Seconds());
            return max;
        }

        protected Task<JournalRow> SingleRowAsync()
            => ReadJournal.Advanced.QueryAsync((c, token) => c.Advanced.Journal.SingleAsync(token));

        private Task<int> CountAsync()
            => ReadJournal.Advanced.QueryAsync((c, token) => c.Advanced.Journal.CountAsync(token));

        private static Configuration.Config CreateConfig(TagMode tagMode, SqliteContainer fixture)
        {
            if (!fixture.InitializeDbAsync().Wait(10.Seconds()))
                throw new Exception("Failed to clean up database in 10 seconds");

            return ConfigurationFactory.ParseString(
                    $$"""
                      akka.persistence.journal.plugin = "akka.persistence.journal.sql"
                      akka.persistence.journal.sql {
                          event-adapters.color-tagger = "Akka.Persistence.Sql.Tests.ColorFruitTagger, Akka.Persistence.Sql.Tests"
                          event-adapter-bindings."System.String" = color-tagger
                          provider-name = "{{fixture.ProviderName}}"
                          connection-string = "{{fixture.ConnectionString}}"
                          tag-write-mode = "{{tagMode}}"
                      }
                      akka.persistence.query.journal.sql {
                          provider-name = "{{fixture.ProviderName}}"
                          connection-string = "{{fixture.ConnectionString}}"
                          tag-read-mode = "{{tagMode}}"
                          max-concurrent-queries = 1
                          journal-sequence-retrieval.query-delay = 100ms
                      }
                      """)
                .WithFallback(SqlPersistence.DefaultConfiguration);
        }

        private sealed class Number
        {
            public int Value { get; set; }
        }
    }
}
