// -----------------------------------------------------------------------
//  <copyright file="PostgreSqlPooledPayloadSpec.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using Akka.Persistence.Sql.Tests.Common.Containers;
using Xunit;
#if !DEBUG
using Akka.Persistence.Sql.Tests.Common.Internal.Xunit;
#endif

namespace Akka.Persistence.Sql.Tests.PostgreSql;

#if !DEBUG
[SkipWindows]
#endif
[Collection(nameof(PostgreSqlPersistenceSpec))]
public class PostgreSqlPooledPayloadSpec(ITestOutputHelper output, PostgreSqlContainer fixture) : PooledPayloadSpecBase(output)
{
    protected override string ProviderName => fixture.ProviderName;

    protected override string ConnectionString => fixture.ConnectionString;

    protected override bool Supported => true;
}
