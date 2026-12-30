// -----------------------------------------------------------------------
//  <copyright file="AdvancedDataAccess.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using System;
using System.Diagnostics.CodeAnalysis;
using Akka.Persistence.Sql.Journal.Types;
using LinqToDB;
using LinqToDB.Data;
using LinqToDB.Mapping;

namespace Akka.Persistence.Sql.Db
{
    /// <summary>
    ///     Escape hatch for custom queries against the persistence tables. This is not part of the
    ///     supported Akka.Persistence API: row types, table layout and mappings may change in any release,
    ///     and nothing here prevents a write from corrupting the journal.
    /// </summary>
    [Experimental(ExperimentalApis.AdvancedAccess)]
    public sealed class AdvancedDataAccess
    {
        internal AdvancedDataAccess(DataConnection connection)
            => Connection = connection;

        /// <summary>
        ///     The underlying LinqToDB connection, for features that need one, such as recursive CTEs, raw SQL
        ///     and bulk copy. It is owned by the <see cref="AkkaDataConnection" /> it came from: do not
        ///     dispose it, and do not use it after its owner has been disposed.
        /// </summary>
        public DataConnection Connection { get; }

        /// <summary>
        ///     The event journal table. Soft-deleted events are included, so most queries should filter on
        ///     <see cref="JournalRow.Deleted" />.
        /// </summary>
        /// <exception cref="InvalidOperationException">The connection does not belong to a journal.</exception>
        public ITable<JournalRow> Journal
            => GetMappedTable<JournalRow>("The connection was not created from a journal configuration.");

        /// <summary>
        ///     The tag table.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        ///     The connection does not belong to a journal, or the journal is configured with
        ///     <c>TagMode.Csv</c> and so has no tag table.
        /// </exception>
        public ITable<JournalTagRow> Tags
            => GetMappedTable<JournalTagRow>(
                "The connection was not created from a journal configuration, or its tag mode is Csv, " +
                "which stores tags in the journal table instead.");

        // LinqToDB maps unknown types by convention, which would silently query a table named after the row type.
        private ITable<T> GetMappedTable<T>(string reason) where T : class
            => Connection.MappingSchema.GetAttribute<TableAttribute>(typeof(T)) is not null
                ? Connection.GetTable<T>()
                : throw new InvalidOperationException($"No table is mapped for {typeof(T).Name}. {reason}");
    }
}
