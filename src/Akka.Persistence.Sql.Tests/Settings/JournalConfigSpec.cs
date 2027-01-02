// -----------------------------------------------------------------------
//  <copyright file="JournalConfigSpec.cs" company="Akka.NET Project">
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
using Xunit;

namespace Akka.Persistence.Sql.Tests.Settings
{
    public class JournalConfigSpec
    {
        private readonly Configuration.Config _defaultConfig;

        public JournalConfigSpec()
            => _defaultConfig = SqlPersistence.DefaultConfiguration;

        [Fact(DisplayName = "Default journal HOCON config should contain default values")]
        public void DefaultJournalHoconConfigTest()
        {
            var journal = _defaultConfig.GetConfig(
                "akka.persistence.journal.sql");

            Assert.NotNull(journal);

            var stringType = journal.GetString("class");
            var type = Type.GetType(stringType);
            Assert.Equal(typeof(SqlWriteJournal), type);

            Assert.Equal("akka.persistence.dispatchers.default-plugin-dispatcher", journal.GetString("plugin-dispatcher"));
            Assert.Empty(journal.GetString("connection-string", "invalid") ?? string.Empty);
            Assert.Empty(journal.GetString("provider-name", "invalid") ?? string.Empty);
            Assert.False(journal.GetBoolean("delete-compatibility-mode"));
            Assert.Equal("default", journal.GetString("table-mapping", "invalid"));
            Assert.Equal(5000, journal.GetInt("buffer-size"));
            Assert.Equal(100, journal.GetInt("batch-size"));
            Assert.Equal(1000, journal.GetInt("db-round-trip-max-batch-size"));
            Assert.False(journal.GetBoolean("prefer-parameters-on-multirow-insert"));
            Assert.Equal("off", journal.GetString("tagtable-asqueryable-insert-mode"));
            Assert.Equal(5_000_000, journal.GetInt("tagtable-asqueryable-insert-sql-length-limit"));
            Assert.Equal(0, journal.GetInt("tagtable-asqueryable-insert-max-parameters"));
            Assert.Equal(1000, journal.GetInt("replay-batch-size"));
            Assert.Equal(3, journal.GetInt("parallelism"));
            Assert.Equal(100, journal.GetInt("max-row-by-row-size"));
            Assert.True(journal.GetBoolean("use-clone-connection"));
            Assert.Equal("akka.actor.default-dispatcher", journal.GetString("materializer-dispatcher", "invalid"));
            Assert.Empty(journal.GetString("serializer", "invalid") ?? string.Empty);
            Assert.Equal(";", journal.GetString("tag-separator", "invalid"));
            Assert.Equal("Akka.Persistence.Sql.Journal.Dao.ByteArrayJournalDao, Akka.Persistence.Sql", journal.GetString("dao", "invalid"));
            Assert.True(journal.GetBoolean("auto-initialize"));
            Assert.True(journal.GetBoolean("warn-on-auto-init-fail"));
            Assert.Equal(IsolationLevel.Unspecified, journal.GetIsolationLevel("read-isolation-level"));
            Assert.Equal(IsolationLevel.Unspecified, journal.GetIsolationLevel("write-isolation-level"));

            var journalTables = journal.GetConfig("default");
            Assert.NotNull(journalTables);
            Assert.Empty(journalTables.GetString("schema-name", "invalid") ?? string.Empty);

            var journalTable = journalTables.GetConfig("journal");
            Assert.Equal("journal", journalTable.GetString("table-name", "invalid"));
            Assert.True(journalTable.GetBoolean("use-writer-uuid-column"));

            var metadataTable = journalTables.GetConfig("metadata");
            Assert.Equal("journal_metadata", metadataTable.GetString("table-name", "invalid"));
        }

        [Fact(DisplayName = "Default journal config should contain default values")]
        public void DefaultJournalConfigTest()
        {
            var journalHocon = _defaultConfig.GetConfig(
                "akka.persistence.journal.sql");

            Assert.NotNull(journalHocon);

            var journal = new JournalConfig(journalHocon);

            // assert default values
            AssertDefaultJournalConfig(journal);

            var tableConfig = journal.TableConfig;
            var journalTable = tableConfig.EventJournalTable;
            var metadataTable = tableConfig.MetadataTable;

            Assert.Empty(tableConfig.SchemaName ?? string.Empty);
            Assert.Equal("journal", journalTable.Name);
            Assert.True(journalTable.UseWriterUuidColumn);
            Assert.Equal("journal_metadata", metadataTable.Name);

            // assert default journal column names
            var journalColumns = journalTable.ColumnNames;
            Assert.Equal("ordering", journalColumns.Ordering);
            Assert.Equal("deleted", journalColumns.Deleted);
            Assert.Equal("persistence_id", journalColumns.PersistenceId);
            Assert.Equal("sequence_number", journalColumns.SequenceNumber);
            Assert.Equal("created", journalColumns.Created);
            Assert.Equal("tags", journalColumns.Tags);
            Assert.Equal("message", journalColumns.Message);
            Assert.Equal("identifier", journalColumns.Identifier);
            Assert.Equal("manifest", journalColumns.Manifest);
            Assert.Equal("writer_uuid", journalColumns.WriterUuid);

            // assert default metadata column names
            var metaColumns = metadataTable.ColumnNames;
            Assert.Equal("persistence_id", metaColumns.PersistenceId);
            Assert.Equal("sequence_number", metaColumns.SequenceNumber);
        }

