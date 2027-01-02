// -----------------------------------------------------------------------
//  <copyright file="JournalRow.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using System;
using System.Buffers;

namespace Akka.Persistence.Sql.Journal.Types
{
    public sealed class JournalRow
    {
        public long Ordering { get; set; }

        public long Timestamp { get; set; }

        public bool Deleted { get; set; }

        public string PersistenceId { get; set; }  = string.Empty;

        public long SequenceNumber { get; set; }

        public byte[] Message { get; set; } = Array.Empty<byte>();

        public string? Tags { get; set; } = string.Empty;

        public string Manifest { get; set; }  = string.Empty;

        public int? Identifier { get; set; }

        // ReSharper disable once InconsistentNaming
        public string[] TagArray { get; set; } = Array.Empty<string>();

        public string? WriterUuid { get; set; }

        public string? EventManifest { get; set; }

        /// <summary>
        ///     The payload in pooled memory. When set, <see cref="Message" /> is empty. Only set on rows
        ///     that are about to be written, see <see cref="PooledJournalRow" />.
        /// </summary>
        internal IMemoryOwner<byte>? PooledMessage { get; set; }

        /// <summary>
        ///     How often writing <see cref="PooledMessage" /> was started. After a second attempt its memory can't be
        ///     returned, because the driver may still be reading it for the attempt that failed.
        /// </summary>
        internal int PooledWriteAttempts { get; set; }

        internal int PayloadLength => PooledMessage?.Memory.Length ?? Message?.Length ?? 0;

        /// <summary>This row, or a copy with the payload in its own array if it is in pooled memory.</summary>
        internal JournalRow WithArrayMessage()
            => PooledMessage is not { } pooled
                ? this
                : new JournalRow
                {
                    Ordering = Ordering,
                    Timestamp = Timestamp,
                    Deleted = Deleted,
                    PersistenceId = PersistenceId,
                    SequenceNumber = SequenceNumber,
                    Message = pooled.Memory.ToArray(),
                    Tags = Tags,
                    Manifest = Manifest,
                    Identifier = Identifier,
                    TagArray = TagArray,
                    WriterUuid = WriterUuid,
                    EventManifest = EventManifest,
                };
    }
}
