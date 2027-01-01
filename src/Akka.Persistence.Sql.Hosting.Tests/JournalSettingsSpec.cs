// -----------------------------------------------------------------------
//  <copyright file="JournalSettingsSpec.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using System;
using System.Data;
using Akka.Configuration;
using Akka.Persistence.Sql.Config;
using Akka.Persistence.Sql.Extensions;
using Akka.Persistence.Sql.Journal;
using Akka.Persistence.Sql.Journal.Dao;
using Akka.Persistence.Sql.Query;
using LanguageExt.UnitsOfMeasure;
using Xunit;

namespace Akka.Persistence.Sql.Hosting.Tests
{
    public class JournalSettingsSpec
    {
        [Fact(DisplayName = "Default options should not override default hocon config")]
        public void DefaultOptionsTest()
        {
            #region Setup
            
            var expectedConfig = ConfigurationFactory.ParseString(
                    """
                    akka.persistence.journal.sql {
                        connection-string = a
                        provider-name = b
                    }
                    akka.persistence.query.journal.sql {
                        connection-string = a
                        provider-name = b
                    }
                    """)
                .WithFallback(SqlPersistence.DefaultConfiguration)
                .WithFallback(SqlPersistence.DefaultQueryConfiguration);

            var opt = new SqlJournalOptions
            {
                ConnectionString = "a",
                ProviderName = "b",
            };
            var config = opt.ToConfig()
                .WithFallback(SqlPersistence.DefaultConfiguration)
                .WithFallback(SqlPersistence.DefaultQueryConfiguration);
            
            #endregion

            #region Journal configuration
            
            var defaultConfig = expectedConfig.GetConfig(SqlPersistence.JournalConfigPath);
            var actualConfig = config.GetConfig(SqlPersistence.JournalConfigPath);

            actualConfig.AssertType(defaultConfig, "class", typeof(SqlWriteJournal));
            actualConfig.AssertString(defaultConfig, "plugin-id");
            actualConfig.AssertString(defaultConfig, "plugin-dispatcher");
            actualConfig.AssertString(defaultConfig, "connection-string", "a");
            actualConfig.AssertString(defaultConfig, "provider-name", "b");
            actualConfig.AssertBool(defaultConfig, "delete-compatibility-mode", false);
            actualConfig.AssertString(defaultConfig, "table-mapping", "default");
            actualConfig.AssertInt(defaultConfig, "buffer-size", 5000);
            actualConfig.AssertInt(defaultConfig, "batch-size", 100);
            actualConfig.AssertInt(defaultConfig, "db-round-trip-max-batch-size", 1000);
            actualConfig.AssertBool(defaultConfig, "prefer-parameters-on-multirow-insert", false);
            actualConfig.AssertString(defaultConfig, "tagtable-asqueryable-insert-mode", "off");
            actualConfig.AssertInt(defaultConfig, "tagtable-asqueryable-insert-sql-length-limit", 5_000_000);
            actualConfig.AssertInt(defaultConfig, "tagtable-asqueryable-insert-max-parameters", 0);
            actualConfig.AssertInt(defaultConfig, "replay-batch-size", 1000);
            actualConfig.AssertInt(defaultConfig, "parallelism", 3);
            actualConfig.AssertInt(defaultConfig, "max-row-by-row-size", 100);
            actualConfig.AssertBool(defaultConfig, "use-clone-connection", true);
            actualConfig.AssertString(defaultConfig, "materializer-dispatcher");
            actualConfig.AssertString(defaultConfig, "tag-write-mode", "TagTable");
            actualConfig.AssertString(defaultConfig, "tag-separator", ";");
            actualConfig.AssertBool(defaultConfig, "auto-initialize", true);
            actualConfig.AssertBool(defaultConfig, "warn-on-auto-init-fail", true);
            actualConfig.AssertType(defaultConfig, "dao", typeof(ByteArrayJournalDao));
            actualConfig.AssertString(defaultConfig, "serializer");
            actualConfig.AssertIsolationLevel(defaultConfig, "read-isolation-level");
            actualConfig.AssertIsolationLevel(defaultConfig, "write-isolation-level");

            actualConfig.AssertMappingEquals(defaultConfig, "default");
            #endregion

            #region Query configuration

            var defaultQueryConfig = expectedConfig.GetConfig(SqlPersistence.QueryConfigPath);
            var actualQueryConfig = config.GetConfig(SqlPersistence.QueryConfigPath);

            actualQueryConfig.AssertType(defaultQueryConfig, "class", typeof(SqlReadJournalProvider));
            actualConfig.AssertString(defaultConfig, "plugin-id");
            actualQueryConfig.AssertString(defaultQueryConfig, "write-plugin", "akka.persistence.journal.sql");
            actualQueryConfig.AssertInt(defaultQueryConfig, "max-buffer-size", 500);
            actualQueryConfig.AssertTimeSpan(defaultQueryConfig, "refresh-interval", TimeSpan.FromSeconds(1));
            actualQueryConfig.AssertString(defaultQueryConfig, "connection-string", "a");
            actualQueryConfig.AssertString(defaultQueryConfig, "tag-read-mode", "TagTable");
            
            actualQueryConfig.AssertInt(defaultQueryConfig, "journal-sequence-retrieval.batch-size", 10000);
            actualQueryConfig.AssertInt(defaultQueryConfig, "journal-sequence-retrieval.max-tries", 10);
            actualQueryConfig.AssertTimeSpan(defaultQueryConfig, "journal-sequence-retrieval.query-delay", TimeSpan.FromSeconds(1));
            actualQueryConfig.AssertTimeSpan(defaultQueryConfig, "journal-sequence-retrieval.max-backoff-query-delay", TimeSpan.FromSeconds(60));
            actualQueryConfig.AssertTimeSpan(defaultQueryConfig, "journal-sequence-retrieval.ask-timeout", TimeSpan.FromSeconds(1));
            
            actualQueryConfig.AssertString(defaultQueryConfig, "provider-name", "b");
            actualQueryConfig.AssertString(defaultQueryConfig, "table-mapping", "default");
            actualQueryConfig.AssertInt(defaultQueryConfig, "buffer-size", 5000);
            actualQueryConfig.AssertInt(defaultQueryConfig, "batch-size", 100);
            actualQueryConfig.AssertInt(defaultQueryConfig, "replay-batch-size", 1000);
            actualQueryConfig.AssertInt(defaultQueryConfig, "parallelism", 3);
            actualQueryConfig.AssertInt(defaultQueryConfig, "max-row-by-row-size", 100);
            actualQueryConfig.AssertBool(defaultQueryConfig, "use-clone-connection", true);
            actualQueryConfig.AssertString(defaultQueryConfig, "tag-separator", ";");
            actualQueryConfig.AssertIsolationLevel(defaultQueryConfig, "read-isolation-level");
            actualQueryConfig.AssertType(defaultQueryConfig, "dao", typeof(ByteArrayJournalDao));
            
            actualQueryConfig.AssertMappingEquals(defaultQueryConfig, "default");
            
            #endregion
        }

