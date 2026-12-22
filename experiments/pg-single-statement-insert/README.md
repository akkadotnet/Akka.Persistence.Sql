# Experiment: one statement per chunk for tagged inserts

Branch `experiment/pg-insert-output-cte`. Local experiment, not intended for merge as is.

Origin: [linq2db discussion #5679](https://github.com/linq2db/linq2db/discussions/5679#discussioncomment-17615197),
tracked by [linq2db#5717](https://github.com/linq2db/linq2db/issues/5717) and implemented for PostgreSQL by
[linq2db#6133](https://github.com/linq2db/linq2db/pull/6133) (`InsertWithOutputQuery`).

- [PostgreSQL](#postgresql) (this branch's code)
- [SQL Server](SQLSERVER.md): checks of the #5717 assumptions and a measured alternative
- [Oracle and DB2](ORACLE-DB2.md): possibilities, not verified

## PostgreSQL

Today the tag-table fast path (`tagtable-asqueryable-insert-mode = inline | parameterized`) needs two round trips
per chunk: `INSERT ... RETURNING` read back to the client, then the tag rows sent with BulkCopy. With
`tagtable-asqueryable-single-statement = on` each chunk is one statement:

```sql
WITH "CTE_1" AS (
    INSERT INTO journal (...) SELECT ... FROM (VALUES ...) t1(...)
    RETURNING persistence_id, sequence_number, ordering)
INSERT INTO journal_tags (ordering_id, persistence_id, sequence_nr, tag)
SELECT e."Ordering", e."PersistenceId", e."SequenceNumber", t."Tag"
FROM "CTE_1" e
JOIN <tag source> t ON t."PersistenceId" = e."PersistenceId" AND t."SequenceNumber" = e."SequenceNumber"
```

The tag source is either:

- `VALUES` (default): one row per tag, 2 (inline) or 3 (parameterized) parameters per tag row.
- `UNNEST` (`tagtable-asqueryable-single-statement-unnest = on`):
  `SELECT * FROM UNNEST(@pids, @seqs, @tags) AS u("PersistenceId", "SequenceNumber", "Tag")` through `FromSql`,
  3 array parameters per command whatever the tag count. Chunking reserves those 3 parameters.

### linq2db version

linq2db#6133 merged on 2026-12-08 for 6.7.0. Until 6.7.0 is released, the branch uses `6.7.0-dev.27212` (linq2db
master `4f15106`) from linq2db's [Azure feed](https://dev.azure.com/linq2db/linq2db/_artifacts/feed/linq2db).
`NuGet.Config` maps only `linq2db` and `linq2db.Analyzers` to that feed; everything else comes from nuget.org.

No source changes were needed. On that build: PostgreSQL 237 passed (2 skipped), SQLite + Settings 281 passed
(16 skipped), SQL Server 262 passed (18 skipped).

The measurements below were taken on an earlier local build of the PR head (`72b8d8e`) and have not been repeated
on 6.7.0-dev.

### Why `VALUES` regressed

With `VALUES`, `PersistAllAsync` was 43% (inline) and 55% (parameterized) slower than two round trips. A timing
diagnostic (150 writes of 100 rows) showed database execution time per write was the same for every variant; the
difference was client CPU in LinqToDB rendering the tag `VALUES` list on every write. There were no query-cache
misses; the cost grows with the number of tag rows and is highest in parameterized mode. `UNNEST` removes it:

| ms per write, 1 writer, 2 tags/row | inline total / db | parameterized total / db |
|---|---|---|
| two round trips | 8.2 / 3.6 | 8.7 / 3.4 |
| single statement, `VALUES` | 9.2 / 3.3 | 15.3 / 3.6 |
| single statement, `UNNEST` | 7.0 / 2.6 | 6.7 / 2.8 |

### Benchmarks

Local Docker PostgreSQL, `AKKA_PERSISTENCE_SQL_BENCH_ITERATIONS=21`, two passes (second in reverse order),
msg/s as run 1 / run 2. Ratios use the average of both runs. Compare within this table only: the shorter run
measures `PersistAll` lower than a 101-iteration run.

Inline:

| Test | off | two trips | single, `VALUES` | single, `UNNEST` | `UNNEST` vs off | `UNNEST` vs two trips |
|---|---|---|---|---|---|---|
| PersistAll | 1,753 / 2,144 | 7,689 / 8,017 | 5,990 / 6,512 | 9,366 / 8,896 | 4.7x | +16% |
| PersistAllAsync | 1,840 / 1,909 | 3,920 / 4,087 | 2,322 / 2,245 | 5,042 / 5,246 | 2.7x | +28% |
| PersistGroup100 (total) | 990 / 996 | 1,665 / 1,639 | 4,785 / 4,685 | 7,831 / 7,878 | 7.9x | 4.8x |
| Persist | 481 / 485 | 458 / 462 | 533 / 538 | 532 / 524 | 1.09x | +15% |

Parameterized:

| Test | two trips | single, `VALUES` | single, `UNNEST` | `UNNEST` vs off | `UNNEST` vs two trips |
|---|---|---|---|---|---|
| PersistAll | 7,268 / 7,168 | 4,950 / 4,982 | 8,183 / 7,999 | 4.2x | +12% |
| PersistAllAsync | 2,780 / 2,866 | 1,434 / 1,451 | 4,037 / 3,888 | 2.1x | +40% |
| PersistGroup100 (total) | 1,629 / 1,639 | 3,720 / 4,711 | 5,776 / 5,606 | 5.7x | 3.5x |
| Persist | 461 / 460 | 537 / 530 | 535 / 525 | 1.10x | +15% |

`Persist` on this machine is often bimodal (about 440-470 or about 262-272 msg/s for the two-round-trip specs);
in this run every spec landed in the faster mode.

### Open items

- `VALUES` loses to two round trips on `PersistAll`/`PersistAllAsync` and has no other supported database that
  needs it (see [SQL Server](SQLSERVER.md)); dropping it would make `UNNEST` the only single-statement path and
  remove `tagtable-asqueryable-single-statement-unnest`.
- With 4 tags per row the existing two-round-trip tag BulkCopy took about 52 ms of database time per write
  against about 3 ms with 1 tag. This affects `dev`; not investigated yet.
- One parameterized `UNNEST` run with 4 tags per row showed 18 ms of database time per write; not rerun.
- The branch is cut from `dev` without the untagged-batch routing of #617; both change `InsertMultiple` and
  `TagTableFastInsertSpecBase.WriteAtomic`.
- Settings are not in the Hosting options.
