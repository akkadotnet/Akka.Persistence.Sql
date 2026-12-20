# Tag-table insert modes compared with `off`, per database (2026-12-20)

Tagged perf specs (2 tags per event, `CmdEventTagger`), run with
[bench-tagtable-modes.sh](bench-tagtable-modes.sh): `AKKA_PERSISTENCE_SQL_BENCH_ITERATIONS=21`, median msg/s, each
result from its own process (and container), pass 2 in reverse spec order. One database at a time, nothing else
running. linq2db 6.7.0-dev.27212, branch `experiment/pg-insert-output-cte` at `461d097`.

Ratios use the average of both passes; multiples (×) against `off`, percentages against two round trips. Compare
within one table only: the 21-iteration runs do not match 101-iteration runs, and the containers differ (SQL Server
runs as the Express edition in the test container, PostgreSQL in Docker, SQLite in memory).

`off` = `tagtable-asqueryable-insert-mode = off`, the default: one `InsertWithInt64Identity` per tagged row, then a
tag BulkCopy. MySQL is not included because the AsQueryable modes do not apply to it.

## SQLite

**SQLite** (msg/s, run 1 / run 2)

| Test | off | inline | parameterized | inline vs off | parameterized vs off |
|---|---|---|---|---|---|
| PersistAll | 5,864 / 5,966 | 14,588 / 13,110 | 9,809 / 10,010 | 2.3× | 1.68× |
| PersistAllAsync | 8,204 / 8,541 | 7,580 / 7,695 | 6,227 / 7,077 | 0.91× | 0.79× |
| PersistGroup100 (total) | 5,941 / 5,735 | 4,107 / 4,592 | 4,491 / 4,288 | 0.75× | 0.75× |
| Persist | 6,365 / 6,002 | 3,736 / 4,416 | 4,666 / 4,131 | 0.66× | 0.71× |
## PostgreSQL

**PostgreSQL, inline** (msg/s, run 1 / run 2)

| Test | off | two trips | single, `VALUES` | single, `UNNEST` | two trips vs off | single, `VALUES` vs off | single, `UNNEST` vs off | single, `VALUES` vs two trips | single, `UNNEST` vs two trips |
|---|---|---|---|---|---|---|---|---|---|
| PersistAll | 1,485 / 1,516 | 7,397 / 7,559 | 6,253 / 6,181 | 8,691 / 8,810 | 5.0× | 4.1× | 5.8× | −17% | +17% |
| PersistAllAsync | 1,625 / 1,636 | 4,015 / 4,335 | 2,695 / 2,693 | 6,399 / 5,560 | 2.6× | 1.65× | 3.7× | −35% | +43% |
| PersistGroup100 (total) | 917 / 901 | 1,666 / 1,668 | 5,034 / 5,029 | 8,407 / 8,450 | 1.83× | 5.5× | 9.3× | +202% | +406% |
| Persist | 437 / 427 | 412 / 403 | 499 / 471 | 489 / 480 | 0.94× | 1.12× | 1.12× | +19% | +19% |

**PostgreSQL, parameterized** (msg/s, run 1 / run 2)

| Test | off | two trips | single, `VALUES` | single, `UNNEST` | two trips vs off | single, `VALUES` vs off | single, `UNNEST` vs off | single, `VALUES` vs two trips | single, `UNNEST` vs two trips |
|---|---|---|---|---|---|---|---|---|---|
| PersistAll | 1,485 / 1,516 | 6,285 / 6,712 | 5,006 / 5,066 | 7,944 / 8,055 | 4.3× | 3.4× | 5.3× | −23% | +23% |
| PersistAllAsync | 1,625 / 1,636 | 3,324 / 3,326 | 1,515 / 1,514 | 4,171 / 4,370 | 2.0× | 0.93× | 2.6× | −54% | +28% |
| PersistGroup100 (total) | 917 / 901 | 1,666 / 1,664 | 4,166 / 3,785 | 6,984 / 6,954 | 1.83× | 4.4× | 7.7× | +139% | +319% |
| Persist | 437 / 427 | 425 / 405 | 505 / 476 | 498 / 477 | 0.96× | 1.13× | 1.13× | +18% | +17% |
## SQL Server

**SQL Server, inline** (msg/s, run 1 / run 2)

| Test | off | two trips | two trips, JSON tags | two trips vs off | two trips, JSON tags vs off | two trips, JSON tags vs two trips |
|---|---|---|---|---|---|---|
| PersistAll | 1,281 / 1,282 | 3,270 / 3,440 | 3,391 / 3,489 | 2.6× | 2.7× | +3% |
| PersistAllAsync | 1,227 / 1,276 | 1,953 / 1,976 | 2,419 / 2,374 | 1.57× | 1.92× | +22% |
| PersistGroup100 (total) | 1,320 / 1,284 | 3,185 / 3,088 | 3,146 / 3,133 | 2.4× | 2.4× | +0% |
| Persist | 279 / 280 | 216 / 223 | 210 / 222 | 0.79× | 0.77× | −2% |

**SQL Server, parameterized** (msg/s, run 1 / run 2)

| Test | off | two trips | two trips, JSON tags | two trips vs off | two trips, JSON tags vs off | two trips, JSON tags vs two trips |
|---|---|---|---|---|---|---|
| PersistAll | 1,281 / 1,282 | 4,124 / 4,439 | 4,336 / 4,559 | 3.3× | 3.5× | +4% |
| PersistAllAsync | 1,227 / 1,276 | 2,947 / 2,952 | 3,816 / 3,664 | 2.4× | 3.0× | +27% |
| PersistGroup100 (total) | 1,320 / 1,284 | 4,009 / 3,826 | 4,004 / 3,942 | 3.0× | 3.1× | +1% |
| Persist | 279 / 280 | 275 / 276 | 275 / 275 | 0.99× | 0.99× | −0% |

## Observations

- **SQLite (in memory):** the fast path wins only `PersistAll` (2.3× inline). It loses to `off` on
  `PersistAllAsync`, `PersistGroup100` and `Persist` (0.66-0.91×). With no network, the per-command cost of building
  the `AsQueryable` insert matters more than round trips. `Persist` is noisy here (inline pass 1: median 158 ms,
  quartiles 154-218 ms for `off`).
- **PostgreSQL:** `UNNEST` is the best variant in every test and both modes; `PersistGroup100` 9.3× `off` inline,
  7.7× parameterized. Parameterized `VALUES` loses to `off` on `PersistAllAsync` (0.93×). Same picture as the earlier
  run on the linq2db PR build.
- **SQL Server:** JSON tags help `PersistAllAsync` (+22% inline, +27% parameterized) and `PersistAll` slightly
  (+3-4%), and change nothing for `PersistGroup100` and `Persist`. Parameterized beats inline in every test. Inline
  `Persist` is 0.79× `off`; parameterized matches `off`.
