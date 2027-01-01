// -----------------------------------------------------------------------
//  <copyright file="SnapshotConfig.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using System;
using System.Data;
using System.Globalization;
using Akka.Persistence.Sql.Extensions;
using LinqToDB;

namespace Akka.Persistence.Sql.Config
{
    public class SnapshotDaoConfig : IDaoConfig
    {
        public SnapshotDaoConfig(bool sqlCommonCompatibilityMode)
            => SqlCommonCompatibilityMode = sqlCommonCompatibilityMode;

        public bool SqlCommonCompatibilityMode { get; }
        public int Parallelism { get; } = 0;
    }

    /// <summary>
    ///     Settings of the queue that combines concurrent reads of the latest snapshot of different persistence ids.
    /// </summary>
    public sealed class LatestSnapshotBatchingConfig
    {
        private const int DefaultParallelism = 8;

        public LatestSnapshotBatchingConfig(bool enabled, int? parallelism, int batchSize)
        {
            if (parallelism < 1)
                throw new ArgumentOutOfRangeException(nameof(parallelism), parallelism, "latest-snapshot-batching.parallelism must be at least 1.");
            if (batchSize < 1)
                throw new ArgumentOutOfRangeException(nameof(batchSize), batchSize, "latest-snapshot-batching.batch-size must be at least 1.");

            Enabled = enabled;
            Parallelism = parallelism;
            BatchSize = batchSize;
        }

        /// <summary>
        ///     If false, every read runs its own query on its own connection.
        /// </summary>
        public bool Enabled { get; }

        /// <summary>
        ///     Maximum number of queries, and so connections, running at the same time.
        ///     <c>null</c> (<c>auto</c> in HOCON) uses 1 for SQLite and 8 for all other databases.
        /// </summary>
        public int? Parallelism { get; }

        /// <summary>
        ///     Maximum number of persistence ids combined into one query.
        /// </summary>
        public int BatchSize { get; }

        // Transactions take the write lock of SQLite by default, also for reads, and Microsoft.Data.Sqlite sleeps
        // when it is taken. Parallel reads are then far slower than reads one after another.
        internal int ParallelismFor(bool isSqlite)
            => Parallelism ?? (isSqlite ? 1 : DefaultParallelism);

