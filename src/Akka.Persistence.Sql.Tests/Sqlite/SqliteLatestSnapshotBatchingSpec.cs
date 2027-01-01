// -----------------------------------------------------------------------
//  <copyright file="SqliteLatestSnapshotBatchingSpec.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using Akka.Persistence.Sql.Tests.Common.Containers;
using Xunit;

namespace Akka.Persistence.Sql.Tests.Sqlite
{
    [Collection(nameof(SqlitePersistenceSpec))]
    public class SqliteLatestSnapshotBatchingSpec : LatestSnapshotBatchingSpecBase
    {
        public SqliteLatestSnapshotBatchingSpec(ITestOutputHelper output, SqliteContainer fixture) : base(output, fixture)
        {
        }

        // Parallel transactions would wait for the write lock of SQLite.
        protected override string Parallelism => "auto";
    }
}