        [Fact(DisplayName = "Journal config with SqlServer compatibility should contain correct column names")]
        public void SqlServerJournalConfigTest()
        {
            var journalHocon = ConfigurationFactory
                .ParseString("akka.persistence.journal.sql.table-mapping = sql-server")
                .WithFallback(_defaultConfig)
                .GetConfig("akka.persistence.journal.sql");

            Assert.NotNull(journalHocon);

            var journal = new JournalConfig(journalHocon);

            // assert default values
            AssertDefaultJournalConfig(journal);

            var tableConfig = journal.TableConfig;
            var journalTable = tableConfig.EventJournalTable;
            var metadataTable = tableConfig.MetadataTable;

            Assert.Equal("dbo", tableConfig.SchemaName);
            Assert.Equal("EventJournal", journalTable.Name);
            Assert.False(journalTable.UseWriterUuidColumn);
            Assert.Equal("Metadata", metadataTable.Name);

            // assert default journal column names
            var journalColumns = journalTable.ColumnNames;
            Assert.Equal("Ordering", journalColumns.Ordering);
            Assert.Equal("IsDeleted", journalColumns.Deleted);
            Assert.Equal("PersistenceId", journalColumns.PersistenceId);
            Assert.Equal("SequenceNr", journalColumns.SequenceNumber);
            Assert.Equal("Timestamp", journalColumns.Created);
            Assert.Equal("Tags", journalColumns.Tags);
            Assert.Equal("Payload", journalColumns.Message);
            Assert.Equal("SerializerId", journalColumns.Identifier);
            Assert.Equal("Manifest", journalColumns.Manifest);

            // assert default metadata column names
            var metaColumns = metadataTable.ColumnNames;
            Assert.Equal("PersistenceId", metaColumns.PersistenceId);
            Assert.Equal("SequenceNr", metaColumns.SequenceNumber);
        }

        [Fact(DisplayName = "Journal config with Sqlite compatibility should contain correct column names")]
        public void SqliteJournalConfigTest()
        {
            var journalHocon = ConfigurationFactory
                .ParseString("akka.persistence.journal.sql.table-mapping = sqlite")
                .WithFallback(_defaultConfig)
                .GetConfig("akka.persistence.journal.sql");

            Assert.NotNull(journalHocon);

            var journal = new JournalConfig(journalHocon);

            // assert default values
            AssertDefaultJournalConfig(journal);

            var tableConfig = journal.TableConfig;
            var journalTable = tableConfig.EventJournalTable;
            Assert.False(journalTable.UseWriterUuidColumn);
            var metadataTable = tableConfig.MetadataTable;

            Assert.Empty(tableConfig.SchemaName ?? string.Empty);
            Assert.Equal("event_journal", journalTable.Name);
            Assert.Equal("journal_metadata", metadataTable.Name);

            // assert default journal column names
            var journalColumns = journalTable.ColumnNames;
            Assert.Equal("ordering", journalColumns.Ordering);
            Assert.Equal("is_deleted", journalColumns.Deleted);
            Assert.Equal("persistence_id", journalColumns.PersistenceId);
            Assert.Equal("sequence_nr", journalColumns.SequenceNumber);
            Assert.Equal("timestamp", journalColumns.Created);
            Assert.Equal("tags", journalColumns.Tags);
            Assert.Equal("payload", journalColumns.Message);
            Assert.Equal("serializer_id", journalColumns.Identifier);
            Assert.Equal("manifest", journalColumns.Manifest);

            // assert default metadata column names
            var metaColumns = metadataTable.ColumnNames;
            Assert.Equal("persistence_id", metaColumns.PersistenceId);
            Assert.Equal("sequence_nr", metaColumns.SequenceNumber);
        }

