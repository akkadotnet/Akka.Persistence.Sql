// -----------------------------------------------------------------------
//  <copyright file="MySqlPooledPayloadSpec.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using Akka.Persistence.Sql.Tests.Common.Containers;
using Xunit;
#if !DEBUG
using Akka.Persistence.Sql.Tests.Common.Internal.Xunit;
#endif

namespace Akka.Persistence.Sql.Tests.MySql;

#if !DEBUG
[SkipWindows]
#endif
[Collection(nameof(MySqlPersistenceSpec))]
public class MySqlPooledPayloadSpec(ITestOutputHelper output, MySqlContainer fixture) : PooledPayloadSpecBase(output)
{
    protected override string ProviderName => fixture.ProviderName;

    protected override string ConnectionString => fixture.ConnectionString;

    protected override bool Supported => false;

    // MySql.Data
    protected override bool CancelsCommands => false;
}
