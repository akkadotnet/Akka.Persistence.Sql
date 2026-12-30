// -----------------------------------------------------------------------
//  <copyright file="SnapshotSettingsSpec.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using System.Data;
using Akka.Configuration;
using Akka.Persistence.Sql.Config;
using Akka.Persistence.Sql.Extensions;
using Xunit;

namespace Akka.Persistence.Sql.Hosting.Tests
{
    public class SnapshotSettingsSpec
    {
        [Fact(DisplayName = "Default options should not override default hocon config")]
        public void DefaultOptionsTest()
        {
            var defaultConfig = ConfigurationFactory.ParseString(
                    @"
akka.persistence.snapshot-store.sql {
    connection-string = a
    provider-name = b
}")
                .WithFallback(SqlPersistence.DefaultConfiguration);

            defaultConfig = defaultConfig.GetConfig(SqlPersistence.SnapshotStoreConfigPath);

            var opt = new SqlSnapshotOptions
            {
                ConnectionString = "a",
                ProviderName = "b",
            };
            var actualConfig = opt.ToConfig().WithFallback(SqlPersistence.DefaultConfiguration);

            actualConfig = actualConfig.GetConfig(SqlPersistence.SnapshotStoreConfigPath);

            Assert.Equal(defaultConfig.GetString("connection-string"), actualConfig.GetString("connection-string"));
            Assert.Equal(defaultConfig.GetString("plugin-id"), actualConfig.GetString("plugin-id"));
            Assert.Equal(defaultConfig.GetString("provider-name"), actualConfig.GetString("provider-name"));
            Assert.Equal(defaultConfig.GetString("table-mapping"), actualConfig.GetString("table-mapping"));
            Assert.Equal(defaultConfig.GetString("serializer"), actualConfig.GetString("serializer"));
            Assert.Equal(defaultConfig.GetBoolean("auto-initialize"), actualConfig.GetBoolean("auto-initialize"));
            Assert.Equal(defaultConfig.GetIsolationLevel("read-isolation-level"), actualConfig.GetIsolationLevel("read-isolation-level"));
            Assert.Equal(defaultConfig.GetIsolationLevel("write-isolation-level"), actualConfig.GetIsolationLevel("write-isolation-level"));
            Assert.Equal(defaultConfig.GetString("default.schema-name"), actualConfig.GetString("default.schema-name"));

            var defaultSnapshotConfig = defaultConfig.GetConfig("default.snapshot");
            var actualSnapshotConfig = actualConfig.GetConfig("default.snapshot");

            Assert.Equal(defaultSnapshotConfig.GetString("table-name"), actualSnapshotConfig.GetString("table-name"));
            Assert.Equal(defaultSnapshotConfig.GetString("columns.persistence-id"), actualSnapshotConfig.GetString("columns.persistence-id"));
            Assert.Equal(defaultSnapshotConfig.GetString("columns.sequence-number"), actualSnapshotConfig.GetString("columns.sequence-number"));
            Assert.Equal(defaultSnapshotConfig.GetString("columns.created"), actualSnapshotConfig.GetString("columns.created"));
            Assert.Equal(defaultSnapshotConfig.GetString("columns.snapshot"), actualSnapshotConfig.GetString("columns.snapshot"));
            Assert.Equal(defaultSnapshotConfig.GetString("columns.manifest"), actualSnapshotConfig.GetString("columns.manifest"));
            Assert.Equal(defaultSnapshotConfig.GetString("columns.serializerId"), actualSnapshotConfig.GetString("columns.serializerId"));
        }

        [Fact(DisplayName = "Custom Options should modify default config")]
        public void ModifiedOptionsTest()
        {
            var opt = new SqlSnapshotOptions(false, "custom")
            {
                AutoInitialize = false,
                ConnectionString = "a",
                ProviderName = "b",
                Serializer = "hyperion",
                ReadIsolationLevel = IsolationLevel.Snapshot,
                WriteIsolationLevel = IsolationLevel.Snapshot,
                DatabaseOptions = new SnapshotDatabaseOptions(DatabaseMapping.SqlServer)
                {
                    SchemaName = "schema",
                    SnapshotTable = new SnapshotTableOptions
                    {
                        TableName = "aa",
                        PersistenceIdColumnName = "a",
                        SequenceNumberColumnName = "b",
                        CreatedColumnName = "c",
                        SnapshotColumnName = "d",
                        ManifestColumnName = "e",
                        SerializerIdColumnName = "f",
                    },
                },
            };

            var fullConfig = opt.ToConfig();
            var snapshotConfig = fullConfig
                .GetConfig("akka.persistence.snapshot-store.custom")
                .WithFallback(SqlPersistence.DefaultSnapshotConfiguration);
            var config = new SnapshotConfig(snapshotConfig);

            Assert.Equal("akka.persistence.snapshot-store.custom", config.PluginId);
            Assert.False(config.AutoInitialize);
            Assert.Equal("a", config.ConnectionString);
            Assert.Equal("b", config.ProviderName);
            Assert.Equal("hyperion", config.DefaultSerializer);
            Assert.Equal(IsolationLevel.Snapshot, config.ReadIsolationLevel);
            Assert.Equal(IsolationLevel.Snapshot, config.WriteIsolationLevel);

            Assert.Equal("schema", config.TableConfig.SchemaName);

            var snapshotTable = config.TableConfig.SnapshotTable;
            Assert.Equal("aa", snapshotTable.Name);
            Assert.Equal("a", snapshotTable.ColumnNames.PersistenceId);
            Assert.Equal("b", snapshotTable.ColumnNames.SequenceNumber);
            Assert.Equal("c", snapshotTable.ColumnNames.Created);
            Assert.Equal("d", snapshotTable.ColumnNames.Snapshot);
            Assert.Equal("e", snapshotTable.ColumnNames.Manifest);
            Assert.Equal("f", snapshotTable.ColumnNames.SerializerId);
        }
    }
}
