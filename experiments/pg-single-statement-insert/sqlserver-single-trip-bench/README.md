# SQL Server: single-round-trip shapes for the tagged insert (2026-12-20)

Can the journal rows and tag rows go to SQL Server in one round trip, and is that faster than the DAO's current
two commands? Measured against the tables Akka creates (same columns and indexes), SQL Server 2022 Developer in
Docker on the same machine, 100-byte payloads, one transaction per write, every result checked for row and tag
correlation (special characters included). Microseconds per event, median of 8 rounds, variant order rotated.

Prefixes: `dao-` = the journal DAO (`parameterized` mode, tags as literals or as JSON); `l2-` = linq2db APIs used
directly; `raw-` = straight `Microsoft.Data.SqlClient`, no linq2db.

## Through linq2db

| Variant | API | Round trips | 1 client, 10 ev. | 1 client, 100 ev. | 3 clients, 100 ev., 2 tags | 3 clients, 100 ev., 4 tags |
|---|---|---|---|---|---|---|
| `dao-literals` | journal DAO | 2 | 431 | 192 | 70 | 155 |
| `dao-json` | journal DAO | 2 | 428 | 185 | 68 | 91 |
| `l2-output-json` | `AsQueryable(Parameterize).InsertWithOutputAsync`, then `FromSql(OPENJSON).InsertAsync` (the DAO's SQL, without the DAO) | 2 | 424 | 189 | 124 | 140 |
| `l2-join-back` | `AsQueryable(Parameterize).InsertAsync` (no `OUTPUT`), then LINQ join of `FromSql(OPENJSON)` to the journal on (persistence_id, sequence_number) into `InsertAsync` | 2 | 416 | 189 | 121 | 139 |
| `l2-execute-join-back` | `DataConnection.ExecuteAsync`: one batch, journal rows as `DataParameter`s, tags as one JSON parameter joined back on the unique key | **1** | **331** | **151** | **115** | **135** |
| `l2-execute-join-back-json` | as above, journal rows also as one JSON parameter (message as base64) | 1 | 331 | 274 | 198 | 264 |

Single round trip versus the same SQL in two round trips (`l2-execute-join-back` vs `l2-output-json`, same driver):
22% faster with 1 client and 10 events, 20% with 100 events, 7% and 4% with 3 clients. Each round trip through
Docker Desktop costs about 2.5-3 ms here (a 100-event write takes about 14.6 ms with 1 client, of which about 3 ms
is database time, over 4 requests), so this is a high-latency setup; on a faster link the saving shrinks.

Not expressible as composed LINQ in this linq2db build: one round trip needs `InsertWithOutputQuery` on SQL Server,
which only the [prototype](../linq2db-sqlserver-prototype/README.md) has (table-variable batch, slower under
concurrency). `ExecuteAsync` with hand-written SQL is the linq2db way to do it today.

**The ungated `l2-` rows are not comparable with the DAO at 3 clients.** The harness's three clients write in
lockstep and convoy on the last page of both tables; the DAO's writes are spaced apart. See the next section.

## Why the DAO is faster with 3 clients (2026-12-20)

An Extended Events trace of every statement (start, end, session) showed that the DAO's writes do overlap in the
database, but mostly with another session's statement on the *other* table: about 40% of a statement's time
overlaps another writer on the same table, against 77-94% for the ungated harness. Same SQL text, same plans
(narrow clustered-index insert), same session SET options, same driver; neither a connection per write (`-conn`),
nor real increasing `created` values, nor a one-off 5 ms start offset (`-stagger`) changed the harness's result.

What spaces the DAO's writes out is its write queue. `SelectAsync(parallelism)` invokes each write on the stream
stage's single thread, and everything a write does synchronously runs there, one write at a time:

- `BeginTransactionAsync` completes synchronously in `Microsoft.Data.SqlClient` (the base `DbConnection`
  implementation), so the `BEGIN TRANSACTION` round trip blocks the stage thread (about 0.5-0.7 ms here).
- linq2db then builds and sends the 100-row parameterized insert before its first real await.

Together that is about 3-3.5 ms per write (p50) on the stage thread. Successive writes therefore start at least that
far apart, which keeps the writers out of phase and avoids the page-latch convoy. Sending the harness's writes
through the same stream shape reproduces the DAO's numbers; `SelectAsyncUnordered` does too (ordering is not the
cause); offloading the write with `Task.Run` inside the stage removes the effect (134 µs/event, 94% same-table
overlap):

