// -----------------------------------------------------------------------
//  <copyright file="BenchmarkDatabase.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Akka.Persistence.Sql.Tests.Common.Containers;
using LinqToDB;
using LinqToDB.Async;
using LinqToDB.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using MySql.Data.MySqlClient;
using Npgsql;

namespace Akka.Persistence.Sql.Benchmarks.SnapshotLoad
{
    /// <summary>
    ///     A database the snapshot load benchmark can run against. The connection string is passed in an environment
    ///     variable, because BenchmarkDotNet runs every benchmark in a new process.
    /// </summary>
    public sealed class BenchmarkDatabase
    {
        public static readonly IReadOnlyList<BenchmarkDatabase> All =
        [
            new("sqlite", ProviderName.SQLiteMS, null, null),
            new(
                "postgresql",
                ProviderName.PostgreSQL15,
                () => new PostgreSqlContainer(),
                "SELECT COUNT(*) FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid()"),
            new(
                "sqlserver",
                ProviderName.SqlServer2022,
                () => new SqlServerContainer(),
                "SELECT COUNT(*) FROM sys.dm_exec_sessions WHERE is_user_process = 1 AND database_id = DB_ID() AND session_id <> @@SPID"),
            new(
                "mysql",
                ProviderName.MySql80MySqlData,
                () => new MySqlContainer(),
                "SELECT COUNT(*) FROM information_schema.processlist WHERE db = DATABASE() AND id <> CONNECTION_ID()"),
        ];

        private readonly Func<ITestContainer>? _createContainer;
        private readonly string? _countConnectionsSql;

        private BenchmarkDatabase(
            string name,
            string providerName,
            Func<ITestContainer>? createContainer,
            string? countConnectionsSql)
        {
            Name = name;
            Provider = providerName;
            _createContainer = createContainer;
            _countConnectionsSql = countConnectionsSql;
        }

        public string Name { get; }
        public string Provider { get; }
        public string EnvironmentVariable => $"AKKA_PERSISTENCE_SQL_BENCH_{Name.ToUpperInvariant()}";

        public string ConnectionString
            => Environment.GetEnvironmentVariable(EnvironmentVariable)
               ?? throw new InvalidOperationException($"{EnvironmentVariable} is not set. Start this benchmark with the snapshot-load command.");

        public static BenchmarkDatabase Get(string name)
            => All.FirstOrDefault(db => db.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
               ?? throw new ArgumentException($"Unknown database '{name}'. Known databases: {string.Join(", ", All.Select(db => db.Name))}");

        /// <summary>
        ///     Uses the database the environment variable points to, or starts a new one.
        /// </summary>
        public async Task<IAsyncDisposable?> StartAsync()
        {
            if (Environment.GetEnvironmentVariable(EnvironmentVariable) is not null)
                return null;

            if (_createContainer is null)
            {
                var file = new TemporaryFile();
                Environment.SetEnvironmentVariable(EnvironmentVariable, $"Data Source={file.Path}");
                await using var connection = new SqliteConnection(ConnectionString);
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "PRAGMA journal_mode = WAL";
                await command.ExecuteNonQueryAsync();
                return file;
            }

            var container = _createContainer();
            await container.InitializeAsync();
            Environment.SetEnvironmentVariable(EnvironmentVariable, container.ConnectionString);
            return container;
        }

        /// <summary>
        ///     The number of connections to the database. Pools keep the connections they opened, so after a
        ///     benchmark this is the highest number that was in use at the same time.
        /// </summary>
        public async Task<int?> CountConnectionsAsync()
        {
            if (_countConnectionsSql is null)
                return null;

            // Not pooled, so that it is never one of the connections it has to count.
            var connectionString = new DbConnectionStringBuilder { ConnectionString = ConnectionString, ["Pooling"] = "false" };
            await using var connection = new DataConnection(
                new DataOptions().UseConnectionString(Provider, connectionString.ConnectionString));
            return await connection.ExecuteAsync<int>(_countConnectionsSql);
        }

        public async Task DropTableAsync(string table)
        {
            await using var connection = new DataConnection(new DataOptions().UseConnectionString(Provider, ConnectionString));
            await connection.DropTableAsync<object>(table, tableOptions: TableOptions.DropIfExists);
        }

        public static void ClearPools()
        {
            SqliteConnection.ClearAllPools();
            NpgsqlConnection.ClearAllPools();
            SqlConnection.ClearAllPools();
            MySqlConnection.ClearAllPools();
        }

        private sealed class TemporaryFile : IAsyncDisposable
        {
            public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"snapshot-load-{Guid.NewGuid():N}.db");

            public ValueTask DisposeAsync()
            {
                ClearPools();
                foreach (var suffix in new[] { "", "-wal", "-shm" })
                    File.Delete(Path + suffix);
                return ValueTask.CompletedTask;
            }
        }
    }
}
