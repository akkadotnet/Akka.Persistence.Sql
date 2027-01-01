// -----------------------------------------------------------------------
//  <copyright file="MySqlLatestSnapshotBatchingSpec.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using Akka.Persistence.Sql.Tests.Common.Containers;
using Akka.Persistence.Sql.Tests.Common.Internal.Xunit;
using Xunit;

namespace Akka.Persistence.Sql.Tests.MySql
{
#if !DEBUG
    [SkipWindows]
#endif
    [Collection(nameof(MySqlPersistenceSpec))]
    public class MySqlLatestSnapshotBatchingSpec : LatestSnapshotBatchingSpecBase
    {
        public MySqlLatestSnapshotBatchingSpec(ITestOutputHelper output, MySqlContainer fixture) : base(output, fixture)
        {
        }

        protected override string TurkishCollationSql => "ALTER DATABASE COLLATE utf8mb4_tr_0900_ai_ci";
    }
}
