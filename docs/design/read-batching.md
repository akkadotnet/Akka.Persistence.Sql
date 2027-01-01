# Applying read batching to other queries

PR 434 batches one read: the latest snapshot. This document looks at every other read in Akka.Persistence.Sql and recommends which should use the same pattern, which need something else, and in what order.

## Recommendation

1. **Work on `HighestSequenceNr` next, and batch it if that wins the comparison.** Every recovery runs it, right after the snapshot read that PR 434 bounds. Its key and result are both tiny, so batching costs little memory. PostgreSQL, SQL Server and SQLite can reuse `KeyTable` from PR 434, which sends all ids in one parameter; see [the query shape](#query-shape-for-new-batches). Compare it with only moving the read to the thread pool, also with network latency: with 5 ms added, that was faster than batching for a burst of 50 snapshot reads, and on PostgreSQL batching was slower than separate reads. See [the comparison](#where-the-gain-comes-from).
2. **Separately, stop idle tag and all-events streams from querying.** A `<` that can be `<=` in `SqlReadJournal` makes every caught-up stream run a query that cannot return rows. This is not batching, but it is the smallest change here and removes the most queries on an idle system. **Measured: build it**, see [the results](#2-idle-tag-and-all-events-streams).

After those, consider live `EventsByPersistenceId` polling, which can reuse the query from step 1. Do not batch event replay without measurements. A concurrency limit is the simplest way to bound its connections, but it can make replay slower.

### How to read the claims

- **Verified** means read in the code of this branch, or in the decompiled Akka.Persistence 1.6.0-rc.2 that it references. Statements about the read queue, `KeyTable`, `KeyFilter` and the snapshot DAO refer to PR 434 at commit `652ca73`. Paths are relative to `src/Akka.Persistence.Sql`.
- **Probe** means measured once in a design probe on a busy development machine. These are not benchmark results.
- **Benchmark** means measured with the `snapshot-load` benchmark of PR 434. The numbers are in `docs/articles/benchmarks.md` of that PR.
- **Expected** means reasoning that nobody has measured. The LINQ sketch for the journal is in this group. PR 434 runs the same shape against the snapshot table.

## The pattern

`BatchedReadQueue` puts requests in a channel. `FairShareBatchReader` turns the waiting requests into batches, and `SelectAsyncUnordered` runs at most `parallelism` of them at a time (`Utility/BatchedReadQueue.cs:61-72`). A batch is formed when a read can start, not when a request arrives (`Utility/FairShareBatchReader.cs:86-142`):

1. All waiting requests are grouped by key. Requests for the same key count once and are answered together.
2. The waiting keys are divided by the number of free reads. The result is rounded up to 1, 2, 4, 8, 16 or `batch-size` keys, and is never more than `batch-size`.
3. The oldest keys go first. Requests that were cancelled in the meantime are dropped.

Example with the defaults, a parallelism of 8 and a batch size of 25: if 50 requests for different keys are waiting when the first read starts, they become 8 queries with 8, 8, 8, 8, 8, 4, 4 and 2 keys. In practice the first reads start before the whole burst has arrived, so the sizes vary and there can be a few more queries. When only one read is free, it takes up to 25 keys.

These properties matter for reuse:

- **There is no batching delay.** A request runs at once while a read is free. A single reader pays for the queue but does not wait for other requests.
- **Connections are bounded.** At most `parallelism` reads run at a time.
- **A read always starts after its requests were queued.** A request never joins a query that is already running. `HighestSequenceNr` depends on this.
- **Reads start on the thread pool, except on SQLite with a parallelism of 1.** Drivers can block before their first `await`. SqlClient, for example, waits for the server when it begins a transaction. With `offloadReads` off, such a read would hold up all others.
- **The result has to be a reference type.** A key without a result returns `null`, so a number needs a small wrapper.

### When it pays off

It helps when many callers ask for different keys at the same time, each result is small, and one multi-key query is cheaper than many round trips.

Benchmark, default settings, 3 snapshots of 2,000 bytes per id, databases on the same machine. Time until all readers of a burst have their snapshot, with batching divided by separate reads (lower is better):

| Database | 1 reader | 16 readers | 50 readers | 256 readers | Connections at 50, separate / batched |
|---|---:|---:|---:|---:|---:|
| SQLite | 1.11 | 0.38 | 0.25 | 0.17 | not measured |
| PostgreSQL | 0.98 | 0.77 | 0.44 | 0.19 | 50 / 8 |
| SQL Server | 0.99 | 0.31 | 0.14 | 0.05 | 11 / 8 |
| MySQL | 1.02 | 1.02 | 0.85 | 0.43 | 50 / 8 |

A single reader gains nothing. On SQLite it takes about 0.015 ms longer. MySQL gains least. It is also the one database here that still gets one parameter per id, but the benchmark does not show whether that is the reason.

### Where the gain comes from

A large part of the gain does not come from combining queries. The snapshot store actor starts separate reads one after another and runs the synchronous part of each. The queue moves that work to the thread pool. A separate experiment, not part of PR 434, compared this at commit `652ca73` with the same payload. Mean ms until a burst of readers has finished, one run:

- **Separate:** the code before PR 434.
- **Offloaded:** every read starts with `Task.Run`, without a limit and without combining.
- **Batched:** the queue with its default settings.

"1 to 100" are bursts of a random size.

| Database | Readers | Separate | Offloaded | Batched |
|---|---:|---:|---:|---:|
| PostgreSQL | 1 | 0.97 | 0.98 | 0.96 |
| PostgreSQL | 16 | 2.65 | 2.03 | 2.13 |
| PostgreSQL | 50 | 6.52 | 3.55 | 3.04 |
| PostgreSQL | 1 to 100 | 6.30 | 3.65 | 2.84 |
| PostgreSQL | 256 | 30.3 | 12.4 | 5.80 |
| SQL Server | 1 | 1.66 | 1.62 | 1.62 |
| SQL Server | 16 | 10.6 | 3.50 | 3.34 |
| SQL Server | 50 | 31.5 | 8.83 | 4.71 |
| SQL Server | 1 to 100 | 31.2 | 9.07 | 4.27 |
| SQL Server | 256 | 162 | 43.7 | 8.61 |
| SQLite | 50 | 4.55 | not run | 0.89 |

With 5 ms added to every round trip, and also with a parallelism of 16:

| Database | Readers | Separate | Offloaded | Batched | Batched, 16 |
|---|---:|---:|---:|---:|---:|
| PostgreSQL | 1 | 11.3 | 11.3 | 11.3 | 11.3 |
| PostgreSQL | 8 | 11.9 | 11.9 | 11.9 | 12.1 |
| PostgreSQL | 16 | 12.5 | 12.4 | 16.0 | 12.4 |
| PostgreSQL | 50 | 15.7 | 13.8 | 23.4 | 22.8 |
| PostgreSQL | 1 to 100 | 16.3 | 14.2 | 21.8 | 20.3 |
| SQL Server | 1 | 17.1 | 17.3 | 17.1 | 17.0 |
| SQL Server | 8 | 57.3 | 17.9 | 18.0 | 18.0 |
| SQL Server | 16 | 104 | 18.6 | 24.5 | 18.6 |
| SQL Server | 50 | 299 | 23.2 | 34.7 | 33.7 |
| SQL Server | 1 to 100 | 305 | 34.4 | 32.5 | 30.7 |

With 50 readers, Offloaded used 50 connections and 50 statements, and Batched used 8 connections and 10 statements.

What follows for other reads:

- **Without added latency, combining is worth its SQL for larger bursts.** With 50 readers it took about half the time of offloading on SQL Server and 14% less on PostgreSQL. With 16 readers the two were about equal.
- **With latency, batching can be slower than separate reads.** On PostgreSQL with 5 ms it took 28% longer with 16 readers and 49% longer with 50. On SQL Server it was still about 9 times as fast as separate reads with 50 readers, but offloading was faster.
- **The reason is a second round of reads.** The first reads of a burst start before the other requests have arrived, and those have to wait for one of them to finish. A parallelism of 16 therefore helps a burst of 16, and hardly changes one of 50.
- **Where the loss begins is not measured.** A straight line between the results with 0 and 5 ms puts it at about 0.6 ms per round trip with 16 readers on PostgreSQL, and at 1.5 to 2 ms with 50 readers and with random bursts.
- **Fewer round trips per read would help every variant.** A single read takes two on PostgreSQL and three on SQL Server, because it runs in a transaction. Without an explicit transaction there could be one (expected). The isolation level has to stay the same.
- **Compare every candidate with offloading alone, with and without latency.** It needs no new SQL. Its price is that connections are not bounded.
- **Never offload on SQLite without a limit.** In an earlier run, 16 readers took 2.3 seconds in place of 1.5 ms.

The earlier run used the previous version of the queue (`919d8ba`). It also measured a limit alone: 8 reads at a time (1 on SQLite) with one id each. With 50 readers this took 9.42 ms in place of 6.58 ms for separate reads on PostgreSQL, 15.0 in place of 32.8 on SQL Server, where offloading took 8.86, and 4.92 in place of 4.65 on SQLite.

The experiment did not cover MySQL, a steady load, large payloads, the time of single reads within a burst, or latencies other than 0 and 5 ms.

### SQLite

SQLite uses a parallelism of 1 by default (`auto`; 8 for all other databases). By default its transactions take the write lock, also for reads, and Microsoft.Data.Sqlite sleeps 150 ms when the lock is taken. In the probe, 16 reads took 0.2 ms in sequence and 150-900 ms in parallel. A different value can be configured, but should be measured first. SQLite gains from batching because it runs fewer transactions and statements, not because of the limit.

### When it hurts

- **Large results.** Memory grows with batch size times parallelism, and small reads wait for the large one in their batch.
- **Queries that scan more when grouped.** See the query shape below.
- **Failures.** One failed query fails every caller in the batch, and each caller counts separately towards the circuit breaker. The queue therefore reads a failed batch once more; see [Failure isolation](#failure-isolation).
- **Network latency.** Requests that miss the first reads of a burst wait for a second round; see [the comparison](#where-the-gain-comes-from).
- **Long queues.** The breaker's call timeout covers the whole call, so time spent waiting in the queue counts.

### How many reads arrive together

`max-concurrent-recoveries` defaults to 50 in every Akka.Persistence version checked (1.5.73, 1.5.76, 1.6.0-beta10 and 1.6.0-rc.2), and applies per journal plugin. A recovering actor waits for one read before it starts the next, so recovery alone holds at most about 50 connections per journal plugin. That is below the usual pool size of 100.

Batching recovery reads therefore matters most in these cases:

- the limit has been raised
- several ActorSystems or nodes share one database server
- recovery, queries and writes compete for the same pool, which they do when they use the same connection string

## Query shape for new batches

PR 434 reads a batch of snapshots in one of these ways (`Snapshot/ByteArraySnapshotDao.cs:268-433`). A batch with one id always runs the original single-id query.

| Database | Ids | Latest row per id |
|---|---|---|
| PostgreSQL | One array parameter, `UNNEST` | `LATERAL` join, one row |
| SQL Server, compatibility level 130 or higher | One JSON parameter, `OPENJSON` | `CROSS APPLY`, `TOP (1)` |
| SQLite | One JSON parameter, `json_each` | Join on a `MAX` subquery for each id |
| Older SQL Server | One parameter per id | One `TOP (1)` query per id, `UNION ALL` |
| MySQL and all others | One parameter per id | `MAX` with `GROUP BY`, then a join |

### One parameter for all ids: `KeyTable`

The first three rows use `KeyTable` (`Utility/KeyTable.cs`). It turns a list of strings into a table with the columns `Position` and `Value`. It knows nothing about snapshots, so the journal can use it as it is. For the highest sequence number:

```csharp
from id in KeyTable.Create(connection, kind, persistenceIds)
from sequenceNr in connection.GetTable<JournalRow>()
    .Where(r => r.PersistenceId == id.Value)
    .OrderByDescending(r => r.SequenceNumber)
    .Take(1)
    .Select(r => r.SequenceNumber)
select new { id.Position, SequenceNumber = sequenceNr }
```

SQLite has no `LATERAL`. It needs the highest number from a `MAX` subquery for each id, as in `AddLatestRowsByPosition`. The journal needs no other column, so the join back to the table can be left out.

What this gives a new batch:

- **One statement for any number of keys.** LinqToDB keeps only 16 compiled queries that differ in nothing but the number of parameters, and compiles the others again every time. Keys written as literals would be worse: in the probe, about 500 such batches left 3,477 ad-hoc plans (489 MB) in SQL Server's plan cache, against 25 prepared plans (4 MB) with parameters.
- **The collation is left to the database.** Rows come back with the position of the requested id, so the id of a row does not have to match a .NET string. Comparing ids in .NET is not reliable, because it can not reproduce every collation.
- **One lookup per key.** Each id can read one entry at the end of the unique `(persistence_id, sequence_number)` index. This is expected for the journal, and has to be checked in the query plans.

What to know when reusing it:

- **Only strings, and only one value per key.** A query with its own bounds for each key needs an extension of `KeyTable`, or has to apply the bounds in .NET after the read.
- **Write `row.Column == key.Value` in this order.** SQLite uses the collation of the left side, and may not use the index otherwise.
- **Each DAO has to detect the kind once.** `KeyTable.DetectAsync` reads the compatibility level on SQL Server, which is one extra statement for the first batch.
- **A fallback is still needed on SQL Server and SQLite.** `KeyTable.CanContain` returns false if one of the keys has a NUL character or half of a surrogate pair, because JSON would change it. The whole batch then uses one parameter per id.

### One parameter per id: the fallback

`KeyFilter` is for databases and ids that `KeyTable` does not support. `PadToFixedSize` fills a batch up to 2, 4, 8, 16 or `batch-size` ids with unused ones, so there are few different statements. Two forms are possible:

- **`MAX` with `GROUP BY`.** This is risky for the journal. A single `MAX` for one id can read one index entry. Grouped over several ids, a planner may read every index entry of each id (expected). An entity with 100,000 events would then slow down everyone in its batch. One row can also answer several ids that the collation treats as equal, so ids without a row have to be read again. For the journal that would happen in most batches that contain a new entity, because it has no events yet.
- **One ordered lookup per id, combined with `UNION ALL`.** Every row has the position of its request, and a long history costs no more than a short one. The costs are longer SQL and more work for LinqToDB and the database to prepare it.

Probe, 25 ids, median (95th percentile), reading the latest snapshot. It was made before `KeyTable` existed and compares only the forms with one parameter per id:

| Database | Snapshots per id | MAX + join | `ROW_NUMBER` | `UNION ALL` |
|---|---:|---:|---:|---:|
| SQL Server | 3 | 4.2 (5.3) ms | 4.0 (4.7) ms | 2.6 (3.4) ms |
| SQL Server | 1,000 | 7.2 (9.7) ms | 34.3 (39.4) ms | 1.9 (4.2) ms |
| PostgreSQL | 3 | 1.4 (2.0) ms | 1.4 (1.7) ms | 49.6 (60.1) ms |
| PostgreSQL | 1,000 | 3.0 (3.8) ms | 6.1 (7.1) ms | 2.5 (44.1) ms |
| SQLite | 3 | 0.6 (0.8) ms | 0.8 (1.0) ms | 4.0 (5.6) ms |
| SQLite | 1,000 | 2.4 (3.2) ms | 18.2 (22.3) ms | 1.4 (2.4) ms |
| MySQL 8 | 3 | 2.0 (2.7) ms | not measured | 5.6 (9.1) ms |
| MySQL 8 | 1,000 | 1.3 (1.9) ms | not measured | 2.3 (3.3) ms |

For the journal this leaves one open choice. Older SQL Server should use `UNION ALL`, as for snapshots. On MySQL, `UNION ALL` was slower at both history lengths, but journals have far more rows per id. Compare both forms there with 100,000 events per id. The slow `UNION ALL` runs on PostgreSQL no longer matter, because PostgreSQL does not use this form.

## Summary of candidates

| Read | Called | Recommendation | Expected gain | Effort |
|---|---|---|---|---|
| Highest sequence number | Once per recovery | **Batch, or only offload** | High in recovery bursts | Medium |
| Tag and all-events polling, idle | Every refresh, per stream | **Skip the empty query** | Measured: all idle event queries gone | Very small |
| Live events by persistence id | Every refresh, per stream | Batch a "has new events" check | High with many idle streams | Medium |
| Tag polling, busy journal | Every refresh, per stream | Maybe batch the same check | Depends on share of quiet tags | Medium |
| Event replay | Per recovery with events to replay | Limit concurrency only to bound connections; batch short tails only if measured | Unclear | Small / large |
| Live persistence ids | Every refresh, per stream | Share one poller | High with several streams | Medium |
| Maximum ordering | Once per "current" stream | Share, low priority | Low | Small |
| Snapshot by sequence number or timestamp | Rare | Leave | Low | Small |
| Maximum before delete | Once per delete | Leave | Low | Small |
| Start of `FromEnd(n)` | Once per stream | Leave | Low | - |
| Ordering ids | One poller per read journal | Already shared | None | - |

## Candidates in detail

### 1. Highest sequence number

**What it does (verified).** `AsyncWriteJournal` calls `ReadHighestSequenceNrAsync` for every `ReplayMessages`, then replays only if there are events to read. An actor whose snapshot is current therefore does two reads: snapshot and highest sequence number. PR 434 bounds the first. The second still uses one connection per caller (`Journal/Dao/BaseByteArrayJournalDao.cs:238-246`).

**Batched form.** The key is the persistence id, and the query is the `KeyTable` one above. No row means 0, as today.

`fromSequenceNr` does not have to be sent. Today's query returns the highest number above `fromSequenceNr`, or 0 if there is none. That is the highest number of the id if it is above `fromSequenceNr`, and 0 otherwise, so each caller can apply its own bound after the read. Callers with the same id then share one key.

With `delete-compatibility-mode` on, the metadata table is read as well (`BaseByteArrayJournalDao.cs:762-793`). The batch then needs a second lookup per id, and uses the higher of both numbers. The same rule for `fromSequenceNr` applies.

MySQL and older SQL Server need the fallback; see [above](#one-parameter-per-id-the-fallback). An alternative is to leave batching off on MySQL at first, where it gained least for snapshots.

**Correctness**

- **Writes of the previous incarnation.** `SqlWriteJournal.cs:278-283` waits for a pending write of the same id before it calls the DAO. Queue the request after that wait, inside the DAO method. The batch then starts after the write has finished and gives the same guarantee as today. As today, this covers only writes made through the same journal actor.
- **Never share a running query.** A query that started before the write committed could return an old number. The new incarnation would then reuse sequence numbers. The queue's current behaviour is safe; an optimisation that attaches callers to an in-flight read would not be.
- **Consistency and fairness.** Each caller uses only its own number. With `KeyTable` each id is one small lookup (expected), so a large entity should not delay others.
- **Isolation level.** Keep `read-isolation-level`, and start the transaction inside the batch as `ReadLatestSnapshotsAsync` does.
- **Circuit breaker.** This is the main new risk; see [Failure isolation](#failure-isolation).

**Expected gain.** Fewer statements and at most `parallelism` connections for this step. With network latency it can be slower than today on PostgreSQL, as for snapshots. SQLite should gain clearly, because each of these reads currently takes its write lock. The result is a single number and not a snapshot, so the number of round trips matters more than for snapshots, and the size of a batch matters less.

**Measure.** Compare three variants: the current code, offloading only (not on SQLite), and full batching. Offloading alone may be enough if the number of connections is not a problem, and with 5 ms of latency it was the faster one for 50 snapshot reads. A limit without batching was slower than offloading or separate reads for snapshots and can be left out. Recover 1, 16, 50 and 256 actors with a current snapshot, so no replay runs, and add bursts of a random size. Raise `max-concurrent-recoveries` for the 256 case, or the default of 50 will hide it. Compare total time, peak connections and the time for one actor. Repeat with 10 and 100,000 events per id, and with added network latency. Check the query plans of the `KeyTable` form on all three databases, and compare `UNION ALL` with `GROUP BY` on MySQL.

### 2. Idle tag and all-events streams

**What it does (verified).** Each live stream asks the sequence actor for the highest safe ordering, then queries (`Query/SqlReadJournal.cs:335-338`). The query is skipped only if `latestOrdering.Max < offset` (lines 245 and 275). Once a stream has caught up, its offset equals that maximum (lines 351-353). It then asks for `Ordering > offset AND Ordering <= offset`, which is always empty (`Query/Dao/BaseByteReadArrayJournalDao.cs:112-113`, `135-136` and `334-335`).

**Change.** Use `<=` in both places. The result is the same empty list, so the offset and the stop condition are computed as before.

**Verdict: build (measured 2026-12-30).** A caught-up stream runs no event queries on any supported database, and later events are still delivered. The change and its tests are on the branch `perf/idle-stream-empty-query`, which is not published yet and needs nothing from PR 434.

- **Correctness.** `IdleStreamSpecs` counts statements on SQLite (both drivers), PostgreSQL, SQL Server and MySQL, in Csv and TagTable mode. Two streams with a 50 ms refresh interval ran 25-33 empty queries per second before the change and none after it. The specs also cover an empty journal, full pages and events without the tag.
- **Idle cost.** One run of the `idle-streams` benchmark, old and new code alternating against the same local servers, half tag and half all-events streams, 10 seconds per case. With 200 streams and a refresh interval of 100 ms:

| Database | Event queries/s | Connections | Client CPU, ms per second |
|---|---:|---:|---:|
| PostgreSQL | 1,549 -> 0 | 100 -> 1 | 175 -> 3 |
| PostgreSQL, 5 ms added round trip | 1,504 -> 0 | 100 -> 1 | 278 -> 19 |
| SQL Server | 1,610 -> 0 | 66 -> 1 | 153 -> 11 |
| SQLite | 486 -> 0 | not measured | 97 -> 8 |

- **Default interval.** With 1 s, 200 streams go from about 185 queries per second to none on PostgreSQL and SQL Server.
- **With one write every 250 ms.** At 100 ms, PostgreSQL and SQL Server run about half the event queries, because polls between two writes are skipped. At 1 s almost every poll finds an event, so little changes.
- **One reader.** Time to read 200 events is the same: 35 and 35 ms on PostgreSQL, 45 and 43 ms on SQL Server, 34 and 34 ms on SQLite (old and new, 100 ms).

What this does not show:

- **Small differences in latency.** Each case ran once, and delivery time depends on where a write falls in the polling cycle. SQL Server writes had a median of 18-21 ms before and 5-6 ms after with 100 and 200 streams at 100 ms, which needs repeating before anyone relies on it.
- **SQLite under overload.** With 200 streams at 100 ms, streams sometimes stop, with both versions: in 2 of 20 runs of the old code and 5 of 20 of the new code. All 5 with the new code, and 1 with the old, were timeouts of the 1 s `ask-timeout` for the sequence actor, mostly while the streams were starting. The sample is too small to say whether the new code makes this more likely. It could, because a stream that does not wait for a query asks more often. No stream stopped on PostgreSQL or SQL Server.
- **Cost on the database server**, and times on MySQL, which had only a smoke run.

One change in behaviour, from reading the code: an idle stream no longer fails when the database is unavailable. Only the sequence actor polls, and it retries.

### 3. Live events by persistence id

**What it does (verified).** Each live stream runs its full query every `refresh-interval` (1 s by default), whether or not there are new events (`Journal/Dao/BaseJournalDaoWithReadMessages.cs:81-111`). There is no check like the one for tags. A thousand live streams mean about a thousand queries per second at the default interval, all passing through the query throttler.

**Batched form.** Do not batch the events. Batch the question "is there anything at or after `seqNr`?". The query is the one from candidate 1, without the metadata table. Each stream compares the highest number of its id with its own `seqNr`, so nothing has to be sent besides the ids. Streams of the same id share one key. Only streams with a hit then run their normal query.

A batch with one key should skip the check and answer "yes" without touching the database. A lone stream then runs exactly the query it runs today.

**Correctness**

- Skip the check on the first read of a stream and after a full batch. Use it only after a refresh delay.
- Rows marked deleted can cause a false "yes". The normal query filters them, so the result is still correct.
- An event committed after the check is found on the next poll, as it is today.
- Do not use the sequence actor's maximum as the check. It can lag behind by `query-delay` or a gap, which would delay events that this query returns immediately today.
- Each batch should take one permit from the query throttler, not one per stream.

**Cost.** A stream that does have new events may need two queries. This pays off when most streams are quiet.

**Measure.** Run 1, 100 and 1,000 live streams with 0%, 10% and 100% of the ids receiving events. Record statements per second, connections, and the delay from write to delivery.

### 4. Tag polling on a busy journal

After the fix in candidate 2, a tag stream still queries whenever any event was written, even without its tag. The same check could work per tag: the highest `ordering_id` for the tag, which each stream compares with its own offset. Tags are strings, so `KeyTable` can send them in one parameter, and one query serves all streams of a tag.

The index is the open question. The plugin creates one on the tag alone (`Db/FooterGenerator.cs:229`, `268`, `294` and `309`). On PostgreSQL that does not contain `ordering_id`, so finding the highest one may read many rows of a frequent tag (expected). The check then needs a lower bound, such as the lowest offset in the batch, or an index on both columns. `KeyTable` can not send an offset for each tag.

It works only in `TagTable` mode; in CSV mode the check would cost as much as the query. If it finds nothing above the offset, the stream moves its offset to the safe maximum, as an empty result does today.

Do not batch the events themselves. Each stream has its own offset and row limit, and a slow consumer would hold the rows of a batch in memory.

**Measure** after candidate 2, with many tags and varying shares of quiet ones. If most tags receive events in every interval, the check only adds a query.

### 5. Event replay

**What it does (verified).** Replay loads up to `replay-batch-size` (1,000) complete rows into a list, then streams them to the actor (`BaseByteArrayJournalDao.cs:257-290`). The next query starts only when that list has been consumed.

**Why the simple version is a bad fit.** Twenty-five ids with up to 1,000 events each can mean 25,000 payloads in memory per query. A short replay waits for the longest one. Backpressure per actor is lost, because the batch is loaded before anyone consumes it.

**First option: limit without batching.** A `BatchedReadQueue` with a batch size of 1 is a plain concurrency limit. It bounds connections with no new SQL and no extra memory per query. Two equal requests would still be answered by one read, so the key has to identify the request, not only the persistence id. The limit would apply to each page of a replay, so a long replay goes back to the end of the queue between pages. That is fair to short replays but slows long ones under load.

Do not expect the limit itself to make replay faster. For snapshots, a limit alone was slower than separate reads on PostgreSQL and gained nothing on SQLite. On SQL Server it was faster than separate reads, but slower than offloading without a limit. It is worth building only if replay uses too many connections.

**Second option: batch short tails.** The journal already knows the upper bound of each replay, because it has just read the highest sequence number. `toSequenceNr - fromSequenceNr + 1` is therefore an upper bound on the rows. Requests could be grouped by that weight up to 1,000 rows in total, with longer replays running alone. This suits actors that recover from a recent snapshot. It bounds rows but not bytes, and needs:

- a weighted queue, as the write queue has with `BatchWeighted`; `FairShareBatchReader` counts every key as 1
- a range for each id in the query, which `KeyTable` can not send yet
- order by sequence number within each id
- the request position in every row, which `KeyTable` provides
- deserialization by each caller, not in the queue
- a single read when the replay `max` is smaller than the range

**Measure** first how much time and how many connections replay uses once candidate 1 is done. Vary the tail (1, 10, 100 and 5,000 events) and payload (1 KB and 50 KB), and mix one long replay with many short ones. Record the 95th percentile of the short ones and the peak managed heap.

## Reads that should share, not batch

These reads have no key: every caller asks the same question. The right variant is to share one result.

**Live persistence ids.** `PersistenceIds()` runs `SELECT DISTINCT` over the whole journal every `refresh-interval`, for each stream, and each stream remembers every id it has seen (`SqlReadJournal.cs:192-213`, `BaseByteReadArrayJournalDao.cs:59-81`). One shared poller per read journal would remove the duplicates. A larger improvement is to read only rows above the last safe ordering after the first pass. New subscribers still need the full set of known ids, and a slow subscriber must not block the others. Measure with 1, 5 and 20 streams on a large journal.

**Maximum ordering.** Each `CurrentEventsByTag` and `CurrentAllEvents` reads it once at the start (`SqlReadJournal.cs:134-139` and `306-311`). Callers may share a query only if it starts after they asked. Otherwise a "current" query could miss events committed before it was called. A `BatchedReadQueue` with one constant key and a parallelism of 1 does this already: all callers that wait for the same key get the same read, however many they are. The lookup is a cheap read on the primary key, so it is worth doing only if many such streams start together.

The sequence actor's value is not a substitute, because it can lag behind the database.

**Ordering ids** already work this way. One `JournalSequenceActor` per read journal polls, and streams get its value from memory (`Query/JournalSequenceActor.cs:78-91`).

## Reads to leave alone

- **Snapshot by maximum sequence number or timestamp** (`Snapshot/ByteArraySnapshotDao.cs:435-568`). Default recovery uses the latest snapshot. These run only for custom recovery criteria or a bounded `toSequenceNr`. Every request has its own bounds, which `KeyTable` can not send, so they can not simply join the batches of PR 434. They do not justify work of their own.
- **Maximum before delete** (`BaseByteArrayJournalDao.cs:137-141`). It is followed by a write transaction for the same id, which costs more. Batching would save the cheaper half. Running both on one connection is the simpler improvement.
- **Start of `FromEnd(n)`** (`BaseByteReadArrayJournalDao.cs:241-292`). It runs once per stream, with a different tag and count each time.
- **All-events pages.** Streams differ only in offset, so there is no key to combine. Candidate 2 covers the idle case.

One related fix: on SQL Server before 2017, tags are loaded with `orderings.Contains(...)` (`BaseByteReadArrayJournalDao.cs:429-434`). LinqToDB writes those values as literals, so this should fill the plan cache in the same way as literal snapshot keys did in the probe. A join on the row query is likely better than `KeyFilter` here, because a page can hold hundreds of orderings. `KeyTable` is no help: it only takes strings, and of these versions only SQL Server 2016 has `OPENJSON`.

## Failure isolation

The effective breaker defaults (verified in Akka.Persistence's `persistence.conf`; this plugin does not override them) are:

| Plugin | Failures to open | Call timeout | Stays open | Shared by |
|---|---|---|---|---|
| Snapshot store | 5 | 20 s | 60 s | loads, saves, deletes |
| Journal | 10 | 10 s | 30 s | highest sequence number, writes, deletes |

The failures must be consecutive, and callers of a failed batch fail together. One transient error in a batch of 5 snapshot reads can therefore stop all snapshot operations for a minute. Without batching and without a retry, the same error would count once.

`BatchedReadQueue` therefore reads a failed batch with more than one request once more, in the same slot, unless the queue is shutting down or no caller is still waiting. A second failure most likely means that the database is really in trouble, and then the breaker should open. The remaining cost is that a batch that times out occupies its slot twice as long. The journal needs the same protection, because its breaker also covers writes.

## Connection budget

Each queue has its own limit, so the limits add up. With candidate 1 at the same settings as snapshots, one ActorSystem with default settings could use 8 connections for snapshot loads, 8 for highest sequence numbers (1 each on SQLite), 3 for journal writes and 100 for queries. Replay can use up to 50, less whatever the other recovery reads hold. Snapshot saves and all deletes come on top and have no limit.

Queries are the largest part: `max-concurrent-queries` alone equals the usual pool size. That limit also leaks, see below.

### The permit leak

**Verdict: fix (reproduced 2026-12-30).** When a query timed out waiting for a permit, the `finally` block in `ExecuteQueryWithTransactionAsync` still returned one. The throttler then lowered its count and let another query in, so the limit rose exactly when the system was overloaded. The fix and its tests are on the branch `fix/query-throttler-permit-leak`, which is based on `dev` and not published yet.

Test with 40 callers that keep querying for 2 seconds, a limit of 4, a wait of at most 200 ms and queries of 50 ms. One run each:

| Database | Most queries at once, before | after |
|---|---:|---:|
| PostgreSQL | 32 | 4 |
| SQL Server | 31 | 4 |
| MySQL | 26 | 4 |

SQLite can not run these transactions in parallel. There the tests check the permit count, which was wrong before and is right now.

- **Returning a permit only after a successful Ask is not enough.** A grant that arrives just after the timeout would then never be returned, and the limit would shrink for good. A query that gives up now sends `CancelQueryStart` with its request, and the throttler takes a permit back only if it granted that request. The tests cover both directions.
- **More queries time out under overload.** In the same test on PostgreSQL, 240 queries timed out after the fix and 28 before, and 144 completed where 942 did before. The leak had hidden that the limit was too low for the load. A system that relied on it needs a higher `max-concurrent-queries` or `query-throttle-timeout`.
- **Not benchmarked.** A query that gets its permit exchanges the same messages with the throttler as before, so no difference is expected for a single reader.

## Measuring

For every candidate, compare batching off and on for:

- **one reader**, to show the low-volume cost
- **a burst** below, at and above the configured parallelism
- **bursts of a random size**, because fixed sizes can hide statements that are compiled again
- **time to finish all reads**, and the 95th percentile of a single read
- **peak connections**, counted as the snapshot benchmark does
- **statements executed**, which are less sensitive to machine noise than time
- **plan cache entries** on SQL Server after several hundred batches

Use SQLite, PostgreSQL and SQL Server, and MySQL if the candidate uses the fallback there. Compare against parallel single reads, because that is what the code does today, and against offloading alone. Add some network delay in at least one run: a local container hides most of the round-trip cost. Latency makes every saved query worth more, but also every read that has to wait for a second round.

## Suggested order

1. Change `<` to `<=` for idle streams, with a statement-count test. Done, see the verdict in candidate 2.
2. Check the `KeyTable` query for `HighestSequenceNr` on PostgreSQL, SQL Server and SQLite, with 10 and 100,000 events per id. Choose the form for MySQL, or leave batching off there.
3. Build `HighestSequenceNr` both ways, batched and only offloaded, and choose from a benchmark with and without added latency.
4. Fix the permit leak (done, see [the permit leak](#the-permit-leak)), then add the check for live `EventsByPersistenceId`.
5. Decide on replay, tag checks and shared persistence ids from measurements.
