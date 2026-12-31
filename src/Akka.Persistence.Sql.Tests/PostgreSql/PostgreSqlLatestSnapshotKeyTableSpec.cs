// -----------------------------------------------------------------------
//  <copyright file="PostgreSqlLatestSnapshotKeyTableSpec.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using Akka.Persistence.Sql.Tests.Common.Containers;
using Akka.Persistence.Sql.Tests.Common.Internal.Xunit;
using Xunit;

namespace Akka.Persistence.Sql.Tests.PostgreSql
{
#if !DEBUG
    [SkipWindows]
#endif
    [Collection(nameof(PostgreSqlPersistenceSpec))]
    public class PostgreSqlLatestSnapshotKeyTableSpec : LatestSnapshotKeyTableSpecBase
    {
        public PostgreSqlLatestSnapshotKeyTableSpec(ITestOutputHelper output, PostgreSqlContainer fixture) : base(output, fixture)
        {
        }

        protected override string KeyTableSql => "UNNEST";

        protected override string[] CreateTableSql =>
        [
            "CREATE COLLATION ignore_case (provider = icu, locale = 'und-u-ks-level2', deterministic = false)",
            """
            CREATE TABLE "my snapshots" (
                "the id" VARCHAR(255) COLLATE ignore_case NOT NULL, "the number" BIGINT NOT NULL, created BIGINT NOT NULL,
                snapshot BYTEA, manifest VARCHAR(500), serializer_id INTEGER, PRIMARY KEY ("the id", "the number"))
            """,
        ];
    }
}
