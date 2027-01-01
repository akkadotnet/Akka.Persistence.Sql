// -----------------------------------------------------------------------
//  <copyright file="SqlServerLatestSnapshotKeyTableSpec.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using System;
using System.Linq;
using System.Threading.Tasks;
using Akka.Persistence.Sql.Tests.Common.Containers;
using Akka.Persistence.Sql.Tests.Common.Internal.Xunit;
using Xunit;

namespace Akka.Persistence.Sql.Tests.SqlServer
{
#if !DEBUG
    [SkipWindows]
#endif
    [Collection(nameof(SqlServerPersistenceSpec))]
    public class SqlServerLatestSnapshotKeyTableSpec : LatestSnapshotKeyTableSpecBase
    {
        public SqlServerLatestSnapshotKeyTableSpec(ITestOutputHelper output, SqlServerContainer fixture) : base(output, fixture)
        {
        }

        protected override string KeyTableSql => "OPENJSON";

        protected override string[] CreateTableSql =>
        [
            """
            CREATE TABLE [my snapshots] (
                [the id] NVARCHAR(255) COLLATE Turkish_CI_AS NOT NULL, [the number] BIGINT NOT NULL, created DATETIME2 NOT NULL,
                snapshot VARBINARY(MAX), manifest NVARCHAR(500), serializer_id INT, PRIMARY KEY ([the id], [the number]))
            """,
        ];

        [Fact(DisplayName = "A database that behaves like SQL Server 2014 should not get statements with OPENJSON")]
        public async Task OldCompatibilityLevel()
        {
            await Execute("ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 120");
            var statements = new StatementRecorder();
            using var dao = await CreateDao(statements);
            var ids = Enumerable.Range(0, 30).Select(i => $"pid-{i}").ToArray();
            foreach (var id in ids)
                await Save(dao, id, 1);

            Assert.Equal(ids.Select(id => $"{id}@1"), await ReadAll(dao, ids));

            Assert.Contains(statements.Texts, sql => sql.Contains("UNION ALL"));
            Assert.All(statements.Texts, sql => Assert.DoesNotContain("OPENJSON", sql, StringComparison.OrdinalIgnoreCase));
        }
    }
}
