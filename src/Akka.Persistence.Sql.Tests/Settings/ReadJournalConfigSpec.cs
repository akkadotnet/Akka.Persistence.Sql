// -----------------------------------------------------------------------
//  <copyright file="ReadJournalConfigSpec.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using System;
using System.Data;
using Akka.Configuration;
using Akka.Persistence.Sql.Config;
using Akka.Persistence.Sql.Extensions;
using Akka.Persistence.Sql.Journal.Dao;
using Akka.Persistence.Sql.Query;
using LanguageExt.UnitsOfMeasure;
using Xunit;

namespace Akka.Persistence.Sql.Tests.Settings
{
    public class ReadJournalConfigSpec
    {
        private readonly Configuration.Config _defaultConfig;

        public ReadJournalConfigSpec()
            => _defaultConfig = SqlPersistence.DefaultConfiguration;

        [Fact(DisplayName = "Default journal query HOCON config should contain default values")]
        public void DefaultJournalQueryHoconConfigTest()
        {
            var query = _defaultConfig.GetConfig(
                "akka.persistence.query.journal.sql");

            Assert.NotNull(query);

            var stringType = query.GetString("class");
            var type = Type.GetType(stringType);
            Assert.Equal(typeof(SqlReadJournalProvider), type);

            Assert.Empty(query.GetString("write-plugin", "invalid") ?? string.Empty);
            Assert.Equal(500, query.GetInt("max-buffer-size"));
            Assert.Equal(TimeSpan.FromSeconds(1), query.GetTimeSpan("refresh-interval"));
            Assert.Empty(query.GetString("connection-string", "invalid") ?? string.Empty);
            Assert.Empty(query.GetString("provider-name", "invalid") ?? string.Empty);
            Assert.Equal("default", query.GetString("table-mapping", "invalid"));
            Assert.Equal(5000, query.GetInt("buffer-size"));
            Assert.Equal(100, query.GetInt("batch-size"));
            Assert.Equal(1000, query.GetInt("replay-batch-size"));
            Assert.Equal(3, query.GetInt("parallelism"));
            Assert.Equal(100, query.GetInt("max-row-by-row-size"));
            Assert.True(query.GetBoolean("use-clone-connection"));
            Assert.Equal(";", query.GetString("tag-separator", "invalid"));
            Assert.Equal(IsolationLevel.Unspecified, query.GetIsolationLevel("read-isolation-level"));
            Assert.Equal("Akka.Persistence.Sql.Journal.Dao.ByteArrayJournalDao, Akka.Persistence.Sql", query.GetString("dao", "invalid"));

            var retrieval = query.GetConfig("journal-sequence-retrieval");
            Assert.NotNull(retrieval);
            Assert.Equal(10000, retrieval.GetInt("batch-size"));
            Assert.Equal(10, retrieval.GetInt("max-tries"));
            Assert.Equal(TimeSpan.FromSeconds(1), retrieval.GetTimeSpan("query-delay"));
            Assert.Equal(TimeSpan.FromMinutes(1), retrieval.GetTimeSpan("max-backoff-query-delay"));
            Assert.Equal(TimeSpan.FromSeconds(1), retrieval.GetTimeSpan("ask-timeout"));

            var journalTables = query.GetConfig("default");
            Assert.NotNull(journalTables);
            Assert.Empty(journalTables.GetString("schema-name", "invalid") ?? string.Empty);

            var journalTable = journalTables.GetConfig("journal");
            Assert.Equal("journal", journalTable.GetString("table-name", "invalid"));

            var metadataTable = journalTables.GetConfig("metadata");
            Assert.Equal("journal_metadata", metadataTable.GetString("table-name", "invalid"));
        }

        [Fact(DisplayName = "Default journal query config should contain default values")]
        public void DefaultReadJournalConfigTest()
        {
            var journalHocon = _defaultConfig.GetConfig(
                "akka.persistence.query.journal.sql");

            Assert.NotNull(journalHocon);

            var journal = new ReadJournalConfig(journalHocon);

            // assert default values
            AssertDefaultQueryConfig(journal);

            var tableConfig = journal.TableConfig;
            var journalTable = tableConfig.EventJournalTable;
            var metadataTable = tableConfig.MetadataTable;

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

            // assert default metadata column names
            var metaColumns = metadataTable.ColumnNames;
            Assert.Equal("persistence_id", metaColumns.PersistenceId);
            Assert.Equal("sequence_number", metaColumns.SequenceNumber);
        }

