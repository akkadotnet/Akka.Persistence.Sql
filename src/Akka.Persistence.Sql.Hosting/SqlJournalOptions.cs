// -----------------------------------------------------------------------
//  <copyright file="SqlJournalOptions.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using System;
using System.Data;
using System.Text;
using Akka.Hosting;
using Akka.Persistence.Hosting;
using Akka.Persistence.Sql.Config;
using Akka.Persistence.Sql.Journal;
using Akka.Persistence.Sql.Query;
using LinqToDB;

namespace Akka.Persistence.Sql.Hosting
{
    public sealed class SqlJournalOptions : JournalOptions<SqlWriteJournal, SqlReadJournalProvider>
    {
        private static readonly Configuration.Config Default = SqlPersistence.DefaultJournalConfiguration;
        private static readonly Configuration.Config DefaultQuery = SqlPersistence.DefaultQueryConfiguration;

        public SqlJournalOptions() : this(true) { }

        public SqlJournalOptions(bool isDefaultPlugin, string identifier = "sql") : base(isDefaultPlugin)
        {
            Identifier = identifier;
            Serializer = null!;
            AutoInitialize = true;
        }

        /// <summary>
        ///     Connection string used for database access
        /// </summary>
        public string? ConnectionString { get; set; }

        /// <summary>
        ///     <para>
        ///         A string constant defining the database type to connect to, valid values are defined inside
        ///         <see cref="LinqToDB.ProviderName" /> static class.
        ///         Refer to the Members of <see cref="LinqToDB.ProviderName" /> for included providers.
        ///     </para>
        /// </summary>
        public string? ProviderName { get; set; }

        /// <summary>
        ///     <para>
        ///         The plugin identifier for this persistence plugin
        ///     </para>
        ///     <b>Default</b>: <c>"sql"</c>
        /// </summary>
        public override string Identifier { get; set; }

        /// <summary>
        ///     <para>
        ///         The SQL write journal is notifying the query side as soon as things
        ///         are persisted, but for efficiency reasons the query side retrieves the events
        ///         in batches that sometimes can be delayed up to the configured <see cref="QueryRefreshInterval" />.
        ///     </para>
        ///     <b>Default</b>: 3 seconds
        /// </summary>
        public TimeSpan? QueryRefreshInterval { get; set; }

        /// <summary>
        ///     <para>
        ///         The database options to modify database table column mapping for this journal.
        ///     </para>
        ///     <b>NOTE</b>: This is used primarily for backward compatibility,
        ///     you leave this empty for greenfield projects.
        /// </summary>
        public JournalDatabaseOptions? DatabaseOptions { get; set; }

        /// <summary>
        ///     <para>
        ///         Describe how tags are being stored inside the database. Setting this to
        ///         <see cref="TagMode.Csv" /> will store the tags as a comma delimited value
        ///         in a column named <c>tags</c> inside the event journal. Setting this to
        ///         <see cref="TagMode.TagTable" /> will store the tags inside a separate
        ///         tag table instead.
        ///     </para>
        ///     <b>NOTE</b>: This is used primarily for backward compatibility,
        ///     you leave this empty for greenfield projects.
        /// </summary>
        public TagMode? TagStorageMode { get; set; }
        
        public string? TagSeparator { get; set; }

        /// <summary>
        ///     <para>
        ///         If true, journal_metadata is created and used for deletes
        ///         and max sequence number queries.
        ///     </para>
        ///     <b>NOTE</b>: This is used primarily for backward compatibility,
        ///     you leave this empty for greenfield projects.
        /// </summary>
        public bool? DeleteCompatibilityMode { get; set; }

