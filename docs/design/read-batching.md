# Applying read batching to other queries

PR 434 batches one read: the latest snapshot. This document looks at every other read in Akka.Persistence.Sql and recommends which should use the same pattern, which need something else, and in what order.

## Recommendation

1. **Batch `HighestSequenceNr` next.** Every recovery runs it, right after the snapshot read that PR 434 bounds. Its key and result are both tiny, so batching costs little memory. The query shape has to be chosen per database; see [below](#query-shape-for-new-batches).
2. **Separately, stop idle tag and all-events streams from querying.** A `<` that can be `<=` in `SqlReadJournal` makes every caught-up stream run a query that cannot return rows. This is not batching, but it is the smallest change here and removes the most queries on an idle system. **Measured: build it**, see [the results](#2-idle-tag-and-all-events-streams).

After those, consider live `EventsByPersistenceId` polling, which can reuse the query from step 1. Do not batch event replay without measurements; if it needs a bound, limit its concurrency first.

### How to read the claims

- **Verified** means read in the code of this branch, or in the decompiled Akka.Persistence 1.6.0-rc.2 that it references. Line numbers are approximate where PR 434 changes the file. Paths are relative to `src/Akka.Persistence.Sql`.
- **Probe** means measured once in a design probe on a busy development machine. These are not benchmark results.
- **Expected** means reasoning that nobody has measured. The SQL and LINQ sketches for the journal are in this group. The same shape was run against a snapshot table, as described below.

## The pattern

`BatchedReadQueue` puts requests in a channel, groups them with `Batch`, and runs each group through `SelectAsyncUnordered` (`Utility/BatchedReadQueue.cs:50-66`). Three properties matter for reuse:

- **There is no batching delay.** A request runs at once while a read slot is free. Batches form only while all slots are busy, so a single reader pays for the queue but does not wait for other requests.
- **Connections are bounded.** At most `parallelism` reads run at a time.
- **A read always starts after its requests were queued.** A request never joins a query that is already running. `HighestSequenceNr` depends on this.

### When it pays off

It helps when many callers ask for different keys at the same time, each result is small, and one multi-key query is cheaper than many round trips. Probe, 25 ids, 1 KB payload, one snapshot per id, median:

| Database | 25 single reads in sequence | One batched read |
|---|---|---|
| PostgreSQL | about 16 ms | about 1.1 ms |
| SQL Server | about 20 ms | about 4-5 ms |

This compares against sequential reads. It does not show the gain over 25 parallel reads on 25 connections.

The benchmark in PR 434 does. With the default settings, 50 concurrent readers finished 1.9 times as fast on PostgreSQL and 6.2 times as fast on SQL Server as with separate reads.

**Part of that gain probably does not come from combining queries.** With 16 readers and a parallelism of 16, most reads should run alone, on as many connections as separate reads may use. They were still 23% faster on PostgreSQL and 67% faster on SQL Server. The likely reason, not verified, is that `Task.Run` in the queue moves the synchronous part of each read off the store actor, which otherwise starts the reads one after another. Every candidate below should therefore be compared with offloading alone, which needs no new SQL.

SQLite gains from the bound itself. Its drivers take the write lock for every transaction and sleep 150 ms on conflict. In the probe, 16 reads took 0.2 ms in sequence and 150-900 ms in parallel, so SQLite must always use a parallelism of 1.

### When it hurts

- **Large results.** Memory grows with batch size times parallelism, and small reads wait for the large one in their batch.
- **Queries that scan more when grouped.** See the query shape below.
- **Failures.** One failed query fails every caller in the batch, and each caller counts separately towards the circuit breaker. The queue therefore reads a failed batch once more.
- **Long queues.** The breaker's call timeout covers the whole call, so time spent waiting in the queue counts.

### How many reads arrive together

`max-concurrent-recoveries` defaults to 50 in every Akka.Persistence version checked (1.5.73, 1.5.76, 1.6.0-beta10 and 1.6.0-rc.2), and applies per journal plugin. A recovering actor waits for one read before it starts the next, so recovery alone holds at most about 50 connections per journal plugin. That is below the usual pool size of 100.

Batching recovery reads therefore matters most in these cases:

- the limit has been raised
- several ActorSystems or nodes share one database server
- recovery, queries and writes compete for the same pool, which they do when they use the same connection string

With 50 simultaneous requests, a parallelism of 8 and a batch size of 25, the first 8 run alone and the other 42 fit in two batches: 10 queries in place of 50.

## Query shape for new batches

The obvious query is `SELECT persistence_id, MAX(sequence_number) ... GROUP BY persistence_id`. For the journal it is risky. A single `MAX` for one id can read one entry at the end of the unique `(persistence_id, sequence_number)` index. Grouped over several ids, many planners read every index entry of each id (expected). An entity with 100,000 events would then slow down everyone in its batch.

The alternative is one ordered lookup per key:

```sql
SELECT * FROM (SELECT 0 AS i, sequence_number FROM journal
               WHERE persistence_id = @p0 AND sequence_number > @s0
               ORDER BY sequence_number DESC LIMIT 1) t0
UNION ALL
SELECT * FROM (SELECT 1 AS i, sequence_number FROM journal
               WHERE persistence_id = @p1 AND sequence_number > @s1
               ORDER BY sequence_number DESC LIMIT 1) t1
```

SQL Server uses `TOP (1)`. In LINQ:

```csharp
keys.Select((key, i) => journal
        .Where(r => r.PersistenceId == key.PersistenceId && r.SequenceNumber > key.FromSequenceNr)
        .OrderByDescending(r => r.SequenceNumber)
        .Take(1)
        .Select(r => new { Index = i, r.SequenceNumber }))
    .Aggregate((a, b) => a.Concat(b));
```

This has further advantages:

- **Collation stops mattering.** Rows come back with the position of the request, not an id that must be matched to a .NET string. With MAX + join, one row can answer several ids that the collation treats as equal, so `ByteArraySnapshotDao` has to ask the database again about ids without a row. Comparing the ids in .NET is not reliable, because it can not reproduce every collation.
- **It needs no window functions**, which MySQL 5.7 lacks.
- **Each key can have its own bounds.**

The costs are longer SQL and more work for LinqToDB and the database to prepare it. Keys must still be sent as parameters. In the probe, about 500 batches with literal keys left 3,477 ad-hoc plans (489 MB) in SQL Server's plan cache, against 25 prepared plans (4 MB) with parameters. Expect one statement per batch size, as with `KeyFilter`.

Probe, 25 ids, median (95th percentile), reading the latest snapshot. LinqToDB 6.5.1 kept each ordered lookup inside its branch and sent the ids as parameters on all four databases:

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

`UNION ALL` is the best form on SQL Server at any history length. On PostgreSQL it sometimes takes about 45 ms more, for a reason not yet known; server-side JIT compilation is one candidate to check. On MySQL it was slower at both history lengths. PR 434 therefore uses `UNION ALL` on SQL Server and MAX + join elsewhere.

**Check this first for the journal:** MAX + join still reads one index entry per row of an id, and journals have far more rows per id than snapshot tables. Find the cause of the slow `UNION ALL` runs on PostgreSQL before choosing a form there, and test both with 100,000 events per id.

## Summary of candidates

| Read | Called | Recommendation | Expected gain | Effort |
|---|---|---|---|---|
| Highest sequence number | Once per recovery | **Batch** | High in recovery bursts | Medium |
| Tag and all-events polling, idle | Every refresh, per stream | **Skip the empty query** | Measured: all idle event queries gone | Very small |
| Live events by persistence id | Every refresh, per stream | Batch a "has new events" check | High with many idle streams | Medium |
| Tag polling, busy journal | Every refresh, per stream | Maybe batch the same check | Depends on share of quiet tags | Medium |
| Event replay | Per recovery with events to replay | Limit concurrency; batch short tails only if measured | Unclear | Small / large |
| Live persistence ids | Every refresh, per stream | Share one poller | High with several streams | Medium |
| Maximum ordering | Once per "current" stream | Share, low priority | Low | Small |
| Snapshot by sequence number or timestamp | Rare | Leave | Low | Small |
| Maximum before delete | Once per delete | Leave | Low | Small |
| Start of `FromEnd(n)` | Once per stream | Leave | Low | - |
| Ordering ids | One poller per read journal | Already shared | None | - |

## Candidates in detail

### 1. Highest sequence number

**What it does (verified).** `AsyncWriteJournal` calls `ReadHighestSequenceNrAsync` for every `ReplayMessages`, then replays only if there are events to read. An actor whose snapshot is current therefore does two reads: snapshot and highest sequence number. PR 434 bounds the first. The second still uses one connection per caller (`Journal/Dao/BaseByteArrayJournalDao.cs:238-246`).

**Batched form.** The key is `(persistenceId, fromSequenceNr)` and the query is the one above. No row means 0, as today. With `delete-compatibility-mode` on, each key needs a second branch for the metadata table (`BaseByteArrayJournalDao.cs:762-793`).

**Correctness**

- **Writes of the previous incarnation.** `SqlWriteJournal.cs:278-283` waits for a pending write of the same id before it calls the DAO. Queue the request after that wait, inside the DAO method. The batch then starts after the write has finished and gives the same guarantee as today. As today, this covers only writes made through the same journal actor.
- **Never share a running query.** A query that started before the write committed could return an old number. The new incarnation would then reuse sequence numbers. The queue's current behaviour is safe; an optimisation that attaches callers to an in-flight read would not be.
- **Consistency and fairness.** Each caller uses only its own number, and each branch is one small lookup, so a large entity should not delay others.
- **Isolation level.** Keep `read-isolation-level`, and start the transaction inside the batch as `ReadLatestSnapshotsAsync` does.
- **Circuit breaker.** This is the main new risk; see [Failure isolation](#failure-isolation).

**Expected gain.** Fewer round trips and at most `parallelism` connections for this step. SQLite should gain most, because these reads currently compete for its write lock.

**Measure.** Compare four variants: the current code, offloading only, a concurrency limit without batching, and full batching. Offloading alone may be enough. Recover 1, 16, 50 and 256 actors with a current snapshot, so no replay runs. Raise `max-concurrent-recoveries` for the 256 case, or the default of 50 will hide it. Compare total time, peak connections and the time for one actor. Repeat with 10 and 100,000 events per id, and compare the `UNION ALL` form with `GROUP BY`.

### 2. Idle tag and all-events streams

**What it does (verified).** Each live stream asks the sequence actor for the highest safe ordering, then queries (`Query/SqlReadJournal.cs:335-338`). The query is skipped only if `latestOrdering.Max < offset` (lines 245 and 275). Once a stream has caught up, its offset equals that maximum (lines 351-353). It then asks for `Ordering > offset AND Ordering <= offset`, which is always empty (`Query/Dao/BaseByteReadArrayJournalDao.cs:112-113`, `135-136` and `334-335`).

**Change.** Use `<=` in both places. The result is the same empty list, so the offset and the stop condition are computed as before.

**Verdict: build (measured 2026-12-30).** A caught-up stream runs no event queries on any supported database, and later events are still delivered. The change and its tests are on the branch `perf/idle-stream-empty-query`, which needs nothing from PR 434.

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

**Batched form.** Do not batch the events. Batch the question "is there anything at or after `seqNr`?", using the query from candidate 1. Only streams with a hit then run their normal query.

A batch of one should skip the check and answer "yes" without touching the database. A lone stream then runs exactly the query it runs today.

**Correctness**

- Skip the check on the first read of a stream and after a full batch. Use it only after a refresh delay.
- Rows marked deleted can cause a false "yes". The normal query filters them, so the result is still correct.
- An event committed after the check is found on the next poll, as it is today.
- Do not use the sequence actor's maximum as the check. It can lag behind by `query-delay` or a gap, which would delay events that this query returns immediately today.
- Each batch should take one permit from the query throttler, not one per stream.

**Cost.** A stream that does have new events may need two queries. This pays off when most streams are quiet.

**Measure.** Run 1, 100 and 1,000 live streams with 0%, 10% and 100% of the ids receiving events. Record statements per second, connections, and the delay from write to delivery.

### 4. Tag polling on a busy journal

After the fix in candidate 2, a tag stream still queries whenever any event was written, even without its tag. The same check could work per tag: the highest `ordering_id` for the tag between the stream's offset and the safe maximum, with one `UNION ALL` branch per stream.

It works only in `TagTable` mode; in CSV mode the check would cost as much as the query. If it finds nothing, the stream moves its offset to the safe maximum, as an empty result does today.

Do not batch the events themselves. Each stream has its own offset and row limit, and a slow consumer would hold the rows of a batch in memory.

**Measure** after candidate 2, with many tags and varying shares of quiet ones. If most tags receive events in every interval, the check only adds a query.

### 5. Event replay

**What it does (verified).** Replay loads up to `replay-batch-size` (1,000) complete rows into a list, then streams them to the actor (`BaseByteArrayJournalDao.cs:257-290`). The next query starts only when that list has been consumed.

**Why the simple version is a bad fit.** Twenty-five ids with up to 1,000 events each can mean 25,000 payloads in memory per query. A short replay waits for the longest one. Backpressure per actor is lost, because the batch is loaded before anyone consumes it.

**First option: limit without batching.** A `BatchedReadQueue` with a batch size of 1 is a plain concurrency limit. It bounds connections with no new SQL and no extra memory per query. The limit would apply to each page of a replay, so a long replay goes back to the end of the queue between pages. That is fair to short replays but slows long ones under load. For SQLite, a limit of 1 may be a clear gain.

**Second option: batch short tails.** The journal already knows the upper bound of each replay, because it has just read the highest sequence number. `toSequenceNr - fromSequenceNr + 1` is therefore an upper bound on the rows. Requests could be grouped by that weight up to 1,000 rows in total, with longer replays running alone. This suits actors that recover from a recent snapshot. It bounds rows but not bytes, and needs:

- a weighted queue, as the write queue has with `BatchWeighted`
- order by sequence number within each id
- the request position in every row, to avoid the collation problem
- deserialization by each caller, not in the queue
- a single read when the replay `max` is smaller than the range

**Measure** first how much time and how many connections replay uses once candidate 1 is done. Vary the tail (1, 10, 100 and 5,000 events) and payload (1 KB and 50 KB), and mix one long replay with many short ones. Record the 95th percentile of the short ones and the peak managed heap.

## Reads that should share, not batch

These reads have no key: every caller asks the same question. The right variant is to share one result.

**Live persistence ids.** `PersistenceIds()` runs `SELECT DISTINCT` over the whole journal every `refresh-interval`, for each stream, and each stream remembers every id it has seen (`SqlReadJournal.cs:192-213`, `BaseByteReadArrayJournalDao.cs:59-81`). One shared poller per read journal would remove the duplicates. A larger improvement is to read only rows above the last safe ordering after the first pass. New subscribers still need the full set of known ids, and a slow subscriber must not block the others. Measure with 1, 5 and 20 streams on a large journal.

**Maximum ordering.** Each `CurrentEventsByTag` and `CurrentAllEvents` reads it once at the start (`SqlReadJournal.cs:134-139` and `306-311`). Callers may share a query only if it starts after they asked. Otherwise a "current" query could miss events committed before it was called. A `BatchedReadQueue` with one constant key and a parallelism of 1 does this already. The lookup is a cheap read on the primary key, so it is worth doing only if many such streams start together.

The sequence actor's value is not a substitute, because it can lag behind the database.

**Ordering ids** already work this way. One `JournalSequenceActor` per read journal polls, and streams get its value from memory (`Query/JournalSequenceActor.cs:78-91`).

## Reads to leave alone

- **Snapshot by maximum sequence number or timestamp** (`Snapshot/ByteArraySnapshotDao.cs:362-495`). Default recovery uses the latest snapshot. These run only for custom recovery criteria or a bounded `toSequenceNr`. Where the `UNION ALL` form is used, they could join as extra conditions per branch. They do not justify work of their own.
- **Maximum before delete** (`BaseByteArrayJournalDao.cs:137-141`). It is followed by a write transaction for the same id, which costs more. Batching would save the cheaper half. Running both on one connection is the simpler improvement.
- **Start of `FromEnd(n)`** (`BaseByteReadArrayJournalDao.cs:241-292`). It runs once per stream, with a different tag and count each time.
- **All-events pages.** Streams differ only in offset, so there is no key to combine. Candidate 2 covers the idle case.

One related fix: on SQL Server before 2017, tags are loaded with `orderings.Contains(...)` (`BaseByteReadArrayJournalDao.cs:429-434`). LinqToDB writes those values as literals, so this should fill the plan cache in the same way as the snapshot keys did. A join on the row query is likely better than `KeyFilter` here, because a page can hold hundreds of orderings.

## Failure isolation

The effective breaker defaults (verified in Akka.Persistence's `persistence.conf`; this plugin does not override them) are:

| Plugin | Failures to open | Call timeout | Stays open | Shared by |
|---|---|---|---|---|
| Snapshot store | 5 | 20 s | 60 s | loads, saves, deletes |
| Journal | 10 | 10 s | 30 s | highest sequence number, writes, deletes |

The failures must be consecutive, and callers of a failed batch fail together. One transient error in a batch of 5 snapshot reads can therefore stop all snapshot operations for a minute. Without batching and without a retry, the same error would count once.

`BatchedReadQueue` therefore reads a failed batch with more than one request once more, in the same slot, unless the queue is shutting down or no caller is still waiting. A second failure most likely means that the database is really in trouble, and then the breaker should open. The remaining cost is that a batch that times out occupies its slot twice as long. The journal needs the same protection, because its breaker also covers writes.

## Connection budget

Each queue has its own limit, so the limits add up. With candidate 1 at the same settings as snapshots, one ActorSystem with default settings could use 8 connections for snapshot loads, 8 for highest sequence numbers, 3 for journal writes and 100 for queries. Replay can use up to 50, less whatever the other recovery reads hold. Snapshot saves and all deletes come on top and have no limit.

Queries are the largest part: `max-concurrent-queries` alone equals the usual pool size. That limit also leaks, see below.

### The permit leak

**Verdict: fix (reproduced 2026-12-30).** When a query timed out waiting for a permit, the `finally` block in `ExecuteQueryWithTransactionAsync` still returned one. The throttler then lowered its count and let another query in, so the limit rose exactly when the system was overloaded. The fix and its tests are on the branch `fix/query-throttler-permit-leak`, which is based on `dev`.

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
- **time to finish all reads**, and the 95th percentile of a single read
- **peak connections**, counted as the snapshot benchmark does
- **statements executed**, which are less sensitive to machine noise than time
- **plan cache entries** on SQL Server after several hundred batches

Use SQLite, PostgreSQL and SQL Server, and check the query plan on MySQL. Compare against parallel single reads, because that is what the code does today. Add some network delay in at least one run: a local container hides most of the round-trip cost that batching saves.

## Suggested order

1. Change `<` to `<=` for idle streams, with a statement-count test. Done, see the verdict in candidate 2.
2. Choose the query form for `HighestSequenceNr` per database, with 10 and 100,000 events per id, and find the cause of the slow `UNION ALL` runs on PostgreSQL.
3. Batch `HighestSequenceNr` and benchmark it.
4. Fix the permit leak (done, see [the permit leak](#the-permit-leak)), then add the check for live `EventsByPersistenceId`.
5. Decide on replay, tag checks and shared persistence ids from measurements.
