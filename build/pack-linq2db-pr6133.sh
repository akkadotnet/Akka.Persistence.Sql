#!/usr/bin/env bash
# Builds linq2db from linq2db/linq2db#6133 (InsertWithOutputQuery, PostgreSQL) and packs it as
# linq2db 6.6.0-pr6133 into .local-packages/, which NuGet.Config lists as a package source.
#
# Experiment only: #6133 is unreleased and stacked on #6111 and #5673.
#
# Usage: build/pack-linq2db-pr6133.sh [work-dir]
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
WORK_DIR="${1:-$REPO_ROOT/.local-packages/src}"
BRANCH="feature/5717-dml-output-as-source"
COMMIT="72b8d8eaa4c9862ca1027348389ab680454b6d88"

mkdir -p "$WORK_DIR"
if [ ! -d "$WORK_DIR/linq2db/.git" ]; then
  git -c core.longpaths=true clone --depth 50 --branch "$BRANCH" https://github.com/linq2db/linq2db.git "$WORK_DIR/linq2db"
fi

cd "$WORK_DIR/linq2db"
git config core.longpaths true
git fetch --depth 50 origin "$BRANCH"
git checkout --quiet "$COMMIT"

# Version must stay numeric for assembly versions; only the package version gets the suffix.
# linq2db depends on linq2db.Analyzers (packed from LinqToDB.Analyzers.CodeFixes) of the same version.
for project in Source/LinqToDB.Analyzers.CodeFixes/LinqToDB.Analyzers.CodeFixes.csproj Source/LinqToDB/LinqToDB.csproj; do
  dotnet pack "$project" -c Release -p:PackageVersion=6.6.0-pr6133 -o "$REPO_ROOT/.local-packages"
done
