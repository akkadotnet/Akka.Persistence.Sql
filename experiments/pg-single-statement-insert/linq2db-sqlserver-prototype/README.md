# linq2db prototype: `InsertWithOutputQuery` on SQL Server

A local branch on top of [linq2db#6133](https://github.com/linq2db/linq2db/pull/6133) (head `72b8d8e`) that lets
SQL Server run the same `InsertWithOutputQuery` compositions as PostgreSQL. Not pushed anywhere.

- [`0001-sqlserver-insert-output-query-table-variable.patch`](0001-sqlserver-insert-output-query-table-variable.patch):
  the commit (`git am` it onto `feature/5717-dml-output-as-source` at `72b8d8e`).
- [`harness/`](harness/Program.cs): a console app against SQL Server that checks the generated SQL and results and
  compares timings. Build with `-p:Linq2DbSource=<path to the linq2db checkout>`; arguments are the connection
  string, then `check` or `bench <writers>`.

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
- Tests: `InsertWithOutputQueryTests` include `AllSqlServer2008Plus`. The `EventInput` key column is now
  `NOT NULL`, because SQL Server refuses a primary key on a nullable column. The capability probe uses the
  table-variable form on SQL Server.

## Results

linq2db's own tests, local Docker SQL Server 2022 and PostgreSQL 18, net10.0:

| Suite | Result |
|---|---|
| `InsertWithOutputQueryTests` (PostgreSQL 80, SQL Server 77, SQLite 4 not-supported, direct and remote) | 161 passed |
| `_CreateData`, `CteTests`, `InsertWithOutputTests`, `InsertTests`, `MergeTests` on the same providers | 2,020 passed, 28 skipped, 1 failed* |

\* `TestTypesInsertByMerge("PostgreSQL.18.LinqService")` fails because its `[ActiveIssue]` marker
(linq2db#5169) expects remote and direct baselines to differ, and here they match. Unrelated to this change.

Harness checks (SQL Server): tag source as `VALUES` and as `OPENJSON` correlate rows and tags; works with an FK on
the tag table (impossible with composable DML); a plain `SELECT` over the output works; a failure in the second
statement rolls back the first inside a transaction.

Timings through linq2db (100 journal rows with 2 tags each per write, ms per write, local Docker):

| Variant | 1 writer | 3 writers |
|---|---|---|
| two round trips, literals inlined (linq2db default) | 9.35 | 6.31 |
| single batch + `OPENJSON` tags, literals inlined | 11.06 | 7.80 |
| two round trips, journal rows parameterized | 7.70 | 4.53 |
| single batch + `OPENJSON` tags, journal rows parameterized | 7.29 | 4.74 |

Against local Docker, where a round trip costs little, the single batch only ties with two round trips once the
SQL text is stable. With inlined literals it loses, because every write compiles the larger batch. The raw
`SqlClient` comparison in [../sqlserver-batch-bench](../sqlserver-batch-bench/Program.cs) showed a larger win
(10.3 vs 16.4 ms), but its two-round-trip shape sent the tags as 800 parameters, so it is not like for like. Over a
real network each chunk saves one round trip; not measured. Parameterization itself is worth 18-28% on SQL Server
here, independent of this change.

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
