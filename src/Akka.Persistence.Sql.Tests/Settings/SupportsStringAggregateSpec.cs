// -----------------------------------------------------------------------
//  <copyright file="SupportsStringAggregateSpec.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using Akka.Persistence.Sql.Db;
using LinqToDB.Data;
using LinqToDB.DataProvider.SqlServer;
using Xunit;

namespace Akka.Persistence.Sql.Tests.Settings
{
    public class SupportsStringAggregateSpec
    {
        [Theory(DisplayName = "SQL Server versions before 2017 should not support StringAggregate")]
        [InlineData(SqlServerVersion.v2005)]
        [InlineData(SqlServerVersion.v2008)]
        [InlineData(SqlServerVersion.v2012)]
        [InlineData(SqlServerVersion.v2014)]
        [InlineData(SqlServerVersion.v2016)]
        public void SqlServerBelow2017ShouldNotSupportStringAggregate(SqlServerVersion version)
        {
            var dataProvider = SqlServerTools.GetDataProvider(version);
            using var dataConnection = new DataConnection(dataProvider, "Server=fake;Database=fake;");
            var akkaConnection = new AkkaDataConnection(LinqToDB.ProviderName.SqlServer, dataConnection);

            Assert.False(akkaConnection.SupportsStringAggregate);
        }

        [Theory(DisplayName = "SQL Server 2017 and above should support StringAggregate")]
        [InlineData(SqlServerVersion.v2017)]
        [InlineData(SqlServerVersion.v2019)]
        [InlineData(SqlServerVersion.v2022)]
        public void SqlServer2017AndAboveShouldSupportStringAggregate(SqlServerVersion version)
        {
            var dataProvider = SqlServerTools.GetDataProvider(version);
            using var dataConnection = new DataConnection(dataProvider, "Server=fake;Database=fake;");
            var akkaConnection = new AkkaDataConnection(LinqToDB.ProviderName.SqlServer, dataConnection);

            Assert.True(akkaConnection.SupportsStringAggregate);
        }

        [Fact(DisplayName = "Non-SQL Server providers should always support StringAggregate")]
        public void NonSqlServerProvidersShouldSupportStringAggregate()
        {
            // Use a PostgreSQL provider as representative non-SQL Server provider
            var dataProvider = LinqToDB.DataProvider.PostgreSQL.PostgreSQLTools.GetDataProvider(
                LinqToDB.DataProvider.PostgreSQL.PostgreSQLVersion.v15);
            using var dataConnection = new DataConnection(dataProvider, "Host=fake;Database=fake;");
            var akkaConnection = new AkkaDataConnection(LinqToDB.ProviderName.PostgreSQL15, dataConnection);

            Assert.True(akkaConnection.SupportsStringAggregate);
        }
    }
}
