// -----------------------------------------------------------------------
//  <copyright file="SqlEndToEndSpec.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Actor.Setup;
using Akka.Event;
using Akka.Persistence.Query;
using Akka.Persistence.Sql.Query;
using Akka.Persistence.Sql.Tests.Common.Containers;
using Akka.Streams;
using Akka.Streams.TestKit;
using Akka.TestKit;
using Akka.TestKit.Xunit;
using Akka.TestKit.Xunit.Internals;
using LanguageExt.UnitsOfMeasure;
using Xunit;

#nullable enable
namespace Akka.Persistence.Sql.Tests
{
    public abstract class SqlEndToEndSpecBase<TContainer> : 
        TestKitBase,
        IClassFixture<TContainer>,
        IAsyncLifetime 
        where TContainer: class, ITestContainer
    {
        private static string Config(ITestContainer fixture) => 
$$"""
akka.persistence {
    journal {
        plugin = "akka.persistence.journal.sql"
        sql {
            class = "Akka.Persistence.Sql.Journal.SqlWriteJournal, Akka.Persistence.Sql"
            connection-string = "{{fixture.ConnectionString}}"
            provider-name = "{{fixture.ProviderName}}"
        }
    }
    query.journal.sql {
        class = "Akka.Persistence.Sql.Query.SqlReadJournalProvider, Akka.Persistence.Sql"
        connection-string = "{{fixture.ConnectionString}}"
        provider-name = "{{fixture.ProviderName}}"
    }
    snapshot-store {
        plugin = "akka.persistence.snapshot-store.sql"
        sql {
            class = "Akka.Persistence.Sql.Snapshot.SqlSnapshotStore, Akka.Persistence.Sql"
            connection-string = "{{fixture.ConnectionString}}"
            provider-name = "{{fixture.ProviderName}}"
        }
    }
}
akka.actor.serialization-bindings."{{typeof(List<int>).AssemblyQualifiedName}}" = json
akka.test.single-expect-default = 10s
""";

        private const string GetAll = "getAll";
        private const string Ack = "ACK";
        private const string SnapshotAck = "SnapACK";
        private const string PId = "ac1";

        private readonly ITestOutputHelper? _output;
        private readonly TContainer _fixture;
        private IActorRef? _persistenceActor;

        public SqlEndToEndSpecBase(ITestOutputHelper? output, TContainer fixture) : base(new XunitAssertions(), null, "SqlEndToEndSpec")
        {
            _fixture = fixture;
            _output = output;
        }

        public async ValueTask InitializeAsync()
        {
            await _fixture.InitializeAsync();
            
            var setup = ActorSystemSetup.Create(BootstrapSetup.Create().WithConfig(Config(_fixture)));
            base.InitializeTest(null, setup, "SqlEndToEndSpec", null);
            InitializeLogger(Sys);
            
            _persistenceActor = Sys.ActorOf(Props.Create(() => new MyPersistenceActor(PId)), "persistence-actor-1");
        }

        public async ValueTask DisposeAsync()
        {
            // Properly shut down the actor system to ensure all streams, actors, and materializers
            // are terminated before the SQLite in-memory database connection is closed.
            // Without this, there's a race condition where:
            // 1. xUnit disposes SqliteContainer, closing the in-memory database
            // 2. Actor system continues running, streams try to query
            // 3. "no such table" or "Materializer has been shut down" errors occur
            await Sys.Terminate();
        }

        /// <summary>
        /// Initializes a new <see cref="TestOutputLogger"/> used to log messages.
        /// </summary>
        /// <param name="system">The actor system used to attach the logger</param>
        private void InitializeLogger(ActorSystem system)
        {
            if (_output is null)
                return;

            var extSystem = (ExtendedActorSystem)system;
            var logger = extSystem.SystemActorOf(Props.Create(() => new TestOutputLogger(_output)), "log-test");
            logger.Ask<LoggerInitialized>(new InitializeLogger(system.EventStream), TimeSpan.FromSeconds(3))
                .ConfigureAwait(false).GetAwaiter().GetResult();
        }
        
        protected override void InitializeTest(ActorSystem system, ActorSystemSetup config, string actorSystemName, string testActorName)
        {
            // no-op, call after database are set up
        }

        [Fact]
        public async Task Should_Start_ActorSystem_wth_Sql_Persistence()
        {
            var timeout = TimeSpan.FromSeconds(3);

            // act
            _persistenceActor.Tell(1);
            ExpectMsg<string>(Ack);
            _persistenceActor.Tell(2);
            ExpectMsg<string>(Ack);
            ExpectMsg<string>(SnapshotAck);
            var snapshot = await _persistenceActor.Ask<int[]>(GetAll, timeout);

            // assert
            Assert.Equivalent(new[] { 1, 2 }, snapshot, strict: true);

            // kill + recreate actor with same PersistentId
            await _persistenceActor.GracefulStop(timeout);
            var myPersistentActor2 = Sys.ActorOf(Props.Create(() => new MyPersistenceActor(PId)), "persistence-actor-2");

            var snapshot2 = await myPersistentActor2.Ask<int[]>(GetAll, timeout);
            Assert.Equivalent(new[] { 1, 2 }, snapshot2, strict: true);

            // validate configs
            var config = Sys.Settings.Config;
            Assert.Equal("akka.persistence.journal.sql", config.GetString("akka.persistence.journal.plugin"));
            Assert.Equal("akka.persistence.snapshot-store.sql", config.GetString("akka.persistence.snapshot-store.plugin"));

            // validate that query is working
            var readJournal = Sys.ReadJournalFor<SqlReadJournal>("akka.persistence.query.journal.sql");
            var source = readJournal.AllEvents(Offset.NoOffset());
            var probe = source.RunWith(this.SinkProbe<EventEnvelope>(), Sys.Materializer());
            probe.Request(2);
            probe.ExpectNext<EventEnvelope>(p => p.PersistenceId == PId && p.SequenceNr == 1L && p.Event.Equals(1));
            probe.ExpectNext<EventEnvelope>(p => p.PersistenceId == PId && p.SequenceNr == 2L && p.Event.Equals(2));
            await probe.CancelAsync();
        }

        private sealed class MyPersistenceActor : ReceivePersistentActor
        {
            private List<int> _values = new();
            private IActorRef? _sender;

            public MyPersistenceActor(string persistenceId)
            {
                PersistenceId = persistenceId;

                Recover<SnapshotOffer>(
                    offer =>
                    {
                        if (offer.Snapshot is IEnumerable<int> ints)
                            _values = new List<int>(ints);
                    });

                Recover<int>(_values.Add);

                Command<int>( i =>
                {
                    _sender = Sender;
                    Persist(
                        i,
                        _ =>
                        {
                            _values.Add(i);
                            if (LastSequenceNr % 2 == 0)
                                SaveSnapshot(_values);
                            _sender.Tell(Ack);
                        });
                });

                Command<string>(str => str.Equals(GetAll), _ => Sender.Tell(_values.ToArray()));

                Command<SaveSnapshotSuccess>(_ => _sender.Tell(SnapshotAck));
            }

            public override string PersistenceId { get; }
        }
    }
}
