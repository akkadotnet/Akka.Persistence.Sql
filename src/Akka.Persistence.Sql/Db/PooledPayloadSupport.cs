// -----------------------------------------------------------------------
//  <copyright file="PooledPayloadSupport.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using LinqToDB.DataProvider;

namespace Akka.Persistence.Sql.Db
{
    internal static class PooledPayloadSupport
    {
        /// <summary>
        ///     Whether the driver accepts <c>ReadOnlyMemory&lt;byte&gt;</c> as a parameter value. Drivers and
        ///     versions that have not been tested count as not supported, and get a <c>byte[]</c>.
        /// </summary>
        public static bool IsSupported(IDataProvider provider)
        {
            // Never opened. Made by the provider, so that a wrapped connection does not hide the driver.
            using var connection = provider.CreateConnection(string.Empty);
            var driver = connection.GetType().Assembly.GetName();
            return IsSupported(driver.Name, driver.Version?.Major ?? 0);
        }

        internal static bool IsSupported(string? driver, int majorVersion)
            => driver switch
            {
                "Npgsql" => majorVersion >= 8,
                "Microsoft.Data.Sqlite" => majorVersion >= 11,
                "MySqlConnector" => majorVersion >= 2,

                // Microsoft.Data.SqlClient rejects it: https://github.com/dotnet/SqlClient/issues/4491
                // MySql.Data accepts it, but stores the wrong bytes.
                _ => false,
            };
    }
}
