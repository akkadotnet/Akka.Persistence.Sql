# Tag-table insert modes compared with `off`, per database (2026-12-20)

Tagged perf specs (2 tags per event, `CmdEventTagger`), run with
[bench-tagtable-modes.sh](bench-tagtable-modes.sh): `AKKA_PERSISTENCE_SQL_BENCH_ITERATIONS=21`, median msg/s, each
result from its own process (and container), pass 2 in reverse spec order. One database at a time, nothing else
running. linq2db 6.7.0-dev.27212, branch `experiment/pg-insert-output-cte` after merging `dev` (`f7cda1b`, which
includes #617 and #615).

Ratios use the average of both passes; multiples (×) against `off`, percentages against two round trips. Compare
within one table only: the 21-iteration runs do not match 101-iteration runs, and the setups differ (SQL Server
runs as the Express edition in the test container, PostgreSQL in Docker, SQLite in memory).

`off` = `tagtable-asqueryable-insert-mode = off`, the default: one `InsertWithInt64Identity` per tagged row, then a
tag BulkCopy. Since #617 a write of one tagged event takes that path in every mode, so `Persist` runs the same code
in every column. MySQL is not included because the AsQueryable modes do not apply to it.

## SQLite

**SQLite** (msg/s, run 1 / run 2)

| Test | off | inline | parameterized | inline vs off | parameterized vs off |
|---|---|---|---|---|---|
| PersistAll | 6,189 / 5,999 | 13,577 / 13,838 | 11,231 / 10,336 | 2.2× | 1.77× |
| PersistAllAsync | 7,986 / 6,419 | 7,986 / 7,861 | 6,723 / 7,377 | 1.10× | 0.98× |
| PersistGroup100 (total) | 5,042 / 5,534 | 5,001 / 4,994 | 5,226 / 5,684 | 0.95× | 1.03× |
| Persist | 4,924 / 5,218 | 4,650 / 5,437 | 5,250 / 4,939 | 0.99× | 1.00× |
## PostgreSQL

**PostgreSQL, inline** (msg/s, run 1 / run 2)

| Test | off | two trips | single, `VALUES` | single, `UNNEST` | two trips vs off | single, `VALUES` vs off | single, `UNNEST` vs off | single, `VALUES` vs two trips | single, `UNNEST` vs two trips |
|---|---|---|---|---|---|---|---|---|---|
| PersistAll | 1,514 / 1,549 | 7,298 / 7,584 | 6,086 / 6,334 | 8,589 / 9,070 | 4.9× | 4.1× | 5.8× | −17% | +19% |
| PersistAllAsync | 1,546 / 1,581 | 3,966 / 3,583 | 2,674 / 2,457 | 5,951 / 6,341 | 2.4× | 1.64× | 3.9× | −32% | +63% |
| PersistGroup100 (total) | 917 / 838 | 1,664 / 1,645 | 4,457 / 4,486 | 7,246 / 7,111 | 1.89× | 5.1× | 8.2× | +170% | +334% |
| Persist | 411 / 419 | 412 / 419 | 416 / 417 | 418 / 415 | 1.00× | 1.00× | 1.00× | +0% | +0% |

**PostgreSQL, parameterized** (msg/s, run 1 / run 2)

| Test | off | two trips | single, `VALUES` | single, `UNNEST` | two trips vs off | single, `VALUES` vs off | single, `UNNEST` vs off | single, `VALUES` vs two trips | single, `UNNEST` vs two trips |
|---|---|---|---|---|---|---|---|---|---|
| PersistAll | 1,514 / 1,549 | 6,809 / 6,926 | 5,079 / 5,178 | 8,091 / 8,228 | 4.5× | 3.3× | 5.3× | −25% | +19% |
| PersistAllAsync | 1,546 / 1,581 | 3,287 / 3,221 | 1,512 / 1,498 | 4,200 / 3,909 | 2.1× | 0.96× | 2.6× | −54% | +25% |
| PersistGroup100 (total) | 917 / 838 | 1,646 / 1,641 | 3,623 / 3,517 | 6,501 / 6,329 | 1.87× | 4.1× | 7.3× | +117% | +290% |
| Persist | 411 / 419 | 408 / 417 | 407 / 407 | 413 / 398 | 0.99× | 0.98× | 0.98× | −1% | −2% |
## SQL Server

**SQL Server, inline** (msg/s, run 1 / run 2)

| Test | off | two trips | two trips, JSON tags | two trips vs off | two trips, JSON tags vs off | two trips, JSON tags vs two trips |
|---|---|---|---|---|---|---|
| PersistAll | 1,254 / 1,255 | 3,151 / 3,297 | 3,252 / 3,261 | 2.6× | 2.6× | +1% |
| PersistAllAsync | 1,217 / 1,253 | 1,880 / 1,931 | 2,291 / 2,289 | 1.54× | 1.85× | +20% |
| PersistGroup100 (total) | 1,291 / 1,288 | 3,160 / 3,210 | 3,168 / 3,255 | 2.5× | 2.5× | +1% |
| Persist | 272 / 280 | 278 / 279 | 277 / 269 | 1.01× | 0.99× | −2% |

**SQL Server, parameterized** (msg/s, run 1 / run 2)

| Test | off | two trips | two trips, JSON tags | two trips vs off | two trips, JSON tags vs off | two trips, JSON tags vs two trips |
|---|---|---|---|---|---|---|
| PersistAll | 1,254 / 1,255 | 4,235 / 4,255 | 4,356 / 4,345 | 3.4× | 3.5× | +2% |
| PersistAllAsync | 1,217 / 1,253 | 2,822 / 2,842 | 3,381 / 3,406 | 2.3× | 2.7× | +20% |
| PersistGroup100 (total) | 1,291 / 1,288 | 3,602 / 3,798 | 3,964 / 4,035 | 2.9× | 3.1× | +8% |
| Persist | 272 / 280 | 279 / 279 | 278 / 279 | 1.01× | 1.01× | −0% |

## Observations

- **#617 removed the `Persist` losses.** Before the merge: SQLite 0.66-0.71× `off`, SQL Server inline 0.79×.
  Now every `Persist` cell is 0.98-1.01× `off`. The PostgreSQL single-statement variants lost their earlier
  +12% on `Persist` for the same reason: they no longer run there.
- **SQLite (in memory):** the fast path wins clearly only on `PersistAll` (2.2× inline, 1.77× parameterized). The
  other tests are level with `off` (0.95-1.10×); before the merge `PersistAllAsync` and `PersistGroup100` were
  0.75-0.91×.
- **PostgreSQL:** `UNNEST` is the best variant in every multi-event test and both modes, up to 8.2× `off` on
  `PersistGroup100`. Parameterized `VALUES` is still slightly below `off` on `PersistAllAsync` (0.96×).
- **SQL Server:** JSON tags give +20% on `PersistAllAsync` in both modes, +8% on parameterized `PersistGroup100`,
  and +1-2% elsewhere. Parameterized beats inline in every multi-event test.
- Outside `Persist`, the same specs moved by -15% to +6% against the run before the merge (PostgreSQL
  `PersistGroup100` single-statement variants 8-15% lower). That is within the run-to-run spread seen before.

## Method note

A variant of the script that ran all four tests of a spec in one shared process (to save container start-up) was
tried and discarded: it inflated some results, e.g. SQLite `off` `PersistAll` about 22,700 msg/s against about
6,100 with one process per test. Why is not known.

The run before the merge (same script, `461d097`) is in this file's git history (`5947b85`).