        internal static int? ParseParallelism(string value)
        {
            if (string.Equals(value, "auto", StringComparison.OrdinalIgnoreCase))
                return null;

            return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parallelism)
                ? parallelism
                : throw new ArgumentException($"latest-snapshot-batching.parallelism must be a number or auto, but was '{value}'.", nameof(value));
        }
    }

    public class SnapshotConfig : IProviderConfig<SnapshotTableConfiguration>
    {
        public SnapshotConfig(Configuration.Config config)
        {
            TableConfig = new SnapshotTableConfiguration(config);
            PluginConfig = new SnapshotPluginConfig(config);

            var dbConf = config.GetString(ConfigKeys.useSharedDb);
            UseSharedDb = string.IsNullOrWhiteSpace(dbConf)
                ? null
                : dbConf;

            PluginId = config.GetString("plugin-id");
            DefaultSerializer = config.GetString("serializer");
            ConnectionString = config.GetString("connection-string");
            ProviderName = config.GetString("provider-name");
            IDaoConfig = new SnapshotDaoConfig(config.GetBoolean("compatibility-mode"));
            UseCloneConnection = config.GetBoolean("use-clone-connection");
            AutoInitialize = config.GetBoolean("auto-initialize");
            WarnOnAutoInitializeFail = config.GetBoolean("warn-on-auto-init-fail");
            ReadIsolationLevel = config.GetIsolationLevel("read-isolation-level");
            WriteIsolationLevel = config.GetIsolationLevel("write-isolation-level");
            LatestSnapshotBatching = new LatestSnapshotBatchingConfig(
                enabled: config.GetBoolean("latest-snapshot-batching.enabled", true),
                parallelism: LatestSnapshotBatchingConfig.ParseParallelism(config.GetString("latest-snapshot-batching.parallelism", "auto")),
                batchSize: config.GetInt("latest-snapshot-batching.batch-size", 25));
            DataOptions = null;
        }

        private SnapshotConfig(
            SnapshotTableConfiguration tableConfig,
            IPluginConfig pluginConfig,
            string? useSharedDb,
            string defaultSerializer,
            string connectionString,
            string providerName,
            IDaoConfig daoConfig,
            bool useCloneConnection,
            bool autoInitialize,
            bool warnOnAutoInitializeFail,
            IsolationLevel writeIsolationLevel,
            IsolationLevel readIsolationLevel,
            LatestSnapshotBatchingConfig latestSnapshotBatching,
            DataOptions? dataOptions)
        {
            TableConfig = tableConfig;
            PluginConfig = pluginConfig;
            UseSharedDb = useSharedDb;
            DefaultSerializer = defaultSerializer;
            ConnectionString = connectionString;
            ProviderName = providerName;
            IDaoConfig = daoConfig;
            UseCloneConnection = useCloneConnection;
            AutoInitialize = autoInitialize;
            WarnOnAutoInitializeFail = warnOnAutoInitializeFail;
            WriteIsolationLevel = writeIsolationLevel;
            ReadIsolationLevel = readIsolationLevel;
            LatestSnapshotBatching = latestSnapshotBatching;
            DataOptions = dataOptions;
        }
        
        public string? PluginId { get; }

        public string? UseSharedDb { get; }

        /// <summary>
        ///     Flag determining in in case of event journal or metadata table missing, they should be automatically initialized.
        /// </summary>
        public bool AutoInitialize { get; }

        public bool WarnOnAutoInitializeFail { get; }

        public IPluginConfig PluginConfig { get; }

        public string ProviderName { get; }

        public string ConnectionString { get; }

        public SnapshotTableConfiguration TableConfig { get; }

        public IDaoConfig IDaoConfig { get; }

        public bool UseCloneConnection { get; }

        public string DefaultSerializer { get; }

        public DataOptions? DataOptions { get; }

        public IsolationLevel WriteIsolationLevel { get; }

        public IsolationLevel ReadIsolationLevel { get; }

        public LatestSnapshotBatchingConfig LatestSnapshotBatching { get; }

        public SnapshotConfig WithDataOptions(DataOptions dataOptions)
            => Copy(dataOptions: dataOptions);

        private SnapshotConfig Copy(
            SnapshotTableConfiguration? tableConfig = null,
            IPluginConfig? pluginConfig = null,
            string? useSharedDb = null,
            string? defaultSerializer = null,
            string? connectionString = null,
            string? providerName = null,
            IDaoConfig? daoConfig = null,
            bool? useCloneConnection = null,
            bool? autoInitialize = null,
            bool? warnOnAutoInitializeFail = null,
            IsolationLevel? writeIsolationLevel = null,
            IsolationLevel? readIsolationLevel = null,
            LatestSnapshotBatchingConfig? latestSnapshotBatching = null,
            DataOptions? dataOptions = null)
            => new(
                tableConfig ?? TableConfig,
                pluginConfig ?? PluginConfig,
                useSharedDb ?? UseSharedDb,
                defaultSerializer ?? DefaultSerializer,
                connectionString ?? ConnectionString,
                providerName ?? ProviderName,
                daoConfig ?? IDaoConfig,
                useCloneConnection ?? UseCloneConnection,
                autoInitialize ?? AutoInitialize,
                warnOnAutoInitializeFail ?? WarnOnAutoInitializeFail,
                writeIsolationLevel ?? WriteIsolationLevel,
                readIsolationLevel ?? ReadIsolationLevel,
                latestSnapshotBatching ?? LatestSnapshotBatching,
                dataOptions ?? DataOptions);
    }
}