        [Fact(DisplayName = "Journal config with PostgreSql compatibility should contain correct column names")]
        public void PostgreSqlJournalConfigTest()
        {
            var journalHocon = ConfigurationFactory
                .ParseString("akka.persistence.journal.sql.table-mapping = postgresql")
                .WithFallback(_defaultConfig)
                .GetConfig("akka.persistence.journal.sql");

            Assert.NotNull(journalHocon);

            var journal = new JournalConfig(journalHocon);

            // assert default values
            AssertDefaultJournalConfig(journal);

            var tableConfig = journal.TableConfig;
            var journalTable = tableConfig.EventJournalTable;
            var metadataTable = tableConfig.MetadataTable;

            Assert.Equal("public", tableConfig.SchemaName);
            Assert.Equal("event_journal", journalTable.Name);
            Assert.False(journalTable.UseWriterUuidColumn);
            Assert.Equal("metadata", metadataTable.Name);

            // assert default journal column names
            var journalColumns = journalTable.ColumnNames;
            Assert.Equal("ordering", journalColumns.Ordering);
            Assert.Equal("is_deleted", journalColumns.Deleted);
            Assert.Equal("persistence_id", journalColumns.PersistenceId);
            Assert.Equal("sequence_nr", journalColumns.SequenceNumber);
            Assert.Equal("created_at", journalColumns.Created);
            Assert.Equal("tags", journalColumns.Tags);
            Assert.Equal("payload", journalColumns.Message);
            Assert.Equal("serializer_id", journalColumns.Identifier);
            Assert.Equal("manifest", journalColumns.Manifest);

            // assert default metadata column names
            var metaColumns = metadataTable.ColumnNames;
            Assert.Equal("persistence_id", metaColumns.PersistenceId);
            Assert.Equal("sequence_nr", metaColumns.SequenceNumber);
        }

        [Fact(DisplayName = "Journal config with MySql compatibility should contain correct column names")]
        public void MySqlJournalConfigTest()
        {
            var journalHocon = ConfigurationFactory
                .ParseString("akka.persistence.journal.sql.table-mapping = mysql")
                .WithFallback(_defaultConfig)
                .GetConfig("akka.persistence.journal.sql");

            Assert.NotNull(journalHocon);

            var journal = new JournalConfig(journalHocon);

            // assert default values
            AssertDefaultJournalConfig(journal);

            var tableConfig = journal.TableConfig;
            var journalTable = tableConfig.EventJournalTable;
            var metadataTable = tableConfig.MetadataTable;

            Assert.Empty(tableConfig.SchemaName ?? string.Empty);
            Assert.Equal("event_journal", journalTable.Name);
            Assert.False(journalTable.UseWriterUuidColumn);
            Assert.Equal("metadata", metadataTable.Name);

            // assert default journal column names
            var journalColumns = journalTable.ColumnNames;
            Assert.Equal("ordering", journalColumns.Ordering);
            Assert.Equal("is_deleted", journalColumns.Deleted);
            Assert.Equal("persistence_id", journalColumns.PersistenceId);
            Assert.Equal("sequence_nr", journalColumns.SequenceNumber);
            Assert.Equal("created_at", journalColumns.Created);
            Assert.Equal("tags", journalColumns.Tags);
            Assert.Equal("payload", journalColumns.Message);
            Assert.Equal("serializer_id", journalColumns.Identifier);
            Assert.Equal("manifest", journalColumns.Manifest);

            // assert default metadata column names
            var metaColumns = metadataTable.ColumnNames;
            Assert.Equal("persistence_id", metaColumns.PersistenceId);
            Assert.Equal("sequence_nr", metaColumns.SequenceNumber);
        }

        private static void AssertDefaultJournalConfig(JournalConfig journal)
        {
            Assert.Empty(journal.ConnectionString ?? string.Empty);
            Assert.Equal("akka.actor.default-dispatcher", journal.MaterializerDispatcher);
            Assert.Empty(journal.ProviderName ?? string.Empty);
            Assert.Empty(journal.UseSharedDb ?? string.Empty);
            Assert.True(journal.UseCloneConnection);
            Assert.Empty(journal.DefaultSerializer ?? string.Empty);
            Assert.True(journal.AutoInitialize);
            Assert.True(journal.WarnOnAutoInitializeFail);
            Assert.Equal(IsolationLevel.Unspecified, journal.ReadIsolationLevel);
            Assert.Equal(IsolationLevel.Unspecified, journal.WriteIsolationLevel);

            var pluginConfig = journal.PluginConfig;
            Assert.Equal(";", pluginConfig.TagSeparator);
            var daoType = Type.GetType(pluginConfig.Dao);
            Assert.Equal(typeof(ByteArrayJournalDao), daoType);

            var daoConfig = journal.DaoConfig;
            Assert.Equal(5000, daoConfig.BufferSize);
            Assert.Equal(100, daoConfig.BatchSize);
            Assert.Equal(1000, daoConfig.DbRoundTripBatchSize);
            Assert.False(daoConfig.PreferParametersOnMultiRowInsert);
            Assert.Equal(4000, daoConfig.ParameterizePayloadsFromBytes);
            Assert.True(daoConfig.UsePooledPayloads);
            Assert.Equal(1000, daoConfig.ReplayBatchSize);
            Assert.Equal(3, daoConfig.Parallelism);
            Assert.Equal(100, daoConfig.MaxRowByRowSize);
            Assert.False(daoConfig.SqlCommonCompatibilityMode);
            Assert.Equal(TagTableQueryableInsertMode.Off, daoConfig.TagTableQueryableInsertMode);
            Assert.Equal(5_000_000, daoConfig.AsQueryableInsertSqlLengthLimit);
            Assert.Equal(0, daoConfig.AsQueryableInsertMaxParameters);
        }
    }
}
