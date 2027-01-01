// -----------------------------------------------------------------------
//  <copyright file="KeyTable.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Akka.Persistence.Sql.Db;
using LinqToDB;
using LinqToDB.Data;
using LinqToDB.DataProvider.PostgreSQL;
using LinqToDB.DataProvider.SqlServer;
using LinqToDB.Internal.DataProvider.PostgreSQL;
using LinqToDB.Internal.DataProvider.SqlServer;
using LinqToDB.Mapping;

namespace Akka.Persistence.Sql.Utility
{
    /// <summary>
    ///     How a database can read a list of keys from a single parameter.
    /// </summary>
    internal enum KeyTableKind
    {
        /// <summary>
        ///     Not checked yet.
        /// </summary>
        Unknown,

        /// <summary>
        ///     Not possible, or not known to be possible. <see cref="KeyFilter"/> works everywhere.
        /// </summary>
        None,
        PostgreSqlArray,
        SqlServerJson,
        SqliteJson,
    }

    /// <summary>
    ///     A list of keys as a table to join with, sent as a single parameter. The SQL text, and so the query that
    ///     LinqToDB compiles, is then the same for any number of keys.
    /// </summary>
    /// <remarks>
    ///     Compare with <c>row.Column == key.Value</c>, in this order. SQLite uses the collation of the left side.
    /// </remarks>
    internal static class KeyTable
    {
        // OPENJSON needs SQL Server 2016, and a database that is not set to behave like an older version.
        private const int OpenJsonCompatibilityLevel = 130;

        // The longest nvarchar that is not nvarchar(max), in UTF-16 code units.
        private const int SqlServerMaxKeyLength = 4000;

        public static async Task<KeyTableKind> DetectAsync(AkkaDataConnection connection, CancellationToken token)
        {
            var provider = connection.DataProvider;

            if (provider is SqlServerDataProvider sqlServer)
            {
                if (sqlServer.Version < SqlServerVersion.v2016)
                    return KeyTableKind.None;

                // LinqToDB only looks at the compatibility level if the provider name has no version.
                var level = await connection.Context.ExecuteAsync<int?>(
                    "SELECT CAST(compatibility_level AS int) FROM sys.databases WHERE name = DB_NAME()",
                    token);
                return level >= OpenJsonCompatibilityLevel ? KeyTableKind.SqlServerJson : KeyTableKind.None;
            }

            if (provider is PostgreSQLDataProvider postgreSql)
            {
                // Version 9.2 has no LATERAL, which reading the latest row of every key needs, and 9.3 has no
                // WITH ORDINALITY. LinqToDB does not distinguish 9.3 from 9.4, so 9.4 is left out as well.
                return postgreSql.Version >= PostgreSQLVersion.v95 ? KeyTableKind.PostgreSqlArray : KeyTableKind.None;
            }

            return provider.Name.StartsWith(ProviderName.SQLite, StringComparison.OrdinalIgnoreCase)
                ? KeyTableKind.SqliteJson
                : KeyTableKind.None;
        }

        /// <summary>
        ///     False if a key could reach the database as a different key.
        /// </summary>
        /// <remarks>
        ///     Some versions of SQLite end a JSON string at a NUL character, which finds the rows of another key.
        ///     JSON also has no way to keep half of a surrogate pair, which is read here as U+FFFD.
        ///     <see cref="Create"/> casts the keys on SQL Server, which cuts off longer ones.
        /// </remarks>
        public static bool CanContain(KeyTableKind kind, IEnumerable<string> keys)
            => kind switch
            {
                KeyTableKind.PostgreSqlArray => true,
                KeyTableKind.SqlServerJson => keys.All(static key => key.Length <= SqlServerMaxKeyLength && IsKeptByJson(key)),
                KeyTableKind.SqliteJson => keys.All(IsKeptByJson),
                _ => false,
            };

        private static bool IsKeptByJson(string key)
            => !key.EnumerateRunes().Any(static rune => rune.Value is 0 or 0xFFFD);

        public static IQueryable<KeyTableRow> Create(
            AkkaDataConnection connection,
            KeyTableKind kind,
            IReadOnlyList<string> keys)
        {
            var context = connection.Context;
            switch (kind)
            {
                case KeyTableKind.PostgreSqlArray:
                    var array = keys.ToArray();
                    return context
                        .UnnestWithOrdinality(array)
                        .Select(key => new KeyTableRow { Position = key.Index - 1, Value = key.Value });

                case KeyTableKind.SqlServerJson:
                {
                    // The values are nvarchar(max). Without the cast, SQL Server can not go straight to the latest
                    // row of a key, and reads and sorts all of them. Sql.Convert is left out by LinqToDB here.
                    var json = JsonSerializer.Serialize(keys);
                    return SqlFn
                        .OpenJson(context, json)
                        .Select(key => new KeyTableRow
                        {
                            Position = SqlFn.Cast(key.Key, SqlType.BigInt)!.Value,
                            Value = SqlFn.Cast(key.Value, SqlType.NVarChar(SqlServerMaxKeyLength))!,
                        });
                }

                case KeyTableKind.SqliteJson:
                {
                    var json = JsonSerializer.Serialize(keys);
                    return context.FromSql<KeyTableRow>($"json_each({json})");
                }

                default:
                    throw new ArgumentOutOfRangeException(nameof(kind), kind, "This database can not read keys from one parameter.");
            }
        }
    }

    // The column names are those of json_each.
    internal sealed class KeyTableRow
    {
        /// <summary>
        ///     Index of the key in the list. Which keys are equal is up to the collation of the database, so a row
        ///     that was found for a key can contain a different string.
        /// </summary>
        [Column("key")]
        public long Position { get; set; }

        [Column("value", CanBeNull = false)]
        public string Value { get; set; } = string.Empty;
    }
}
