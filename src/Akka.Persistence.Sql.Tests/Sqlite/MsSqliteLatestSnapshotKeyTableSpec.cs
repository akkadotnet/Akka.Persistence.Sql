// -----------------------------------------------------------------------
//  <copyright file="MsSqliteLatestSnapshotKeyTableSpec.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using Akka.Persistence.Sql.Tests.Common.Containers;
using Xunit;

namespace Akka.Persistence.Sql.Tests.Sqlite
{
    [Collection(nameof(MsSqlitePersistenceSpec))]
    public class MsSqliteLatestSnapshotKeyTableSpec : LatestSnapshotKeyTableSpecBase
    {
        public MsSqliteLatestSnapshotKeyTableSpec(ITestOutputHelper output, MsSqliteContainer fixture) : base(output, fixture)
        {
        }

        protected override string KeyTableSql => "json_each";

        protected override string[] CreateTableSql =>
        [
            """
            CREATE TABLE "my snapshots" (
                "the id" VARCHAR(255) COLLATE NOCASE NOT NULL, "the number" INTEGER NOT NULL, created BIGINT NOT NULL,
                snapshot BLOB, manifest VARCHAR(500), serializer_id INTEGER, PRIMARY KEY ("the id", "the number"))
            """,
        ];

        // Parallel transactions would wait for the write lock of SQLite.
        protected override string Parallelism => "auto";
    }
}
