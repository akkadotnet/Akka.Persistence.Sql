// -----------------------------------------------------------------------
//  <copyright file="PostgreSqlLatestSnapshotKeyTableSpec.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using System;
using System.Threading.Tasks;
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

        [Theory(DisplayName = "An id that PostgreSQL or Npgsql refuses should only fail its own reader")]
        [InlineData('\0')]
        [InlineData('\ud800')]
        public async Task RefusedId(char refused)
        {
            using var batched = await CreateDao();
            string[] saved = ["a", "b", "c", "d", "e"];
            foreach (var id in saved)
                await Save(batched, id, 1);

            for (var round = 0; round < 20; round++)
            {
                var first = ReadAll(batched, ["a", "b", "c"]);
                var failing = Read(batched, "a" + refused);
                var last = ReadAll(batched, ["d", "e"]);

                Assert.Equal(["a@1", "b@1", "c@1"], await first);
                Assert.Equal(["d@1", "e@1"], await last);
                await Assert.ThrowsAnyAsync<Exception>(() => failing);
            }
        }
    }
}
