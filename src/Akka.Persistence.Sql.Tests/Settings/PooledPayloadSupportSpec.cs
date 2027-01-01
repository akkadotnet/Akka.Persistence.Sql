// -----------------------------------------------------------------------
//  <copyright file="PooledPayloadSupportSpec.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using Akka.Persistence.Sql.Db;
using Xunit;

namespace Akka.Persistence.Sql.Tests.Settings;

public class PooledPayloadSupportSpec
{
    [Theory]
    [InlineData("Npgsql", 7, false)]
    [InlineData("Npgsql", 8, true)]
    [InlineData("Npgsql", 11, true)]
    [InlineData("Microsoft.Data.Sqlite", 8, false)]
    [InlineData("Microsoft.Data.Sqlite", 10, false)]
    [InlineData("Microsoft.Data.Sqlite", 11, true)]
    [InlineData("MySqlConnector", 2, true)]
    [InlineData("MySql.Data", 8, false)]
    [InlineData("Microsoft.Data.SqlClient", 7, false)]
    [InlineData("System.Data.SQLite", 1, false)]
    [InlineData(null, 0, false)]
    public void Only_tested_drivers_get_pooled_memory(string? driver, int majorVersion, bool supported)
        => Assert.Equal(supported, PooledPayloadSupport.IsSupported(driver, majorVersion));
}
