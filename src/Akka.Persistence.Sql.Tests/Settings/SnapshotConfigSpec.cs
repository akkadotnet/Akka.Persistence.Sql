// -----------------------------------------------------------------------
//  <copyright file="SnapshotConfigSpec.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using System;
using LinqToDB;
using System.Data;
using Akka.Configuration;
using Akka.Persistence.Sql.Config;
using Akka.Persistence.Sql.Extensions;
using Akka.Persistence.Sql.Snapshot;
using Xunit;

namespace Akka.Persistence.Sql.Tests.Settings
{
    public class SnapshotConfigSpec
    {
        private readonly Configuration.Config _defaultConfig;

        public SnapshotConfigSpec()
            => _defaultConfig = SqlPersistence.DefaultConfiguration;

        [Fact(DisplayName = "Default snapshot HOCON config should contain default values")]
        public void DefaultJournalHoconConfigTest()
        {
            var snapshot = _defaultConfig.GetConfig(
                "akka.persistence.snapshot-store.sql");

            Assert.NotNull(snapshot);

            var stringType = snapshot.GetString("class");
            var type = Type.GetType(stringType);
            Assert.Equal(typeof(SqlSnapshotStore), type);

            Assert.Equal("akka.persistence.dispatchers.default-plugin-dispatcher", snapshot.GetString("plugin-dispatcher"));
            Assert.Empty(snapshot.GetString("connection-string", "invalid") ?? string.Empty);
            Assert.Empty(snapshot.GetString("provider-name", "invalid") ?? string.Empty);
            Assert.True(snapshot.GetBoolean("use-clone-connection"));
            Assert.Equal("default", snapshot.GetString("table-mapping", "invalid"));
            Assert.Empty(snapshot.GetString("serializer", "invalid") ?? string.Empty);
            Assert.Equal("Akka.Persistence.Sql.Snapshot.ByteArraySnapshotDao, Akka.Persistence.Sql", snapshot.GetString("dao", "invalid"));
            Assert.True(snapshot.GetBoolean("auto-initialize"));
            Assert.True(snapshot.GetBoolean("warn-on-auto-init-fail"));
            Assert.Equal(IsolationLevel.Unspecified, snapshot.GetIsolationLevel("read-isolation-level"));
            Assert.Equal(IsolationLevel.Unspecified, snapshot.GetIsolationLevel("write-isolation-level"));

            var snapshotConfig = snapshot.GetConfig("default");
            Assert.NotNull(snapshotConfig);
            Assert.Empty(snapshotConfig.GetString("schema-name", "invalid") ?? string.Empty);

            var table = snapshotConfig.GetConfig("snapshot");
            Assert.Equal("snapshot", table.GetString("table-name", "invalid"));
        }

        [Fact(DisplayName = "Latest snapshot batching should be read from HOCON and kept by WithDataOptions")]
        public void LatestSnapshotBatchingTest()
        {
            var defaults = _defaultConfig.GetConfig("akka.persistence.snapshot-store.sql");
            var batching = new SnapshotConfig(defaults).LatestSnapshotBatching;
            Assert.True(batching.Enabled);
            Assert.Null(batching.Parallelism);
            Assert.Equal(1, batching.ParallelismFor(isSqlite: true));
            Assert.Equal(8, batching.ParallelismFor(isSqlite: false));
            Assert.Equal(25, batching.BatchSize);

            var custom = ConfigurationFactory
                .ParseString("latest-snapshot-batching { enabled = off, parallelism = 3, batch-size = 7 }")
                .WithFallback(defaults);
            batching = new SnapshotConfig(custom).WithDataOptions(new DataOptions()).LatestSnapshotBatching;
            Assert.False(batching.Enabled);
            Assert.Equal(3, batching.Parallelism);
            Assert.Equal(3, batching.ParallelismFor(isSqlite: true));
            Assert.Equal(3, batching.ParallelismFor(isSqlite: false));
            Assert.Equal(7, batching.BatchSize);

            var invalid = ConfigurationFactory
                .ParseString("latest-snapshot-batching.parallelism = 0")
                .WithFallback(defaults);
            Assert.Throws<ArgumentOutOfRangeException>(() => new SnapshotConfig(invalid));

            invalid = ConfigurationFactory
                .ParseString("latest-snapshot-batching.parallelism = many")
                .WithFallback(defaults);
            Assert.Throws<ArgumentException>(() => new SnapshotConfig(invalid));
        }

