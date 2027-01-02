// -----------------------------------------------------------------------
//  <copyright file="PooledJournalRow.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using System;

namespace Akka.Persistence.Sql.Journal.Types
{
    /// <summary>
    ///     A <see cref="JournalRow" /> for writing only, with a payload that can be in pooled memory. It is mapped
    ///     to the same table and columns. The memory belongs to the row it was made from, and can only be returned
    ///     after the whole write has succeeded.
    /// </summary>
    internal sealed class PooledJournalRow
    {
        public PooledJournalRow(JournalRow row)
        {
            Ordering = row.Ordering;
            Timestamp = row.Timestamp;
            Deleted = row.Deleted;
            PersistenceId = row.PersistenceId;
            SequenceNumber = row.SequenceNumber;
            Message = row.PooledMessage?.Memory ?? row.Message;
            Tags = row.Tags;
            Manifest = row.Manifest;
            Identifier = row.Identifier;
            WriterUuid = row.WriterUuid;
            EventManifest = row.EventManifest;
        }

        public long Ordering { get; set; }

        public long Timestamp { get; set; }

        public bool Deleted { get; set; }

        public string PersistenceId { get; set; }

        public long SequenceNumber { get; set; }

        public ReadOnlyMemory<byte> Message { get; set; }

        public string? Tags { get; set; }

        public string Manifest { get; set; }

        public int? Identifier { get; set; }

        public string? WriterUuid { get; set; }

        public string? EventManifest { get; set; }
    }
}