        /// <summary>
        ///     <para>
        ///         When <c>true</c> and <see cref="TagStorageMode"/> is set to <see cref="TagMode.TagTable"/>,
        ///         uses <c>AsQueryable()</c> + <c>InsertWithOutputAsync()</c> for tag inserts instead of
        ///         individual round-trips per event if provider supports it. This can significantly improve write throughput for
        ///         tagged events on supported databases (SQL Server, PostgreSQL, SQLite).
        ///     </para>
        ///     <b>Default</b>: <c>false</c>
        /// </summary>
        [Obsolete("Use TagTableQueryableInsertMode instead. true maps to Inline, false maps to Off.")]
        public bool? UseTagTableAsQueryableLiteralInsert
        {
            get => TagTableQueryableInsertMode switch
            {
                Config.TagTableQueryableInsertMode.Inline => true,
                Config.TagTableQueryableInsertMode.Parameterized => true,
                _ => false,
            };
            set => TagTableQueryableInsertMode = value is true
                ? Config.TagTableQueryableInsertMode.Inline
                : Config.TagTableQueryableInsertMode.Off;
        }

        /// <summary>
        ///     <para>
        ///         Controls which LinqToDB <c>AsQueryable()</c> strategy to use for the tag-table
        ///         fast-path insert when <see cref="TagStorageMode"/> is <see cref="TagMode.TagTable"/>
        ///         and the provider is SQL Server, PostgreSQL, or SQLite.
        ///     </para>
        ///     <list type="bullet">
        ///         <item><see cref="TagTableQueryableInsertMode.Off"/> — disabled; standard BulkCopy path (default)</item>
        ///         <item><see cref="TagTableQueryableInsertMode.Parameterized"/> — all values as SQL parameters; safe for large payloads</item>
        ///         <item><see cref="TagTableQueryableInsertMode.Inline"/> — scalar values as SQL literals, byte-heavy columns parameterized via <c>Except()</c></item>
        ///     </list>
        ///     <b>Default</b>: <see cref="TagTableQueryableInsertMode.Off"/>
        /// </summary>
        public TagTableQueryableInsertMode? TagTableQueryableInsertMode { get; set; }

        /// <summary>
        ///     <para>
        ///         Maximum SQL string length (in characters) for a single AsQueryable literal insert batch.
        ///         When the accumulated SQL exceeds this limit, the batch is flushed to the database.
        ///         Only effective when <see cref="UseTagTableAsQueryableLiteralInsert"/> is <c>true</c>.
        ///     </para>
        ///     <b>Default</b>: <c>5000000</c>
        /// </summary>
        /// <remarks>
        /// You may want a smaller size depending on your database and your event payload size.
        /// </remarks>
        public int? AsQueryableInsertSqlLengthLimit { get; set; }

        /// <summary>
        ///     <para>
        ///         Maximum number of parameters in a single AsQueryable journal insert command, and in
        ///         the tag-table insert that follows it. Large atomic writes are split into several commands
        ///         inside the same transaction. <c>0</c> uses LinqToDB's BulkCopy parameter limit for the
        ///         provider (SQL Server 2099, SQLite 998, PostgreSQL 32766). A positive value replaces that
        ///         limit, so it can also raise it.
        ///     </para>
        ///     <para>
        ///         <b>Warning:</b> the value is not checked against what the database or driver accepts.
        ///         If it is set above that limit, large writes fail at runtime with a database error
        ///         (and the write is rolled back). SQL Server allows at most 2100 parameters per command,
        ///         PostgreSQL 65535, and SQLite 32766 since 3.32.0 (999 before, or whatever
        ///         SQLITE_MAX_VARIABLE_NUMBER the native library was built with).
        ///     </para>
        ///     <b>Default</b>: <c>0</c>
        /// </summary>
        public int? AsQueryableInsertMaxParameters { get; set; }