        [Fact(DisplayName = "Default snapshot config should contain default values")]
        public void DefaultSnapshotConfigTest()
        {
            var snapshotHocon = _defaultConfig.GetConfig(
                "akka.persistence.snapshot-store.sql");

            Assert.NotNull(snapshotHocon);

            var snapshot = new SnapshotConfig(snapshotHocon);

            // assert default values
            AssertDefaultSnapshotConfig(snapshot);

            var tableConfig = snapshot.TableConfig;
            Assert.Empty(tableConfig.SchemaName ?? string.Empty);
            Assert.Equal("snapshot", tableConfig.SnapshotTable.Name);

            // assert default snapshot column names
            var snapshotColumns = tableConfig.SnapshotTable.ColumnNames;
            Assert.Equal("persistence_id", snapshotColumns.PersistenceId);
            Assert.Equal("sequence_number", snapshotColumns.SequenceNumber);
            Assert.Equal("created", snapshotColumns.Created);
            Assert.Equal("snapshot", snapshotColumns.Snapshot);
            Assert.Equal("manifest", snapshotColumns.Manifest);
            Assert.Equal("serializer_id", snapshotColumns.SerializerId);
        }

        [Fact(DisplayName = "Snapshot config with SqlServer compatibility should contain correct column names")]
        public void SqlServerSnapshotConfigTest()
        {
            var snapshotHocon = ConfigurationFactory
                .ParseString("akka.persistence.snapshot-store.sql.table-mapping = sql-server")
                .WithFallback(_defaultConfig)
                .GetConfig("akka.persistence.snapshot-store.sql");

            Assert.NotNull(snapshotHocon);

            var snapshot = new SnapshotConfig(snapshotHocon);

            // assert default values
            AssertDefaultSnapshotConfig(snapshot);

            var tableConfig = snapshot.TableConfig;
            Assert.Equal("dbo", tableConfig.SchemaName);
            Assert.Equal("SnapshotStore", tableConfig.SnapshotTable.Name);

            // assert default snapshot column names
            var snapshotColumns = tableConfig.SnapshotTable.ColumnNames;
            Assert.Equal("PersistenceId", snapshotColumns.PersistenceId);
            Assert.Equal("SequenceNr", snapshotColumns.SequenceNumber);
            Assert.Equal("Timestamp", snapshotColumns.Created);
            Assert.Equal("Snapshot", snapshotColumns.Snapshot);
            Assert.Equal("Manifest", snapshotColumns.Manifest);
            Assert.Equal("SerializerId", snapshotColumns.SerializerId);
        }

        [Fact(DisplayName = "Snapshot config with Sqlite compatibility should contain correct column names")]
        public void SqliteSnapshotConfigTest()
        {
            var snapshotHocon = ConfigurationFactory
                .ParseString("akka.persistence.snapshot-store.sql.table-mapping = sqlite")
                .WithFallback(_defaultConfig)
                .GetConfig("akka.persistence.snapshot-store.sql");

            Assert.NotNull(snapshotHocon);

            var snapshot = new SnapshotConfig(snapshotHocon);

            // assert default values
            AssertDefaultSnapshotConfig(snapshot);

            var tableConfig = snapshot.TableConfig;
            Assert.Empty(tableConfig.SchemaName ?? string.Empty);
            Assert.Equal("snapshot", tableConfig.SnapshotTable.Name);

            // assert default snapshot column names
            var snapshotColumns = tableConfig.SnapshotTable.ColumnNames;
            Assert.Equal("persistence_id", snapshotColumns.PersistenceId);
            Assert.Equal("sequence_nr", snapshotColumns.SequenceNumber);
            Assert.Equal("created_at", snapshotColumns.Created);
            Assert.Equal("payload", snapshotColumns.Snapshot);
            Assert.Equal("manifest", snapshotColumns.Manifest);
            Assert.Equal("serializer_id", snapshotColumns.SerializerId);
        }

