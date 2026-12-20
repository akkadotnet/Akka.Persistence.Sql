# SQL Server: can the single-round-trip tagged insert work?

Checked against SQL Server 2022 (`mcr.microsoft.com/mssql/server:2022-latest`) with hand-written T-SQL, and
against the linq2db#6133 source (`72b8d8e`).

## The #5717 assumptions

[linq2db#5717](https://github.com/linq2db/linq2db/issues/5717) rates SQL Server "partial": composable DML,
`INSERT ... SELECT ... FROM (<DML ... OUTPUT ...>) x`, valid only as an `INSERT` source, with no joins, subqueries,
aggregates, `TOP` or `GROUP BY` in the wrapper, no FK or triggers on the target, and no nesting. Every one of those
holds ([probe 1](sqlserver-composable-dml-probe-1.sql), [probe 2](sqlserver-composable-dml-probe-2.sql)):

| Probe | Result |
|---|---|
| Plain wrapper, 1:1 insert into tags | works |
| Wrapper with `WHERE` | works |
| Trigger on the inner (journal) table | works |
| `SELECT` over nested DML (not an `INSERT` source) | Msg 10729 |
| Wrapper joined to a tag list (`JOIN`) | Msg 10727 |
| `CROSS APPLY OPENJSON` over a column carried out of `MERGE ... OUTPUT` | Msg 10727 |
| Nested DML on one side of `UNION ALL` | Msg 10732 |
| Scalar subquery in the wrapper select list | Msg 5323 |
| `TOP` / `GROUP BY` in the wrapper | Msg 10717 |
| Two levels of nesting | Msg 10731 |
| Outer target has an FK (either side) | Msg 356 |
| Outer target has an enabled trigger | Msg 355 |
| `OUTPUT ... INTO tags` when tags has an FK | Msg 332 |

So composable DML cannot express this pattern: producing several tag rows per journal row needs a join, `APPLY`
or `UNION`, and all three are rejected. It also cannot be used when the optional tag-table FK from #611 is on.

## What does work: one batch with a table variable

```sql
DECLARE @ins TABLE (ordering bigint, persistence_id nvarchar(255), sequence_number bigint);
INSERT INTO journal (...) OUTPUT inserted.ordering, inserted.persistence_id, inserted.sequence_number INTO @ins
SELECT ... FROM (VALUES ...) v(...);
INSERT INTO tags (ordering_id, tag, persistence_id, sequence_nr)
SELECT i.ordering, t.tag, i.persistence_id, i.sequence_number
FROM @ins i
JOIN OPENJSON(@tags) WITH (pid nvarchar(255) '$.p', seq bigint '$.s', tag nvarchar(64) '$.t') t
  ON t.pid = i.persistence_id AND t.seq = i.sequence_number
OPTION (HASH JOIN);
```

One command, one round trip. The table variable has no FK or triggers, so none of the composable-DML limits apply
(works with the FK and with triggers on `tags`). linq2db already emits this shape for `InsertWithIdentity` on SQL
Server (`SqlServerSqlBuilder`: `DECLARE @<table>Output TABLE (...)`, `OUTPUT [INSERTED].x INTO @<table>Output`,
`SELECT ... FROM @<table>Output`).

## Does it help? Measured

[sqlserver-batch-bench](sqlserver-batch-bench/Program.cs): raw `Microsoft.Data.SqlClient`, 100 journal rows with
2 tags each per write, each write in its own transaction, 300 writes per measurement, 3 measured rounds after one
warm-up, alternating order. Not through linq2db; the shapes mirror what the DAO sends.

| ms per write | 1 writer | 3 writers |
|---|---|---|
| two round trips, literals inlined (close to today's inline mode) | 18.1 | 11.8 |
| two round trips, fully parameterized | 16.4 | 10.9 |
| batch, tags as `VALUES` literals | 28.2 | 20.3 |
| batch, tags as `VALUES` parameters, fully parameterized | 22.4 | 16.3 |
| batch, tags via `OPENJSON` + `HASH JOIN`, literals inlined | 21.5 | 15.8 |
| batch, tags via `OPENJSON` + `HASH JOIN`, fully parameterized | **10.3** | **7.2** |

What drives it (`SET STATISTICS TIME ON`):

- **Compilation dominates.** Inlined literals make every command's text unique, so SQL Server compiles every
  write: about 12 ms for the journal insert alone. Stable, fully parameterized text is reused from the plan cache.
  This also applies to today's inline mode on SQL Server, independent of this experiment.
- **The join to `VALUES` is expensive to compile** (about 7 ms more per write than a plain `INSERT ... VALUES`).
- **`OPENJSON` without a join hint** was planned as a nested loop that parses the JSON once per staged row (about
  23 ms execution). `OPTION (HASH JOIN)` fixes it.

The winning combination is the same idea as PostgreSQL `UNNEST`: a fixed, small number of parameters for the tag
rows and stable SQL text. Against this raw two-round-trip shape it saves about 37-43% per write, but that shape sent
the tags as 800 parameters. Through linq2db, with both sides parameterized, the batch has no clear advantage over two round
trips on local Docker (see [Prototype](#prototype)); the saving that remains is one round trip per chunk on a real
network, which was not measured.

## Prototype

A working prototype of the change below, with linq2db's own `InsertWithOutputQueryTests` passing on SQL Server and
PostgreSQL, is in [linq2db-sqlserver-prototype](linq2db-sqlserver-prototype/README.md). Measured through linq2db,
the single batch is no clear win on local Docker: it loses with inlined literals, and once parameterized it was
about 6% faster with one writer and 25% slower with three. The slowdown is page latch contention on the last page of
the tables, made worse by `OUTPUT INTO`; with separate tables per writer it disappears (see the prototype README).

## Tags as JSON in the current two commands

Keeping two commands but sending the tag rows as one `OPENJSON` parameter was confirmed through Akka's own journal
DAO: 39-44% faster with 100-event writes and 4 tags per event, 4-7% with 2 tags, no clear difference for single events.
It needs no linq2db change. Setting `tagtable-asqueryable-tags-as-json` on this branch, off by default; details in
[akka-sqlserver-tag-json-bench](akka-sqlserver-tag-json-bench/README.md).

## A possible linq2db change

Lower `InsertWithOutputQuery` on SQL Server to a table-variable batch instead of composable DML:

1. For each data-modification CTE (a CTE whose body reads a `SqlDataModificationTable`, see
   `BasicSqlOptimizer.IsDataModificationCte`), emit `DECLARE @<cte> TABLE (<output columns>)` and render the DML
   with `OUTPUT INSERTED.<cols> INTO @<cte>`. `BuildDataModificationCteBody` already builds the output column list
   from the CTE body; `BuildCreateTableFieldType` gives the column types.
2. Render the consuming statement with references to the CTE replaced by `@<cte>`, and drop those CTEs from the
   `WITH` clause.
3. Set `IsInsertOutputQuerySupported = true` for SQL Server (`OUTPUT ... INTO` a table variable exists since
   2005). `OPENJSON` needs SQL Server 2016+ and database compatibility level 130+, so the tag source has to fall
   back (for example to table-valued parameters) below that.

Points to settle with the maintainers:

- **Semantics differ from PostgreSQL.** In PostgreSQL the consuming statement sees the target table as it was
  before the CTE ran; in SQL Server the second statement sees the newly inserted rows. Reading only the CTE output
  (the documented use) is unaffected.
- **Atomicity.** Two statements in one batch are not atomic without a transaction. Either require one (the DAO
  always has one) or wrap the batch in `SET XACT_ABORT ON` + `BEGIN TRAN`/`COMMIT` when none is active.
- **Parameter limit.** The 2,100-parameter limit applies to the whole batch, so the tag source should not be
  `VALUES` with parameters. On our side the tag source would be `OPENJSON` through `FromSql`, like `UNNEST` on
  PostgreSQL; a typed helper in linq2db (an `OpenJson<T>` table function) would make it nicer but is not required.
- **Remote serializer.** Same AST as PostgreSQL, so `LinqServiceSerializer` support from #6133 should carry over.

## Our side, independent of linq2db

- Measure the existing SQL Server inline mode against parameterized: on SQL Server, inlining literals defeats plan
  caching, which looks like a bigger cost than the round trip.
- The journal rows could also go through `OPENJSON` (one parameter for the whole chunk). The payload would need
  base64 encoding; not tried.
