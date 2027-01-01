// -----------------------------------------------------------------------
//  <copyright file="ByteArrayJournalSerializer.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using System;
using System.Buffers;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.CompilerServices;
using Akka.Actor;
using Akka.Persistence.Sql.Config;
using Akka.Persistence.Sql.Journal.Types;
using Akka.Persistence.Sql.Serialization;
using Akka.Serialization;
using Akka.Util;

namespace Akka.Persistence.Sql.Journal.Dao
{
    /// <summary>
    ///     Serializes <see cref="IPersistentRepresentation" />
    /// </summary>
    public sealed class ByteArrayJournalSerializer : FlowPersistentRepresentationSerializer<JournalRow>
    {
        private readonly IProviderConfig<JournalTableConfig> _journalConfig;
        private readonly string _separator;
        private readonly string[] _separatorArray;
        private readonly Akka.Serialization.Serialization _serializer;
        private readonly TagMode _tagWriteMode;
        private readonly string? _writerUuid;

        public ByteArrayJournalSerializer(
            IProviderConfig<JournalTableConfig> journalConfig,
            Akka.Serialization.Serialization serializer,
            string separator,
            string? writerUuid)
        {
            _journalConfig = journalConfig;
            _serializer = serializer;
            _separator = separator;
            _separatorArray = new[] { _separator };
            _tagWriteMode = journalConfig.PluginConfig.TagMode;
            _writerUuid = writerUuid;
        }

        /// <summary>
        ///     Payloads of at least this many bytes are left in pooled memory, in <see cref="JournalRow.PooledMessage" />,
        ///     when their serializer can write there. <c>0</c> never does, which is the default because whoever writes
        ///     the row has to return the memory.
        /// </summary>
        internal int PoolPayloadsFromBytes { get; init; }

        internal ArrayPool<byte> PayloadPool { get; set; } = ArrayPool<byte>.Shared;

        /// <summary>
        ///     Concatenates a set of tags using a provided separator.
        /// </summary>
        /// <param name="tags"></param>
        /// <param name="separator"></param>
        /// <returns></returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static string StringSeparator(IImmutableSet<string> tags, string separator)
            => tags.Count == 0
                ? string.Empty
                : $"{separator}{string.Join(separator, tags)}{separator}";

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static JournalRow CreateJournalRow(
            IImmutableSet<string> tags,
            IPersistentRepresentation representation,
            long timestamp,
            TagMode tagWriteMode,
            string separator,
            string? uuid)
            => tagWriteMode switch
            {
                TagMode.Csv => new JournalRow
                {
                    Tags = StringSeparator(tags, separator),
                    Timestamp = representation.Timestamp == 0
                        ? timestamp
                        : representation.Timestamp,
                    WriterUuid = uuid,
                },

                TagMode.TagTable => new JournalRow
                {
                    Tags = string.Empty,
                    TagArray = tags.ToArray(),
                    Timestamp = representation.Timestamp == 0
                        ? timestamp
                        : representation.Timestamp,
                    WriterUuid = uuid,
                },

                TagMode.Both => new JournalRow
                {
                    Tags = StringSeparator(tags, separator),
                    TagArray = tags.ToArray(),
                    Timestamp = representation.Timestamp == 0
                        ? timestamp
                        : representation.Timestamp,
                    WriterUuid = uuid,
                },

                _ => throw new Exception($"Invalid Tag Write Mode! Was: {tagWriteMode}"),
            };

        /// <summary>
        ///     The writer UUID to store for an event. Akka's ReplayFilter treats the writer UUID as one
        ///     persistent actor incarnation, so the event's own <see cref="IPersistentRepresentation.WriterGuid"/>
        ///     is stored. The journal's UUID is only a fallback for events that carry none.
        ///     Returns null when the writer UUID column is disabled.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private string? WriterUuidFor(IPersistentRepresentation representation)
            => _writerUuid is null
                ? null
                : string.IsNullOrEmpty(representation.WriterGuid)
                    ? _writerUuid
                    : representation.WriterGuid;

