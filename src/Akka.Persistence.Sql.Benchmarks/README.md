# Akka.Persistence.Sql Tag Query Benchmark

This benchmark uses BenchmarkDotNet to benchmark the performance of `CurrentEventsByTag` query using `Csv` and `TagTable` mode.

How to run this benchmark:
1. You have to have docker installed on your machine.
2. Go to the project directory.
3. Generate the test database by running: `dotnet run -c Release -- generate`
4. Run the benchmark by running `dotnet run -c Release`

# Snapshot Load Benchmark

Measures how long it takes until 1, 16, 50 or 256 readers that start at the same time have each loaded the latest snapshot of a different persistence id, with `latest-snapshot-batching` off (`Separate`) and on (`Batched`). It also reports how many database connections each of them opened.

```
dotnet run -c Release -- snapshot-load [databases] [options]
```

`databases` are any of `sqlite`, `postgresql`, `sqlserver` and `mysql`, separated by spaces. Without one, all of them run. Every database except SQLite is started in a Docker container and removed afterwards.

| Option | Default | |
|:--|--:|:--|
| `--quick` | off | Fewer and shorter iterations. Used in CI, too noisy to compare small differences |
| `--payload-bytes n` | 2000 | Size of a snapshot |
| `--persistence-ids n` | 1000 | Number of persistence ids, each with 3 snapshots |
| `--parallelism n` | `auto` | `latest-snapshot-batching.parallelism`. `auto` is 1 for SQLite and 8 for the others. A number also applies to SQLite |
| `--artifacts dir` | `BenchmarkDotNet.Artifacts` | Where to write the results |

To use a running server instead of a container, set `AKKA_PERSISTENCE_SQL_BENCH_POSTGRESQL` (or `_SQLSERVER`, `_MYSQL`, `_SQLITE`) to its connection string. The database has to exist, and the server has to allow more than 100 connections. The benchmark drops and creates the table `snapshot_load_benchmark` in it.
