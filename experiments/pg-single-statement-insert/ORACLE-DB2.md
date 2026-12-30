# Oracle and DB2: possibilities

Neither database is supported by Akka.Persistence.Sql today. These are notes for if we add them, and for
linq2db's [#5717](https://github.com/linq2db/linq2db/issues/5717). **Nothing here has been run yet**; it is from
documentation and memory and needs checking against a real server before relying on it. A local
`datagrip/oracle:12.2.0.1-se2-directio` image exists on the dev machine; there is no DB2 image.

The goal is the same as on PostgreSQL: insert a chunk of journal rows, get each row's generated `ordering`, and
insert one tag row per (event, tag) using it, in one round trip with a fixed number of parameters.

## Oracle

Oracle has no composable DML: `RETURNING` cannot be a table source (#5717 agrees). Two directions:

### 1. A PL/SQL block with array binds (most promising)

One anonymous block per chunk, with every column bound as an array (ODP.NET array binding or
`OracleCollectionType.PLSQLAssociativeArray`), the Oracle equivalent of PostgreSQL `UNNEST`:

```sql
DECLARE
  TYPE t_ids IS TABLE OF NUMBER INDEX BY PLS_INTEGER;
  l_ordering t_ids;
BEGIN
  FORALL i IN 1 .. :row_count
    INSERT INTO journal (persistence_id, sequence_number, message, ...)
    VALUES (:pids(i), :seqs(i), :messages(i), ...)
    RETURNING ordering BULK COLLECT INTO l_ordering;

  FORALL j IN 1 .. :tag_count
    INSERT INTO journal_tags (ordering_id, persistence_id, sequence_nr, tag)
    VALUES (l_ordering(:tag_row(j)), :tag_pids(j), :tag_seqs(j), :tags(j));
END;
```

- `FORALL ... RETURNING ... BULK COLLECT INTO` returns the generated values in the order of the bound rows, so a
  tag row only needs the index of its journal row (`:tag_row`); no join back on (persistence id, sequence number).
- Parameter count is fixed per column, whatever the chunk size; Oracle's limits are on array size and memory, not
  on the number of placeholders.
- Needs identity columns (12c+) or a sequence default for `ordering`.
- To check: `FORALL` with `RETURNING BULK COLLECT INTO` on the identity column; the performance of
  `PLSQLAssociativeArray` binds against plain array binding; and whether a `BLOB` array bind behaves for larger
  payloads.

For linq2db this is not a natural fit for `InsertWithOutputQuery`: there is no table source to compose, and the
statement is procedural. It is more likely to be an Akka-side raw command, or a linq2db "bulk insert with
returned keys" API (Oracle `BulkCopy` already uses array binding) that lets a second array-bound insert use the
returned keys.

### 2. Multi-row `INSERT ... SELECT ... RETURNING`

Before 23ai, `RETURNING INTO` works for single-row `INSERT ... VALUES` and for `FORALL`, not for
`INSERT ... SELECT`. Oracle 23ai may relax this; check whether it supports `RETURNING ... BULK COLLECT INTO` for a
multi-row `INSERT ... SELECT`. Even then, the tag insert still needs PL/SQL to use the returned collection, so this
does not avoid the block.

## DB2 (LUW and z/OS)

DB2 can read a data change as a table: `SELECT ... FROM FINAL TABLE (INSERT INTO journal ...)`. linq2db already
uses `FROM NEW TABLE (...)` for identity retrieval (`DB2SqlBuilderBase`).

Things that would make the pattern work:

- **`INCLUDE` columns.** `INSERT INTO journal (...) INCLUDE (row_idx INTEGER) VALUES (..., 1), (..., 2)` carries an
  extra column through `FINAL TABLE` without storing it, so the returned rows can be matched to the input without
  joining on (persistence id, sequence number).
- **Feeding the tag insert.** #5717 says the data-change-table-reference must be the only table reference in its
  fullselect. To check whether either form is allowed:
  - `INSERT INTO journal_tags SELECT ... FROM FINAL TABLE (INSERT ...)`;
  - a `WITH` that wraps the data change, followed by `INSERT ... SELECT ... FROM cte JOIN <tags>`.

  If neither is allowed, a compound statement (`BEGIN ATOMIC ... END`) holding both inserts and a session table
  would still be one round trip.
- **Tag source.** DB2 has `UNNEST` over array types only in SQL PL; outside it, a `VALUES` list or a
  `JSON_TABLE` over one parameter (DB2 11.1+) are the options. On DB2 the `VALUES` tag source from the PostgreSQL
  experiment could be the simplest choice. That would be the one case so far for keeping it.

## Summary

| Database | One round trip possible? | Shape | Fixed parameter count for tags |
|---|---|---|---|
| PostgreSQL | yes (measured) | data-modifying CTE | `UNNEST` arrays |
| SQL Server | yes (measured) | table-variable batch | `OPENJSON` (2016+) |
| Oracle | likely | PL/SQL block, `FORALL ... RETURNING BULK COLLECT` | array binds |
| DB2 | likely, form to check | `FINAL TABLE` + `INCLUDE`, or compound SQL | `JSON_TABLE`, or `VALUES` |
