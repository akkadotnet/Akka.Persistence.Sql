// -----------------------------------------------------------------------
//  <copyright file="SnapshotLoadBenchmark.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using BenchmarkDotNet.Attributes;

namespace Akka.Persistence.Sql.Benchmarks.SnapshotLoad
{
    /// <summary>
    ///     Time until all of a number of readers, started at the same time, have loaded the latest snapshot of a
    ///     different persistence id through the snapshot store.
    /// </summary>
    public class SnapshotLoadBenchmark
    {
        private SnapshotLoadStore? _store;
        private int _next;

        public static IEnumerable<string> Databases => SnapshotLoadSettings.Databases;

        [ParamsSource(nameof(Databases))]
        public string Database { get; set; } = null!;

        // 50 is the default of akka.persistence.max-concurrent-recoveries,
        // 256 is more than the default connection pool size of 100.
        [Params(1, 16, 50, 256)]
        public int Readers { get; set; }

        [GlobalSetup(Target = nameof(Separate))]
        public void SetupSeparate() => Setup(batching: false);

        [GlobalSetup(Target = nameof(Batched))]
        public void SetupBatched() => Setup(batching: true);

        [Benchmark(Baseline = true)]
        public Task Separate() => LoadAsync();

        [Benchmark]
        public Task Batched() => LoadAsync();

        [GlobalCleanup]
        public async Task Cleanup()
        {
            var connections = await BenchmarkDatabase.Get(Database).CountConnectionsAsync();
            await _store!.DisposeAsync();
            if (connections is not null)
            {
                await File.AppendAllLinesAsync(
                    SnapshotLoadSettings.ConnectionsFile,
                    [$"| {Database} | {Readers} | {_store.Name} | {connections} |"]);
            }
        }

        private void Setup(bool batching)
        {
            BenchmarkDatabase.ClearPools();
            _store = new SnapshotLoadStore(BenchmarkDatabase.Get(Database), batching);
        }

        private async Task LoadAsync()
        {
            var loads = new Task[Readers];
            for (var i = 0; i < loads.Length; i++)
            {
                loads[i] = _store!.LoadAsync(_next);
                _next = (_next + 1) % SnapshotLoadSettings.PersistenceIds;
            }

            await Task.WhenAll(loads);
        }
    }

    internal sealed class SnapshotLoadStore : IAsyncDisposable
    {
        public const string TableName = "snapshot_load_benchmark";
        private const int SnapshotsPerId = 3;

        private readonly ActorSystem _system;
        private readonly IActorRef _snapshotStore;

        public SnapshotLoadStore(BenchmarkDatabase database, bool batching)
        {
            Name = batching ? "Batched" : "Separate";
            _system = ActorSystem.Create(
                "snapshot-load",
                ConfigurationFactory.ParseString(
                    $$"""
                      akka.loglevel = WARNING
                      akka.persistence.snapshot-store {
                          plugin = "akka.persistence.snapshot-store.sql"
                          sql {
                              connection-string = "{{database.ConnectionString.Replace("\\", "\\\\").Replace("\"", "\\\"")}}"
                              provider-name = "{{database.Provider}}"
                              default.snapshot.table-name = "{{TableName}}"
                              latest-snapshot-batching.enabled = {{(batching ? "on" : "off")}}
                              latest-snapshot-batching.parallelism = {{SnapshotLoadSettings.Parallelism}}
                          }
                      }
                      """)
                    .WithFallback(SqlPersistence.DefaultConfiguration));
            _snapshotStore = Persistence.Instance.Apply(_system).SnapshotStoreFor(null);
        }

        public string Name { get; }

        public async Task LoadAsync(int id)
        {
            var result = await _snapshotStore.Ask<LoadSnapshotResult>(
                new LoadSnapshot(PersistenceId(id), SnapshotSelectionCriteria.Latest, long.MaxValue),
                TimeSpan.FromSeconds(60));
            if (result.Snapshot?.Metadata.SequenceNr != SnapshotsPerId)
                throw new InvalidOperationException($"Did not load the latest snapshot of {PersistenceId(id)}");
        }

        public async Task SeedAsync()
        {
            var payload = new byte[SnapshotLoadSettings.PayloadBytes];
            new Random(434).NextBytes(payload);
            var snapshots =
                from id in Enumerable.Range(0, SnapshotLoadSettings.PersistenceIds)
                from sequenceNr in Enumerable.Range(1, SnapshotsPerId)
                select new SnapshotMetadata(PersistenceId(id), sequenceNr, DateTime.UtcNow);
            await Parallel.ForEachAsync(
                snapshots,
                new ParallelOptions { MaxDegreeOfParallelism = 8 },
                async (metadata, _) =>
                    await _snapshotStore.Ask<SaveSnapshotSuccess>(new SaveSnapshot(metadata, payload), TimeSpan.FromSeconds(60)));
        }

        public async ValueTask DisposeAsync()
            => await _system.Terminate();

        private static string PersistenceId(int id) => $"snapshot-load-{id:D6}";
    }
}