        [Fact(DisplayName = "Journal config with SqlServer compatibility should contain correct column names")]
        public void SqlServerJournalConfigTest()
        {
            var journalHocon = ConfigurationFactory
                .ParseString("akka.persistence.query.journal.sql.table-mapping = sql-server")
                .WithFallback(_defaultConfig)
                .GetConfig("akka.persistence.query.journal.sql");

            Assert.NotNull(journalHocon);

            var journal = new ReadJournalConfig(journalHocon);

            // assert default values
            AssertDefaultQueryConfig(journal);

            var tableConfig = journal.TableConfig;
            var journalTable = tableConfig.EventJournalTable;
            var metadataTable = tableConfig.MetadataTable;

            Assert.Equal("dbo", tableConfig.SchemaName);
            Assert.Equal("EventJournal", journalTable.Name);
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
                .ParseString("akka.persistence.query.journal.sql.table-mapping = sqlite")
                .WithFallback(_defaultConfig)
                .GetConfig("akka.persistence.query.journal.sql");

            Assert.NotNull(journalHocon);

            var journal = new ReadJournalConfig(journalHocon);

            // assert default values
            AssertDefaultQueryConfig(journal);

            var tableConfig = journal.TableConfig;
            var journalTable = tableConfig.EventJournalTable;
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
                .ParseString("akka.persistence.query.journal.sql.table-mapping = postgresql")
                .WithFallback(_defaultConfig)
                .GetConfig("akka.persistence.query.journal.sql");

            Assert.NotNull(journalHocon);

            var journal = new ReadJournalConfig(journalHocon);

            // assert default values
            AssertDefaultQueryConfig(journal);

            var tableConfig = journal.TableConfig;
            var journalTable = tableConfig.EventJournalTable;
            var metadataTable = tableConfig.MetadataTable;

            Assert.Equal("public", tableConfig.SchemaName);
            Assert.Equal("event_journal", journalTable.Name);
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
                .ParseString("akka.persistence.query.journal.sql.table-mapping = mysql")
                .WithFallback(_defaultConfig)
                .GetConfig("akka.persistence.query.journal.sql");

            Assert.NotNull(journalHocon);

            var journal = new ReadJournalConfig(journalHocon);

            // assert default values
            AssertDefaultQueryConfig(journal);

            var tableConfig = journal.TableConfig;
            var journalTable = tableConfig.EventJournalTable;
            var metadataTable = tableConfig.MetadataTable;

            Assert.Empty(tableConfig.SchemaName ?? string.Empty);
            Assert.Equal("event_journal", journalTable.Name);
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

        private static void AssertDefaultQueryConfig(ReadJournalConfig journal)
        {
            Assert.Empty(journal.ConnectionString ?? string.Empty);
            Assert.Empty(journal.ProviderName ?? string.Empty);
            Assert.True(journal.UseCloneConnection);
            Assert.Equal(TimeSpan.FromSeconds(1), journal.RefreshInterval);
            Assert.Equal(500, journal.MaxBufferSize);
            Assert.True(journal.AddShutdownHook);
            Assert.Equal(IsolationLevel.Unspecified, journal.ReadIsolationLevel);
            Assert.Equal(IsolationLevel.Unspecified, journal.WriteIsolationLevel);

            var pluginConfig = journal.PluginConfig;
            Assert.Equal(";", pluginConfig.TagSeparator);
            var daoType = Type.GetType(pluginConfig.Dao);
            Assert.Equal(typeof(ByteArrayJournalDao), daoType);

            var daoConfig = journal.DaoConfig;
            Assert.Equal(5000, daoConfig.BufferSize);
            Assert.Equal(100, daoConfig.BatchSize);
            // Not used in query config
            // Not used in query config
            Assert.Equal(1000, daoConfig.ReplayBatchSize);
            Assert.Equal(3, daoConfig.Parallelism);
            Assert.Equal(100, daoConfig.MaxRowByRowSize);
            Assert.False(daoConfig.SqlCommonCompatibilityMode);
        }
    }
}