        [Fact(DisplayName = "Snapshot config with PostgreSql compatibility should contain correct column names")]
        public void PostgreSqlSnapshotConfigTest()
        {
            var snapshotHocon = ConfigurationFactory
                .ParseString("akka.persistence.snapshot-store.sql.table-mapping = postgresql")
                .WithFallback(_defaultConfig)
                .GetConfig("akka.persistence.snapshot-store.sql");

            Assert.NotNull(snapshotHocon);

            var snapshot = new SnapshotConfig(snapshotHocon);

            // assert default values
            AssertDefaultSnapshotConfig(snapshot);

            var tableConfig = snapshot.TableConfig;
            Assert.Equal("public", tableConfig.SchemaName);
            Assert.Equal("snapshot_store", tableConfig.SnapshotTable.Name);

            // assert default snapshot column names
            var snapshotColumns = tableConfig.SnapshotTable.ColumnNames;
            Assert.Equal("persistence_id", snapshotColumns.PersistenceId);
            Assert.Equal("sequence_nr", snapshotColumns.SequenceNumber);
            Assert.Equal("created_at", snapshotColumns.Created);
            Assert.Equal("payload", snapshotColumns.Snapshot);
            Assert.Equal("manifest", snapshotColumns.Manifest);
            Assert.Equal("serializer_id", snapshotColumns.SerializerId);
        }

        [Fact(DisplayName = "Snapshot config with MySql compatibility should contain correct column names")]
        public void MySqlSnapshotConfigTest()
        {
            var snapshotHocon = ConfigurationFactory
                .ParseString("akka.persistence.snapshot-store.sql.table-mapping = mysql")
                .WithFallback(_defaultConfig)
                .GetConfig("akka.persistence.snapshot-store.sql");

            Assert.NotNull(snapshotHocon);

            var snapshot = new SnapshotConfig(snapshotHocon);

            // assert default values
            AssertDefaultSnapshotConfig(snapshot);

            var tableConfig = snapshot.TableConfig;
            Assert.Empty(tableConfig.SchemaName ?? string.Empty);
            Assert.Equal("snapshot_store", tableConfig.SnapshotTable.Name);

            // assert default snapshot column names
            var snapshotColumns = tableConfig.SnapshotTable.ColumnNames;
            Assert.Equal("persistence_id", snapshotColumns.PersistenceId);
            Assert.Equal("sequence_nr", snapshotColumns.SequenceNumber);
            Assert.Equal("created_at", snapshotColumns.Created);
            Assert.Equal("snapshot", snapshotColumns.Snapshot);
            Assert.Equal("manifest", snapshotColumns.Manifest);
            Assert.Equal("serializer_id", snapshotColumns.SerializerId);
        }

        private static void AssertDefaultSnapshotConfig(SnapshotConfig snapshot)
        {
            Assert.Empty(snapshot.ConnectionString ?? string.Empty);
            Assert.Empty(snapshot.ProviderName ?? string.Empty);
            Assert.True(snapshot.UseCloneConnection);
            Assert.Empty(snapshot.DefaultSerializer ?? string.Empty);
            Assert.Empty(snapshot.UseSharedDb ?? string.Empty);
            Assert.Equal(IsolationLevel.Unspecified, snapshot.ReadIsolationLevel);
            Assert.Equal(IsolationLevel.Unspecified, snapshot.WriteIsolationLevel);

            var pluginConfig = snapshot.PluginConfig;
            var daoType = Type.GetType(pluginConfig.Dao);
            Assert.Equal(typeof(ByteArraySnapshotDao), daoType);

            var daoConfig = snapshot.IDaoConfig;
            Assert.False(daoConfig.SqlCommonCompatibilityMode);
            Assert.Equal(0, daoConfig.Parallelism); // this is not set
        }
    }
}