        /// <summary>
        ///     <para>
        ///         Selects the queue that buffers and batches writes before they are sent to the database.
        ///     </para>
        ///     <list type="bullet">
        ///         <item><see cref="Config.WriteQueueMode.SourceQueue"/> — Akka.Streams <c>Source.Queue</c> + <c>BatchWeighted</c> (default)</item>
        ///         <item><see cref="Config.WriteQueueMode.Channel"/> — bounded channel batched on read; fewer allocations per write</item>
        ///     </list>
        ///     <b>Default</b>: <see cref="Config.WriteQueueMode.SourceQueue"/>
        /// </summary>
        public WriteQueueMode? WriteQueueMode { get; set; }

        /// <summary>
        ///     <para>
        ///         The isolation level of all database read query.
        ///     </para>
        ///     <para>
        ///         Isolation level documentation can be read
        ///         <a href="https://learn.microsoft.com/en-us/dotnet/api/system.data.isolationlevel?#fields">here</a>
        ///     </para>
        /// </summary>
        public IsolationLevel? ReadIsolationLevel { get; set; }

        /// <summary>
        ///     <para>
        ///         The isolation level of all database write query.
        ///     </para>
        ///     <para>
        ///         Isolation level documentation can be read
        ///         <a href="https://learn.microsoft.com/en-us/dotnet/api/system.data.isolationlevel?#fields">here</a>
        ///     </para>
        /// </summary>
        public IsolationLevel? WriteIsolationLevel { get; set; }
        
        /// <summary>
        ///     <para>
        ///         The custom <see cref="DataOptions"/> used for the connection to the database for both event writes and query reads.
        ///         If not provided, <see cref="DataOptionsExtensions.UseConnectionString(LinqToDB.DataOptions,string,string)"/>
        ///         will be used.
        ///     </para>
        ///     <para>
        ///         If provided, you must give enough information for linq2db to connect to the database.
        ///         This includes setting the connection string and provider name again, if needed in your use case.
        ///     </para>
        ///     <para>
        ///         The following settings will be always overriden by Akka.Persistence.Sql:
        ///         <list type="number">
        ///             <item>
        ///                 MappingSchema
        ///             </item>
        ///         </list>
        ///     </para>
        ///     <para>
        ///         DataOptions documentation can be read
        ///         <a href="https://linq2db.github.io/api/linq2db/LinqToDB.DataOptions.html">here</a>
        ///     </para>
        /// </summary>
        public DataOptions? DataOptions { get; set; }
        
        /// <summary>
        ///     <para>
        ///         Determines how many queries are allowed to run in parallel at any given time
        ///     </para>
        ///     <b>Default</b>: 100
        /// </summary>
        public int? MaxConcurrentQueries { get; set; }
        
        /// <summary>
        ///     <para>
        ///         How long should a query request stays in queue when it is being throttled before
        ///         signaling an operation timeout
        ///     </para>
        ///     <b>Default</b>: 3 seconds
        /// </summary>
        public TimeSpan? QueryThrottleTimeout { get; set; }

        protected override Configuration.Config InternalDefaultConfig => Default;

        public Configuration.Config DefaultQueryConfig => DefaultQuery.MoveTo(QueryPluginId);

        public string QueryPluginId => $"akka.persistence.query.journal.{Identifier}";
        