        [Fact(DisplayName = "Custom Options should modify default config")]
        public void ModifiedOptionsTest()
        {
            var opt = new SqlJournalOptions(false, "custom")
            {
                AutoInitialize = false,
                ConnectionString = "a",
                ProviderName = "b",
                QueryRefreshInterval = TimeSpan.FromSeconds(5),
                Serializer = "hyperion",
                ReadIsolationLevel = IsolationLevel.Snapshot,
                WriteIsolationLevel = IsolationLevel.Snapshot,
                TagStorageMode = TagMode.Csv,
                TagSeparator = ":",
                DeleteCompatibilityMode = true,
                TagTableQueryableInsertMode = TagTableQueryableInsertMode.Inline,
                AsQueryableInsertSqlLengthLimit = 1_000_000,
                AsQueryableInsertMaxParameters = 700,
                ParameterizePayloadsFromBytes = 500,
                DatabaseOptions = new JournalDatabaseOptions(DatabaseMapping.SqlServer)
                {
                    SchemaName = "schema",
                    JournalTable = new JournalTableOptions
                    {
                        TableName = "aa",
                        UseWriterUuidColumn = false,
                        OrderingColumnName = "a",
                        DeletedColumnName = "b",
                        PersistenceIdColumnName = "c",
                        SequenceNumberColumnName = "d",
                        CreatedColumnName = "e",
                        TagsColumnName = "f",
                        MessageColumnName = "g",
                        IdentifierColumnName = "h",
                        ManifestColumnName = "i",
                        WriterUuidColumnName = "j",
                    },
                    MetadataTable = new MetadataTableOptions
                    {
                        TableName = "bb",
                        PersistenceIdColumnName = "a",
                        SequenceNumberColumnName = "b",
                    },
                    TagTable = new TagTableOptions
                    {
                        TableName = "cc",
                        OrderingColumnName = "a",
                        TagColumnName = "b",
                        PersistenceIdColumnName = "c",
                        SequenceNumberColumnName = "d",
                    },
                },
            };

            var fullConfig = opt.ToConfig();

            #region Journal configuration
            var journalConfig = new JournalConfig(
                fullConfig
                    .GetConfig("akka.persistence.journal.custom")
                    .WithFallback(SqlPersistence.DefaultJournalConfiguration));

            Assert.Equal("akka.persistence.journal.custom", journalConfig.PluginId);
            Assert.False(journalConfig.AutoInitialize);
            Assert.Equal("a", journalConfig.ConnectionString);
            Assert.Equal("b", journalConfig.ProviderName);
            Assert.Equal("hyperion", journalConfig.DefaultSerializer);
            Assert.True(journalConfig.UseCloneConnection); // non-overridable
            Assert.Equal(IsolationLevel.Snapshot, journalConfig.ReadIsolationLevel);
            Assert.Equal(IsolationLevel.Snapshot, journalConfig.WriteIsolationLevel);

            Assert.Equal(":", journalConfig.PluginConfig.TagSeparator);
            Assert.Equal(TagMode.Csv, journalConfig.PluginConfig.TagMode);

            Assert.True(journalConfig.DaoConfig.SqlCommonCompatibilityMode);
            Assert.Equal(TagTableQueryableInsertMode.Inline, journalConfig.DaoConfig.TagTableQueryableInsertMode);
            Assert.Equal(1_000_000, journalConfig.DaoConfig.AsQueryableInsertSqlLengthLimit);
            Assert.Equal(700, journalConfig.DaoConfig.AsQueryableInsertMaxParameters);
            Assert.Equal(500, journalConfig.DaoConfig.ParameterizePayloadsFromBytes);

            Assert.Equal("schema", journalConfig.TableConfig.SchemaName);

            var journalTable = journalConfig.TableConfig.EventJournalTable;
            Assert.False(journalTable.UseWriterUuidColumn);
            Assert.Equal("aa", journalTable.Name);
            Assert.Equal("a", journalTable.ColumnNames.Ordering);
            Assert.Equal("b", journalTable.ColumnNames.Deleted);
            Assert.Equal("c", journalTable.ColumnNames.PersistenceId);
            Assert.Equal("d", journalTable.ColumnNames.SequenceNumber);
            Assert.Equal("e", journalTable.ColumnNames.Created);
            Assert.Equal("f", journalTable.ColumnNames.Tags);
            Assert.Equal("g", journalTable.ColumnNames.Message);
            Assert.Equal("h", journalTable.ColumnNames.Identifier);
            Assert.Equal("i", journalTable.ColumnNames.Manifest);
            Assert.Equal("j", journalTable.ColumnNames.WriterUuid);

            var metaTable = journalConfig.TableConfig.MetadataTable;
            Assert.Equal("bb", metaTable.Name);
            Assert.Equal("a", metaTable.ColumnNames.PersistenceId);
            Assert.Equal("b", metaTable.ColumnNames.SequenceNumber);

            var tagTable = journalConfig.TableConfig.TagTable;
            Assert.Equal("cc", tagTable.Name);
            Assert.Equal("a", tagTable.ColumnNames.OrderingId);
            Assert.Equal("b", tagTable.ColumnNames.Tag);
            Assert.Equal("c", tagTable.ColumnNames.PersistenceId);
            Assert.Equal("d", tagTable.ColumnNames.SequenceNumber);
            #endregion

            #region Query configuration
            var queryConfig = new ReadJournalConfig(
                fullConfig
                    .GetConfig("akka.persistence.query.journal.custom")
                    .WithFallback(SqlPersistence.DefaultQueryConfiguration));

            Assert.Equal("akka.persistence.query.journal.custom", queryConfig.PluginId);
            Assert.Equal("a", queryConfig.ConnectionString);
            Assert.Equal("b", queryConfig.ProviderName);
            Assert.Equal("akka.persistence.journal.custom", queryConfig.WritePluginId);
            Assert.Equal("hyperion", queryConfig.DefaultSerializer);
            Assert.True(queryConfig.UseCloneConnection); // non-overridable
            Assert.Equal(TimeSpan.FromSeconds(5), queryConfig.RefreshInterval);

            Assert.Equal(":", queryConfig.PluginConfig.TagSeparator);
            Assert.Equal(TagMode.Csv, queryConfig.PluginConfig.TagMode);

            Assert.Equal(10000, queryConfig.JournalSequenceRetrievalConfiguration.BatchSize); // non-overridable
            Assert.Equal(10, queryConfig.JournalSequenceRetrievalConfiguration.MaxTries); // non-overridable
            Assert.Equal(TimeSpan.FromSeconds(1), queryConfig.JournalSequenceRetrievalConfiguration.QueryDelay); // non-overridable
            Assert.Equal(TimeSpan.FromSeconds(60), queryConfig.JournalSequenceRetrievalConfiguration.MaxBackoffQueryDelay); // non-overridable
            Assert.Equal(TimeSpan.FromSeconds(1), queryConfig.JournalSequenceRetrievalConfiguration.AskTimeout); // non-overridable
            
            Assert.Equal("schema", queryConfig.TableConfig.SchemaName);

            journalTable = queryConfig.TableConfig.EventJournalTable;
            Assert.False(journalTable.UseWriterUuidColumn);
            Assert.Equal("aa", journalTable.Name);
            Assert.Equal("a", journalTable.ColumnNames.Ordering);
            Assert.Equal("b", journalTable.ColumnNames.Deleted);
            Assert.Equal("c", journalTable.ColumnNames.PersistenceId);
            Assert.Equal("d", journalTable.ColumnNames.SequenceNumber);
            Assert.Equal("e", journalTable.ColumnNames.Created);
            Assert.Equal("f", journalTable.ColumnNames.Tags);
            Assert.Equal("g", journalTable.ColumnNames.Message);
            Assert.Equal("h", journalTable.ColumnNames.Identifier);
            Assert.Equal("i", journalTable.ColumnNames.Manifest);
            Assert.Equal("j", journalTable.ColumnNames.WriterUuid);

            metaTable = queryConfig.TableConfig.MetadataTable;
            Assert.Equal("bb", metaTable.Name);
            Assert.Equal("a", metaTable.ColumnNames.PersistenceId);
            Assert.Equal("b", metaTable.ColumnNames.SequenceNumber);

            tagTable = queryConfig.TableConfig.TagTable;
            Assert.Equal("cc", tagTable.Name);
            Assert.Equal("a", tagTable.ColumnNames.OrderingId);
            Assert.Equal("b", tagTable.ColumnNames.Tag);
            Assert.Equal("c", tagTable.ColumnNames.PersistenceId);
            Assert.Equal("d", tagTable.ColumnNames.SequenceNumber);
            #endregion
        }
    }
}
