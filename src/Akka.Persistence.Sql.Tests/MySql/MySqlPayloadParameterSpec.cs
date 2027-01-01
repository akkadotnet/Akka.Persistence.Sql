// -----------------------------------------------------------------------
//  <copyright file="MySqlPayloadParameterSpec.cs" company="Akka.NET Project">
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
public class MySqlPayloadParameterSpec(ITestOutputHelper output, MySqlContainer fixture) : PayloadParameterSpecBase(output)
{
    protected override string ProviderName => fixture.ProviderName;

    protected override string ConnectionString => fixture.ConnectionString;

    protected override string EmptyLiteralProblem
        => "LinqToDB writes an empty byte[] as 0x for MySQL, which is not valid SQL there.";
}
