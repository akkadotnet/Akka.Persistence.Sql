// -----------------------------------------------------------------------
//  <copyright file="KeyTableSpec.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using System.Threading;
using System.Threading.Tasks;
using Akka.Persistence.Sql.Db;
using Akka.Persistence.Sql.Utility;
using LinqToDB;
using LinqToDB.Data;
using Xunit;

namespace Akka.Persistence.Sql.Tests.Utility
{
    public class KeyTableSpec
    {
        [Theory(DisplayName = "PostgreSQL versions without LATERAL or WITH ORDINALITY should not use one parameter")]
        [InlineData(ProviderName.PostgreSQL92, false)]
        [InlineData(ProviderName.PostgreSQL93, false)]
        [InlineData(ProviderName.PostgreSQL95, true)]
        [InlineData(ProviderName.PostgreSQL15, true)]
        public async Task PostgreSqlVersions(string providerName, bool supported)
        {
            // Never opened, the version is part of the provider name.
            await using var connection = new AkkaDataConnection(
                providerName,
                new DataConnection(new DataOptions().UseConnectionString(providerName, "Host=localhost")));

            var expected = supported ? KeyTableKind.PostgreSqlArray : KeyTableKind.None;
            Assert.Equal(expected, await KeyTable.DetectAsync(connection, CancellationToken.None));
        }

        [Fact(DisplayName = "Only SQL Server should have a maximum key length")]
        public void KeyLength()
        {
            string[] longest = ["a", new string('x', 4000)];
            string[] tooLong = ["a", new string('x', 4001)];

            Assert.True(KeyTable.CanContain(KeyTableKind.SqlServerJson, longest));
            Assert.False(KeyTable.CanContain(KeyTableKind.SqlServerJson, tooLong));
            Assert.True(KeyTable.CanContain(KeyTableKind.SqliteJson, tooLong));
            Assert.True(KeyTable.CanContain(KeyTableKind.PostgreSqlArray, tooLong));
        }
    }
}
