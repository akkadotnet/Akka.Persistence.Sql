# linq2db prototype: `InsertWithOutputQuery` on SQL Server

A local branch on linq2db master (`0935928cf`, 2026-12-19, which includes
[linq2db#6133](https://github.com/linq2db/linq2db/pull/6133)) that lets SQL Server run the same `InsertWithOutputQuery` compositions as PostgreSQL. Not pushed anywhere.

- [`0001-sqlserver-insert-output-query-table-variable.patch`](0001-sqlserver-insert-output-query-table-variable.patch):
  the commit (`git am` it onto linq2db master at `0935928cf`).
- [`ISSUE-5717-COMMENT-DRAFT.md`](ISSUE-5717-COMMENT-DRAFT.md): proposed comment for linq2db#5717. Not posted.
- [`harness/`](harness/Program.cs): a console app against SQL Server that checks the generated SQL and results and
  compares timings. Build with `-p:Linq2DbSource=<path to the linq2db checkout>`; arguments are the connection
  string, then `check`, `bench <writers>` or `diag <writers> <variants> <rounds>` (waits and cost per statement).

## What it does

SQL Server has no data-modifying CTE, and composable DML cannot join (see [../SQLSERVER.md](../SQLSERVER.md)). The
prototype renders the data-modifying CTE as an earlier statement in the same batch that writes its output into a
table variable, and reads the table variable wherever the CTE is referenced:

```sql
DECLARE @CTE_1 TABLE ([PersistenceId] NVarChar(255), [SequenceNumber] BigInt, [Ordering] BigInt)
SET NOCOUNT ON;
INSERT INTO [journal] ([persistence_id], [sequence_number], [message])
OUTPUT INSERTED.[persistence_id], INSERTED.[sequence_number], INSERTED.[ordering]
INTO @CTE_1
SELECT ... FROM (VALUES ...) [t1](...)
;
SET NOCOUNT OFF;
INSERT INTO [tags] ([ordering_id], [persistence_id], [sequence_nr], [tag])
SELECT [e].[Ordering], [e].[PersistenceId], [e].[SequenceNumber], [t].[Tag]
FROM @CTE_1 [e]
    INNER JOIN (SELECT * FROM OPENJSON(@tags) WITH (...)) [t] ON ...
```

Changes (about 140 lines of source):

- `BasicSqlBuilder`: the existing data-modification CTE rendering becomes `BuildDataModificationStatement(body,
  table, outputInto)`, with protected `DataModificationOutput`, `DataModificationOutputInto` and
  `IsDataModificationCte` for providers. PostgreSQL output is unchanged.
- `SqlServerSqlBuilder`:
  - `BuildWithClause` emits `DECLARE @<cte> TABLE`, then the statement with `OUTPUT ... INTO @<cte>`, for each
    data-modifying CTE, and passes the remaining CTEs to the normal `WITH`.
  - `GetPhysicalTableName` returns `@<cte>` for references to it.
  - Ordinary CTEs ahead of a data-modifying CTE are repeated in front of its statement.
  - `SET NOCOUNT ON/OFF` keeps the affected-row count to the final statement.
  - A placeholder column covers output that nothing reads.
- `SqlServerDataProvider`: `IsInsertOutputQuerySupported = true`.
- Tests: `InsertWithOutputQueryTests` include `AllSqlServer`. The `EventInput` key column is now
  `NOT NULL`, because SQL Server refuses a primary key on a nullable column. The capability probe uses the
  table-variable form on SQL Server.

## Results

linq2db's own tests on master `0935928cf` plus the patch, local Docker SQL Server 2022 and PostgreSQL 18, net10.0:

| Suite | Result |
|---|---|
| `InsertWithOutputQueryTests` (PostgreSQL, SQL Server, SQLite not-supported; direct and remote) | 209 passed |
| The same plus a new two-outputs-in-one-batch test, `_CreateData`, `CteTests`, `InsertWithOutputTests`, `InsertTests`, `MergeTests` and the query batch tests | 3,101 passed, 53 skipped, 0 failed |

Master targets .NET 11. That SDK was not installed, so this was built with the .NET 10 SDK through local overrides
that are not in the patch: `global.json`, `LatestTargetFramework` = net10.0, `LangVersion` = preview,
`Microsoft.CodeAnalysis.CSharp` 5.0.0 and `TreatWarningsAsErrors=false`. .NET 11 and other SQL Server versions are
untested.

Harness checks (SQL Server): tag source as `VALUES` and as `OPENJSON` correlate rows and tags; works with an FK on
the tag table (impossible with composable DML); a plain `SELECT` over the output works; a failure in the second
statement rolls back the first inside a transaction.

Timings on **SQL Server 2022** (16.0.4230.2, Docker on the client machine) through linq2db, 100 journal rows with
2 tags each per write, one transaction per write. Two commands = `InsertWithOutput` + `BulkCopy` `MultipleRows`;
single batch = the prototype with `OPENJSON` tags and `OPTION (HASH JOIN)`. Elapsed ms divided by total writes,
median (min-max) of 10 rounds of 300 writes; the "vs" rows are the median round-by-round difference:

| Values of the 100 parent rows | Approach | 1 connection | 3 connections |
|---|---|---|---|
| Inlined (default) | two commands | 14.1 (11.8-14.7) | 6.3 (5.8-7.3) |
| Inlined (default) | single batch | 16.4 (13.9-16.8) | 8.8 (7.0-10.7) |
| | *batch vs two commands* | *17% slower* | *39% slower* |
| `Parameterize()` | two commands | 12.0 (9.4-13.0) | 5.7 (5.2-6.1) |
| `Parameterize()` | single batch | 11.6 (8.8-12.5) | 7.1 (6.5-7.6) |
| | *batch vs two commands* | *6% faster* | *25% slower* |

Measured in a pre-sized user database (full recovery, compatibility level 160) with the tables emptied before every
measurement. Earlier numbers (2026-10-31, and the first run on 2026-12-19) are superseded: they ran in `tempdb`,
which does not flush the log on commit, with only 3 rounds.

There is no speed case for the batch on a local container.
Over a real network each chunk saves one round trip; not measured. The raw `SqlClient` comparison in
[../sqlserver-batch-bench](../sqlserver-batch-bench/Program.cs) also ran in `tempdb`, and its two-round-trip shape
sent the tags as 800 parameters, so it is not like for like.

### Why the batch falls behind with several connections

Measured 2026-12-19 with the harness's `diag` mode: session wait stats, `dm_exec_query_stats` and
`dm_db_index_operational_stats`, 10 rounds, 3 connections, `Parameterize()` unless noted. Times differ a little from
the table above because `diag` recreates the tables and clears the plan cache before each measurement.

All connections append to the same last page of `journal` and of `tags`, because both keys only increase. They queue
for that page (`PAGELATCH_EX`), and the batch queues more than the two commands do:

| 3 connections | Two commands | Single batch | Batch vs two commands |
|---|---|---|---|
| Shared tables, ms per write (3 runs) | 5.3 / 6.4 / 7.0 | 7.3 / 7.3 / 7.4 | 25% / 18% / 17% slower |
| Shared tables, `PAGELATCH_EX` waits per write | 57-70 | 90-99 | |
| **Own tables per connection**, ms per write | 3.5 | 3.3 | **6% faster** (10 of 10 rounds) |
| Own tables, inlined values | 4.3 | 5.3 | 22% slower (compilation, as with 1 connection) |

The table variable makes the parent insert slower, not contended itself. The parent insert alone, returning the same
rows to the client either way:

| Parent insert only | `OUTPUT` to the client | `OUTPUT INTO` table variable, then `SELECT` |
|---|---|---|
| Server time, 1 connection | 0.37 ms | 0.53 ms |
| Page latch waits on `journal`, 3 connections | 43 per write | 60 per write |
| ms per write, 3 connections | 4.3 | 6.2 (40% slower) |

The likely mechanism: each row is also written to the table variable, so the insert stays on the hot page for longer
and meets other writers more often. Waits grow in about the same proportion as the insert's uncontended time.

Ruled out or no help:

- `tempdb` contention from the table variable: 0.04 ms per write with own tables. It does appear with 8 connections
  (about 1.7 ms per write), where the batch is 13% slower on shared tables and 14% slower on own tables.
- The two inserts running back to back: a pause between them left the waits almost unchanged (91 against 98).
- Sorting the child rows before they reach `tags`: no difference.
- `OPTIMIZE_FOR_SEQUENTIAL_KEY = ON` on both tables: the batch is still 23% slower.

So it comes with `OUTPUT INTO` a table variable on a table with an increasing key, and nothing tried in the prototype
removes it. The benchmark is close to the worst case, since every connection writes without pause.

Side result: keeping two commands but sending the child rows as one `OPENJSON` parameter instead of `BulkCopy`
`MultipleRows` was 12% faster with 3 connections (5.6 against 6.4 ms, 9 of 10 rounds). Checked since through Akka's journal:
see [../akka-sqlserver-tag-json-bench](../akka-sqlserver-tag-json-bench/README.md).

## Points for the linq2db maintainers

- **Semantics differ from PostgreSQL.** The final statement runs after the insert, so it sees the new rows in the
  target table; in PostgreSQL the main statement sees the snapshot from before the CTE ran. Ordinary CTEs ahead of
  the insert are evaluated twice. Reading only the output (the documented use) is unaffected.
- **Atomicity** needs a transaction or `SET XACT_ABORT ON`; without one, a failure in the final statement leaves
  the insert committed. The prototype does not add either.
- **`SET NOCOUNT OFF`** at the end overrides a session that had `NOCOUNT ON`. Restoring the previous value would
  need `@@OPTIONS`.
- **Query-wide hints** such as `OPTION (HASH JOIN)` apply to the final statement only. With an FK on its target,
  SQL Server rejects a query-wide `HASH JOIN` hint (Msg 8622), as it would without this change.
- **Eager loading** over the output passes the existing tests, which buffer the output rows on the client. A child
  query that read the table variable in a separate command would fail, since the variable lives for one batch.
- **Parameters**: the 2,100 limit applies to the whole batch.
