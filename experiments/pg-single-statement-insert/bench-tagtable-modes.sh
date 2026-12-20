#!/usr/bin/env bash
# Median msg/s of the tagged (2 tags per event) tag-table perf specs for one database.
# Usage: bench-tagtable-modes.sh <postgres|sqlserver|sqlite> <outdir>
# Each spec runs in its own process (and, for PostgreSQL and SQL Server, its own container); its tests share
# that process, but every test creates its own database. Pass 2 runs the specs in reverse order.
# Persist is only run for off and the two-round-trip specs: since #617 a single tagged event takes the off
# path in every fast-path variant, so the other variants run the same code there.
# AKKA_PERSISTENCE_SQL_BENCH_ITERATIONS defaults to 21 here.
set -u
DB="$1"; OUT="$2"
export AKKA_PERSISTENCE_SQL_BENCH_ITERATIONS="${AKKA_PERSISTENCE_SQL_BENCH_ITERATIONS:-21}"
PASSES="${PASSES:-1 2}"
TESTS="${TESTS:-PersistAll PersistAllAsync PersistGroup100 Persist}"
mkdir -p "$OUT"
OUT="$(cd "$OUT" && pwd -W 2>/dev/null || pwd)"
cd "$(git -C "$(dirname "$0")" rev-parse --show-toplevel)"
BENCH=src/Akka.Persistence.Sql.Benchmark.Tests/Akka.Persistence.Sql.Benchmark.Tests.csproj
case "$DB" in
  postgres)
    PREFIX=PostgreSql.PostgreSqlSqlTagTable
    SPECS=("" AsQueryable AsQueryableSingleStatement AsQueryableSingleStatementUnnest
           AsQueryableParameterized AsQueryableParameterizedSingleStatement AsQueryableParameterizedSingleStatementUnnest) ;;
  sqlserver)
    PREFIX=SqlServer.SqlServerLinq2DbTagTable
    SPECS=("" AsQueryable AsQueryableTagsAsJson AsQueryableParameterized AsQueryableParameterizedTagsAsJson) ;;
  sqlite)
    PREFIX=Sqlite.MsSqliteLinq2DbTagTable
    SPECS=("" AsQueryable AsQueryableParameterized) ;;
  *) echo "unknown database: $DB" >&2; exit 2 ;;
esac
PERSIST_SPECS=" Off AsQueryable AsQueryableParameterized "
SUM="$OUT/$DB.txt"; : > "$SUM"
for pass in $PASSES; do
  order=("${SPECS[@]}")
  if [ "$pass" = 2 ]; then
    order=(); for (( i=${#SPECS[@]}-1; i>=0; i-- )); do order+=("${SPECS[$i]}"); done
  fi
  for spec in "${order[@]}"; do
    name="${spec:-Off}"
    cls="Akka.Persistence.Sql.Benchmark.Tests.$PREFIX${spec}TaggedJournalPerfSpec"
    filter=""; tests=""
    for test in $TESTS; do
      if [ "$test" = Persist ] && [[ "$PERSIST_SPECS" != *" $name "* ]]; then continue; fi
      filter="${filter:+$filter|}FullyQualifiedName=$cls.PersistenceActor_performance_must_measure_$test"
      tests="$tests $test"
    done
    trx="$DB.$name.$pass.trx"
    dotnet test "$BENCH" -c Release --no-build --filter "$filter" \
      --logger "trx;LogFileName=$trx" --results-directory "$OUT" > "$OUT/$DB.$name.$pass.log" 2>&1
    status=$?
    # Group tests report the total of all actors on the same line.
    python -I - "$OUT/$trx" "$pass" "$name" "$tests" "$status" <<'PY' | tee -a "$SUM"
import re, sys, xml.etree.ElementTree as ET
path, run, spec, tests, status = sys.argv[1:]
found = {}
try:
    ns = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
    for r in ET.parse(path).getroot().iterfind(".//t:UnitTestResult", ns):
        test = r.get("testName").rsplit("_measure_", 1)[-1]
        out = r.findtext(".//t:StdOut", "", ns)
        lines = [l for l in out.splitlines() if re.search(r"Median (total )?throughput", l)]
        if r.get("outcome") == "Passed" and lines:
            found[test] = re.findall(r"([\d.]+) msg/s", lines[-1])[-1] + " msg/s"
except Exception as e:
    print(f"# could not read {path}: {e}", file=sys.stderr)
for test in tests.split():
    print(f"{test}|{run}|{spec}|{found.get(test, f'FAILED ({status})')}")
PY
  done
done