        protected override StringBuilder Build(StringBuilder sb)
        {
            if (DataOptions is null)
            {
                if (string.IsNullOrWhiteSpace(ConnectionString))
                    throw new ArgumentNullException(nameof(ConnectionString), $"{nameof(ConnectionString)} can not be null or empty.");

                if (string.IsNullOrWhiteSpace(ProviderName))
                    throw new ArgumentNullException(nameof(ProviderName), $"{nameof(ProviderName)} can not be null or empty.");
            }

            sb.AppendLine($"plugin-id = {PluginId.ToHocon()}");
            
            if(ConnectionString is not null)
                sb.AppendLine($"connection-string = {ConnectionString.ToHocon()}");
            
            if(ProviderName is not null)
                sb.AppendLine($"provider-name = {ProviderName.ToHocon()}");

            if (DeleteCompatibilityMode is not null)
                sb.AppendLine($"delete-compatibility-mode = {DeleteCompatibilityMode.ToHocon()}");

            if (TagStorageMode is not null)
                sb.AppendLine($"tag-write-mode = {TagStorageMode.ToString().ToHocon()}");

            if (TagSeparator is not null)
                sb.AppendLine($"tag-separator = {TagSeparator.ToHocon()}");
            
            if (DatabaseOptions is not null)
                sb.AppendLine($"table-mapping = {DatabaseOptions.Mapping.Name().ToHocon()}");

            if (ReadIsolationLevel is not null)
                sb.AppendLine($"read-isolation-level = {ReadIsolationLevel.ToHocon()}");

            if (WriteIsolationLevel is not null)
                sb.AppendLine($"write-isolation-level = {WriteIsolationLevel.ToHocon()}");

            if (TagTableQueryableInsertMode is not null)
                sb.AppendLine($"tagtable-asqueryable-insert-mode = {TagTableQueryableInsertMode.ToString()!.ToLowerInvariant().ToHocon()}");

            if (AsQueryableInsertSqlLengthLimit is not null)
                sb.AppendLine($"tagtable-asqueryable-insert-sql-length-limit = {AsQueryableInsertSqlLengthLimit.ToHocon()}");

            if (AsQueryableInsertMaxParameters is not null)
                sb.AppendLine($"tagtable-asqueryable-insert-max-parameters = {AsQueryableInsertMaxParameters.ToHocon()}");

            if (WriteQueueMode is not null)
            {
                var writeQueueMode = WriteQueueMode switch
                {
                    Config.WriteQueueMode.Channel => "channel",
                    _ => "source-queue",
                };
                sb.AppendLine($"write-queue-mode = {writeQueueMode.ToHocon()}");
            }

            DatabaseOptions?.Build(sb);

            base.Build(sb);

            BuildQueryConfig(sb, QueryPluginId, PluginId);
            
            if (IsDefaultPlugin && Identifier is not "sql")
                BuildQueryConfig(sb, "akka.persistence.query.journal.sql", "akka.persistence.journal.sql");
            
            return sb;
        }

        private StringBuilder BuildQueryConfig(StringBuilder sb, string queryPluginId, string pluginId)
        {
            sb.Append(queryPluginId).AppendLine("{");
            sb.AppendLine($"plugin-id = {QueryPluginId.ToHocon()}");
            
            if(ConnectionString is not null)
                sb.AppendLine($"connection-string = {ConnectionString.ToHocon()}");
            
            if(ProviderName is not null)
                sb.AppendLine($"provider-name = {ProviderName.ToHocon()}");
            
            sb.AppendLine($"write-plugin = {pluginId}");
                
            if (DatabaseOptions is not null)
                sb.AppendLine($"table-mapping = {DatabaseOptions.Mapping.Name().ToHocon()}");

            if (TagStorageMode is not null)
                sb.AppendLine($"tag-read-mode = {TagStorageMode.ToString().ToHocon()}");

            if (TagSeparator is not null)
                sb.AppendLine($"tag-separator = {TagSeparator.ToHocon()}");
            
            if (ReadIsolationLevel is not null)
                sb.AppendLine($"read-isolation-level = {ReadIsolationLevel.ToHocon()}");

            if (QueryRefreshInterval is not null)
                sb.AppendLine($"refresh-interval = {QueryRefreshInterval.ToHocon()}");
            
            if(MaxConcurrentQueries is not null)
                sb.AppendLine($"max-concurrent-queries = {MaxConcurrentQueries.ToHocon()}");
            
            if(QueryThrottleTimeout is not null)
                sb.AppendLine($"query-throttle-timeout = {QueryThrottleTimeout.Value.ToHocon()}");
            
            sb.AppendLine($"serializer = {Serializer.ToHocon()}");
            
            DatabaseOptions?.Build(sb);
                
            sb.AppendLine("}");
            
            return sb;
        }
    }
}