        protected override Try<JournalRow> Serialize(
            IPersistentRepresentation persistentRepresentation,
            IImmutableSet<string> tTags,
            long timeStamp = 0)
        {
            try
            {
                // TODO: hack. Replace when https://github.com/akkadotnet/akka.net/issues/3811
                return Akka.Serialization.Serialization
                    .WithTransport(
                        system: _serializer.System,
                        state: (
                            persistentRepresentation,
                            _serializer.FindSerializerForType(persistentRepresentation.Payload.GetType(), _journalConfig.DefaultSerializer),
                            CreateJournalRow(tTags, persistentRepresentation, timeStamp, _tagWriteMode, _separator, WriterUuidFor(persistentRepresentation))),
                        action: state =>
                        {
                            var (representation, serializer, row) = state;

                            row.Manifest = serializer switch
                            {
                                SerializerWithStringManifest stringManifest => stringManifest.Manifest(representation.Payload),
                                { IncludeManifest: true } => representation.Payload.GetType().TypeQualifiedName(),
                                _ => string.Empty,
                            };

                            // ByteArraySerializer returns the event's own array, and a V1 serializer makes one anyway
                            if (PoolPayloadsFromBytes > 0 && serializer is SerializerV2 and not SerializerV1Adapter and not ByteArraySerializer)
                                SerializeToPool((SerializerV2)serializer, representation.Payload, row);
                            else
                                row.Message = serializer.ToBinary(representation.Payload);

                            row.PersistenceId = representation.PersistenceId;
                            row.Identifier = serializer.Identifier;
                            row.SequenceNumber = representation.SequenceNr;
                            row.EventManifest = representation.Manifest;

                            return new Try<JournalRow>(row);
                        });
            }
            catch (Exception e)
            {
                return new Try<JournalRow>(e);
            }
        }

        private void SerializeToPool(SerializerV2 serializer, object payload, JournalRow row)
        {
            // Returns the memory, unless it is detached
            using var writer = new PooledPayloadWriter(Math.Max(serializer.SizeHint(payload), 256), pool: PayloadPool);
            serializer.Serialize(payload, writer);

            if (writer.WrittenCount >= PoolPayloadsFromBytes)
                row.PooledMessage = writer.Detach();
            else
                row.Message = writer.WrittenSpan.ToArray();
        }

        protected override Try<(IPersistentRepresentation, string[], long)> Deserialize(JournalRow t)
        {
            try
            {
                var identifierMaybe = t.Identifier;
                var tags = t.Tags?.Split(_separatorArray, StringSplitOptions.RemoveEmptyEntries);
                if (tags is null || tags.Length == 0)
                    tags = t.TagArray;
                    
                if (identifierMaybe.HasValue)
                {
                    // TODO: hack. Replace when https://github.com/akkadotnet/akka.net/issues/3811
                    return new Try<(IPersistentRepresentation, string[], long)>(
                        (
                            new Persistent(
                                payload: _serializer.Deserialize(t.Message, identifierMaybe.Value, t.Manifest),
                                sequenceNr: t.SequenceNumber,
                                persistenceId: t.PersistenceId,
                                manifest: t.EventManifest ?? t.Manifest,
                                isDeleted: t.Deleted,
                                sender: ActorRefs.NoSender,
                                writerGuid: t.WriterUuid,
                                timestamp: t.Timestamp),
                            tags,
                            t.Ordering));
                }

                var type = Type.GetType(t.Manifest, true);

                // TODO: hack. Replace when https://github.com/akkadotnet/akka.net/issues/3811
                return new Try<(IPersistentRepresentation, string[], long)>(
                    (
                        new Persistent(
                            payload: Akka.Serialization.Serialization.WithTransport(
                                system: _serializer.System,
                                state: (_serializer.FindSerializerForType(type, _journalConfig.DefaultSerializer), message: t.Message, type),
                                action: state => state.Item1.FromBinary(state.message, state.type)),
                            sequenceNr: t.SequenceNumber,
                            persistenceId: t.PersistenceId,
                            manifest: t.EventManifest ?? t.Manifest,
                            isDeleted: t.Deleted,
                            sender: ActorRefs.NoSender,
                            writerGuid: t.WriterUuid,
                            timestamp: t.Timestamp),
                        tags,
                        t.Ordering));
            }
            catch (Exception e)
            {
                return new Try<(IPersistentRepresentation, string[], long)>(e);
            }
        }
    }
}
