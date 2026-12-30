// -----------------------------------------------------------------------
//  <copyright file="AdvancedReadJournal.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Akka.Persistence.Query;
using Akka.Persistence.Sql.Db;
using Akka.Persistence.Sql.Journal.Types;

namespace Akka.Persistence.Sql.Query
{
    /// <summary>
    ///     Escape hatch for building custom queries on top of a configured <see cref="SqlReadJournal" />.
    ///     This is not part of the supported Akka.Persistence.Query API and may change in any release.
    /// </summary>
    [Experimental(ExperimentalApis.AdvancedAccess)]
    public sealed class AdvancedReadJournal
    {
        private readonly SqlReadJournal _readJournal;

        internal AdvancedReadJournal(SqlReadJournal readJournal)
            => _readJournal = readJournal;

        /// <summary>
        ///     Runs <paramref name="query" /> on a connection configured like the read journal's own, inside a
        ///     transaction using the configured read isolation level. The transaction is committed when the
        ///     query completes and rolled back when it throws, so it is <b>not</b> read-only.
        /// </summary>
        /// <remarks>
        ///     The query counts towards <c>max-concurrent-queries</c> until it completes, so a slow query can
        ///     hold up the journal's normal queries. Materialize results before returning: the connection is
        ///     disposed afterwards.
        /// </remarks>
        public Task<T> QueryAsync<T>(
            Func<AkkaDataConnection, CancellationToken, Task<T>> query,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(query);
            return _readJournal.ExecuteCustomQueryAsync(query, cancellationToken);
        }

        /// <summary>
        ///     Gets the highest ordering that is currently safe to read up to.
        /// </summary>
        /// <remarks>
        ///     Orderings can become visible out of order when transactions commit concurrently. A reader that
        ///     stores its offset should only read up to this value; using the highest ordering in the table
        ///     instead can skip events permanently. The value is polled in the background, so it lags behind
        ///     recent writes and is 0 until the first poll completes.
        /// </remarks>
        public Task<long> GetMaxOrderingIdAsync(CancellationToken cancellationToken = default)
            => _readJournal.GetMaxOrderingIdAsync(cancellationToken);

        /// <summary>
        ///     Deserializes a journal row and applies the event adapters configured on the write journal.
        ///     Adapters may turn one row into any number of envelopes, including none.
        /// </summary>
        /// <remarks>
        ///     Tags are taken from <see cref="JournalRow.Tags" /> or <see cref="JournalRow.TagArray" />. With
        ///     <c>TagMode.TagTable</c> neither is populated by a query: load the tags and set
        ///     <see cref="JournalRow.TagArray" /> first if the envelopes need them.
        /// </remarks>
        public IReadOnlyList<EventEnvelope> ToEnvelopes(JournalRow row)
        {
            ArgumentNullException.ThrowIfNull(row);
            return _readJournal.ToEnvelopes(row);
        }
    }
}
