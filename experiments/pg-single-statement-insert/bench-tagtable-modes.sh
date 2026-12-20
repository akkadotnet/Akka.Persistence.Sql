#!/usr/bin/env bash
# Median msg/s of the tagged (2 tags per event) tag-table perf specs for one database.
# Usage: bench-tagtable-modes.sh <postgres|sqlserver|sqlite> <outdir>
# Every result comes from its own process and, for PostgreSQL and SQL Server, its own container.
# Keep it that way: running a spec's tests in one shared process inflated some results (SQLite off
# PersistAll about 22,700 msg/s instead of about 6,100), so those numbers are not comparable.
# Pass 2 runs the specs in reverse order. AKKA_PERSISTENCE_SQL_BENCH_ITERATIONS defaults to 21 here.
set -u
DB="$1"; OUT="$2"
export AKKA_PERSISTENCE_SQL_BENCH_ITERATIONS="${AKKA_PERSISTENCE_SQL_BENCH_ITERATIONS:-21}"
PASSES="${PASSES:-1 2}"
TESTS="${TESTS:-PersistAll PersistAllAsync PersistGroup100 Persist}"
mkdir -p "$OUT"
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
SUM="$OUT/$DB.txt"; : > "$SUM"
for test in $TESTS; do
  for pass in $PASSES; do
    order=("${SPECS[@]}")
    if [ "$pass" = 2 ]; then
      order=(); for (( i=${#SPECS[@]}-1; i>=0; i-- )); do order+=("${SPECS[$i]}"); done
    fi
    for spec in "${order[@]}"; do
      log="$OUT/$DB.${spec:-Off}.$test.$pass.log"
      dotnet test "$BENCH" -c Release --no-build \
        --filter "FullyQualifiedName=Akka.Persistence.Sql.Benchmark.Tests.$PREFIX${spec}TaggedJournalPerfSpec.PersistenceActor_performance_must_measure_$test" \
        --logger "console;verbosity=detailed" > "$log" 2>&1
      status=$?
      # Group tests report the total of all actors on the same line.
      value=$(grep -E "Median (total )?throughput" "$log" | tail -1 | grep -oE "[0-9.]+ msg/s" | tail -1)
      if [ "$status" != 0 ] || [ -z "$value" ]; then value="FAILED ($status)"; fi
      echo "$test|$pass|${spec:-Off}|$value" | tee -a "$SUM"
    done
  done
done
