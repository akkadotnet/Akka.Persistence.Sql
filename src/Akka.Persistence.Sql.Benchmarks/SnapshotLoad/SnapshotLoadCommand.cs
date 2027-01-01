// -----------------------------------------------------------------------
//  <copyright file="SnapshotLoadCommand.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Environments;
using BenchmarkDotNet.Exporters;
using BenchmarkDotNet.Exporters.Json;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Running;
using Perfolizer.Horology;

namespace Akka.Persistence.Sql.Benchmarks.SnapshotLoad
{
    /// <summary>
    ///     Settings shared with the benchmark processes through environment variables.
    /// </summary>
    internal static class SnapshotLoadSettings
    {
        public static string[] Databases
        {
            get => Get("DATABASES", "sqlite").Split(',');
            set => Set("DATABASES", string.Join(',', value));
        }

        public static int PersistenceIds
        {
            get => int.Parse(Get("PERSISTENCE_IDS", "1000"));
            set => Set("PERSISTENCE_IDS", value.ToString());
        }

        public static int PayloadBytes
        {
            get => int.Parse(Get("PAYLOAD_BYTES", "2000"));
            set => Set("PAYLOAD_BYTES", value.ToString());
        }

        public static string Parallelism
        {
            get => Get("PARALLELISM", "auto");
            set => Set("PARALLELISM", value);
        }

        public static string ConnectionsFile
        {
            get => Get("CONNECTIONS_FILE", "connections.md");
            set => Set("CONNECTIONS_FILE", value);
        }

        private static string Get(string name, string defaultValue)
            => Environment.GetEnvironmentVariable("AKKA_PERSISTENCE_SQL_BENCH_" + name) ?? defaultValue;

        private static void Set(string name, string value)
            => Environment.SetEnvironmentVariable("AKKA_PERSISTENCE_SQL_BENCH_" + name, value);
    }

    /// <summary>
    ///     <c>snapshot-load [databases...] [--quick] [--payload-bytes n] [--persistence-ids n] [--parallelism n] [--artifacts dir]</c>
    /// </summary>
    internal static class SnapshotLoadCommand
    {
        public static async Task<int> RunAsync(string[] args)
        {
            var databases = new List<BenchmarkDatabase>();
            var quick = false;
            var artifacts = Path.GetFullPath("BenchmarkDotNet.Artifacts");
            for (var i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--quick":
                        quick = true;
                        break;
                    case "--payload-bytes":
                        SnapshotLoadSettings.PayloadBytes = int.Parse(args[++i]);
                        break;
                    case "--persistence-ids":
                        SnapshotLoadSettings.PersistenceIds = int.Parse(args[++i]);
                        break;
                    case "--parallelism":
                        SnapshotLoadSettings.Parallelism = args[++i];
                        break;
                    case "--artifacts":
                        artifacts = Path.GetFullPath(args[++i]);
                        break;
                    default:
                        databases.Add(BenchmarkDatabase.Get(args[i]));
                        break;
                }
            }

            if (databases.Count == 0)
                databases.AddRange(BenchmarkDatabase.All);

            Directory.CreateDirectory(artifacts);
            SnapshotLoadSettings.Databases = databases.Select(db => db.Name).ToArray();
            SnapshotLoadSettings.ConnectionsFile = Path.Combine(artifacts, "snapshot-load-connections.md");
            await File.WriteAllLinesAsync(
                SnapshotLoadSettings.ConnectionsFile,
                ["| Database | Readers | Method | Connections |", "|---|---:|---|---:|"]);

            var started = new List<IAsyncDisposable>();
            var seeded = new List<BenchmarkDatabase>();
            try
            {
                foreach (var database in databases)
                {
                    if (await database.StartAsync() is { } disposable)
                        started.Add(disposable);

                    seeded.Add(database);
                    await database.DropTableAsync(SnapshotLoadStore.TableName);
                    await using var store = new SnapshotLoadStore(database, batching: false);
                    await store.SeedAsync();
                }

                BenchmarkDatabase.ClearPools();
                var summary = BenchmarkRunner.Run<SnapshotLoadBenchmark>(CreateConfig(quick, artifacts));

                Console.WriteLine();
                Console.WriteLine(await File.ReadAllTextAsync(SnapshotLoadSettings.ConnectionsFile));
                return summary.HasCriticalValidationErrors || summary.Reports.Length == 0 || summary.Reports.Any(r => !r.Success) ? 1 : 0;
            }
            finally
            {
                foreach (var database in seeded)
                    await CleanUpAsync(async () => await database.DropTableAsync(SnapshotLoadStore.TableName));
                BenchmarkDatabase.ClearPools();
                foreach (var disposable in started)
                    await CleanUpAsync(async () => await disposable.DisposeAsync());
            }
        }

        /// <summary>
        ///     A failure must not keep the other containers running, or hide the exception that ended the benchmark.
        /// </summary>
        private static async Task CleanUpAsync(Func<Task> cleanUp)
        {
            try
            {
                await cleanUp();
            }
            catch (Exception e)
            {
                await Console.Error.WriteLineAsync($"Failed to clean up: {e}");
            }
        }

        private static IConfig CreateConfig(bool quick, string artifacts)
        {
            // Quick: enough to notice a regression in CI, not to compare small differences.
            var job = quick
                ? Job.Default.WithId("Quick").WithWarmupCount(2).WithIterationCount(5).WithIterationTime(TimeInterval.FromMilliseconds(200))
                : Job.Default.WithId("Full").WithWarmupCount(5).WithIterationCount(20).WithIterationTime(TimeInterval.FromMilliseconds(500));

            return DefaultConfig.Instance
                .AddJob(job.WithGcServer(true))
                .AddExporter(MarkdownExporter.GitHub, JsonExporter.Brief)
                .WithArtifactsPath(artifacts);
        }
    }
}