| 3 clients, 100 ev., 2 tags | µs/event | same-table overlap | journal latch waits |
|---|---|---|---|
| `dao-json` | 56-63 | 33-44% | none new |
| `l2-output-json` (no gate) | 97-108 | 85-88% | about 10,000 per run |
| `l2-output-json-queue` (DAO's stream shape) | 56-59 | 38-44% | 0 |
| `l2-output-json-queue-unordered` | 55-58 | 41-44% | about 0 |
| `l2-output-json-queue-taskrun` (write started on the thread pool) | 131-148 | 92-94% | about 20,000 per run |

The PR #612 channel mode keeps `SelectAsync` on a stream stage, so it keeps this behaviour. A side effect is that
the stage thread is busy for those ~3 ms per write, which caps one journal at roughly 300 writes/s in this setup
whatever `parallelism` is set to.

### Single round trip with the DAO's pacing

All linq2db variants through the DAO's stream shape (`-queue`), µs per event, median of 8:

| Variant | Round trips | 3 clients, 100 ev., 2 tags | 3 clients, 100 ev., 4 tags |
|---|---|---|---|
| `dao-json` | 2 | 59.7 | 81.7 |
| `l2-output-json-queue` | 2 | 58.7 | 74.2 |
| `l2-join-back-queue` | 2 | 57.8 | 80.0 |
| `l2-execute-join-back-queue` | 1 | 64.1 | 76.8 |
| `l2-execute-join-back` (no gate) | 1 | 91.1 | 108.3 |

With the DAO's pacing the single round trip gains nothing at 3 clients (+9% and +3.5% against the same SQL in two
round trips). Its writers overlap on the same table again (median 94% against 46%): it has much less synchronous
work before its first await, so the stage spaces its writes less, and the journal and tag inserts share one request.
The single round trip only pays with one writer (20-22% faster, above).

Variants: suffix `-queue` (DAO's stream shape), `-queue-unordered`, `-queue-taskrun`, `-stagger`, `-conn`,
`-serial`. Mode `begin` checks whether `BeginTransactionAsync` returns before the server answers. A scenario filter
also runs the Extended Events trace and prints the overlap figures.

## Raw SqlClient (for reference)

| Variant | Round trips | 1 client, 10 ev. | 1 client, 100 ev. | 3 clients, 100 ev., 2 tags | 3 clients, 100 ev., 4 tags |
|---|---|---|---|---|---|
| `raw-two-commands` (rows and tags as JSON, `OUTPUT` to client) | 2 | 391 | 93 | 85 | 139 |
| `raw-table-variable` (`OUTPUT ... INTO @t`, join, `INNER HASH JOIN`) | 1 | 558 | 231 | 189 | 259 |
| `raw-merge` (`MERGE ... OUTPUT inserted.ordering, source.idx INTO @t`) | 1 | 574 | 222 | 215 | 258 |
| `raw-join-back` (rows and tags as JSON, join back on the unique key) | 1 | 330 | 89 | 90 | 125 |

(Separate run; `dao-json` in that run: 433 / 171 / 75 / 95.) The table-variable and `MERGE` shapes lose everywhere.
A query-wide `OPTION (HASH JOIN)` is rejected next to `CROSS APPLY OPENJSON` (Msg 8622); the join hint goes on
the join instead.

## Building the JSON parameter

Client cost per call after JIT warm-up (median of 15 × 500 calls):

| Tag rows | `Utf8JsonWriter` + `Encoding.UTF8.GetString` (today) | `Utf8JsonWriter`, bytes only | `StringBuilder` with JSON escaping |
|---|---|---|---|
| 200 | ~15 µs, 52 KB | ~15 µs, 40 KB | ~6.5 µs, 49 KB |
| 400 | ~30-49 µs, 107 KB | ~30 µs, 84 KB | ~12 µs, 97 KB |
| 2,000 | ~260-290 µs, 492 KB | ~160-225 µs, 375 KB | ~140-155 µs, 490 KB |

- Against several milliseconds per write the difference is under 1%; not worth changing for speed.
- Sending UTF-8 bytes as `varbinary` and converting on the server: same server time (3.2-3.6 ms for a 400-row tag
  insert either way), and `CAST(CAST(@b AS varchar(max)) COLLATE ..._UTF8 AS nvarchar(max))` mangled non-ASCII text.
  It would need a UTF-8 database collation.
- A tag containing a lone surrogate (invalid UTF-16) is stored as U+FFFD by the JSON path: `Utf8JsonWriter`
  replaces it, and OPENJSON does the same with JSON that keeps it. The literal and parameter paths store it
  unchanged. Worth documenting on `tagtable-asqueryable-tags-as-json`.

Run: `dotnet run -c Release -- "<connection string>" json` for the JSON part, or
`dotnet run -c Release -- "<connection string>" bench <rounds> [scenario filter] [variants]`. A scenario filter
also prints requests, commits, page-latch waits and per-statement times for every measurement.
