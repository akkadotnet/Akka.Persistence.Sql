// -----------------------------------------------------------------------
//  <copyright file="SqlServerLatestSnapshotBatchingSpec.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using Akka.Persistence.Sql.Tests.Common.Containers;
using Akka.Persistence.Sql.Tests.Common.Internal.Xunit;
using Xunit;

namespace Akka.Persistence.Sql.Tests.SqlServer
{
#if !DEBUG
    [SkipWindows]
#endif
    [Collection(nameof(SqlServerPersistenceSpec))]
    public class SqlServerLatestSnapshotBatchingSpec : LatestSnapshotBatchingSpecBase
    {
        public SqlServerLatestSnapshotBatchingSpec(ITestOutputHelper output, SqlServerContainer fixture) : base(output, fixture)
        {
        }

        protected override string TurkishCollationSql => "ALTER DATABASE CURRENT COLLATE Turkish_CI_AS";
    }
}
