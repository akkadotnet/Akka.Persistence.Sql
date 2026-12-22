# SQL Server: tag rows as one JSON parameter

Compares three ways to send the tag rows of the `tagtable-asqueryable-insert-mode` fast path, through the real
journal DAO (write queue, transaction, default tables and indexes). It keeps two commands and needs no linq2db change.

| Tag rows as | Setting |
|---|---|
| literals (default) | `prefer-parameters-on-multirow-insert = false` |
| parameters | `prefer-parameters-on-multirow-insert = true` |
| JSON | `tagtable-asqueryable-tags-as-json = on` (experimental, this branch, off by default) |

Measured 2026-12-19 and 2026-12-20: SQL Server 2022 in Docker on the client machine, pre-sized user database with
simple recovery, 100-byte payloads, default DAO settings (`batch-size` 100, `parallelism` 3), linq2db 6.7.0-dev.27212.
Tables emptied before each measurement, variant order rotated, rows and tags checked after each one.

Microseconds per event, median of 10 rounds (20 for the last row). The change is the median round-by-round difference
between JSON and literals:

| Workload | Mode | Literals | Parameters | JSON | JSON vs literals | Rounds JSON won |
|---|---|---|---|---|---|---|
| 1 client, 1 event, 2 tags | inline | 5580 | 5131 | 4539 | no difference | 5/10 |
| | parameterized | 4572 | 4380 | 5548 | within noise (4% slower) | 2/10 |
| 1 client, 10 events, 2 tags | inline | 459 | 460 | 452 | 1% faster | 6/10 |
| | parameterized | 480 | 462 | 462 | 3% faster | 9/10 |
| 1 client, 100 events, 2 tags | inline | 157 | 216 | 147 | 6% faster | 10/10 |
| | parameterized | 201 | 260 | 193 | 5% faster | 10/10 |
| 3 clients, 100 events, 2 tags | inline | 65 | 82 | 62 | 4% faster | 8/10 |
| | parameterized | 75 | 100 | 71 | 7% faster | 10/10 |
| 3 clients, 100 events, 4 tags | inline | 155 | 290 | 94 | **39% faster** | 10/10 |
| | parameterized | 172 | 292 | 97 | **44% faster** | 10/10 |
| 300 clients, 1 event, 2 tags | inline | 236 | 284 | 230 | 4% faster | 16/20 |
| | parameterized | 97 | 144 | 91 | 2% faster, within noise | 12/20 |

The single-event rows drifted between about 4 and 7.5 ms during the run, so their medians are not comparable; the
round-by-round change is.

- The gain grows with the number of tag rows in a command. Other tag counts, and tags per event beyond 4, were not measured.
- `prefer-parameters-on-multirow-insert = true` was 25-90% slower than the default on the 100-event workloads.
- The likely reason JSON wins: its SQL text never changes, so there are 2 cached plans (`nvarchar(4000)` and
  `nvarchar(max)`), while literals give new text for every write. Its execution alone uses more CPU than literals.
- Column width in the `OPENJSON` schema matters little: 5.8 ms with `nvarchar(4000)` and 5.5 ms with the exact widths
  for 200 rows (1,000 runs each, raw SQL). The wide columns are kept so that an over-long tag fails as
  a truncation instead of becoming `NULL` (covered by a test).
- 300 clients, first run (10 rounds): JSON looked 15% slower in `parameterized` mode. The 20-round rerun did not
  confirm it. Time follows how the write queue groups the events: about 730 requests per run with full batches, about
  1,390 with many partial ones, for every tag style. With full batches JSON took 88 and literals 95. `inline` was
  in the partial pattern almost every time; why is not known.

Not measured: a real network, other SQL Server versions, the row-by-row path (`insert-mode = off`, the default),
which sends tags the same way as literals here.

Run: `dotnet run -c Release -- "<connection string>" <rounds> [scenario name filter]`. Needs an empty database it can
create tables in.
