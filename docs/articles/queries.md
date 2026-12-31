---
uid: sql-queries
title: Persistence Query Support
---

# Persistence Query Support

The [Akka.Persistence.Query documentation](https://getakka.net/articles/persistence/persistence-query.html) asks every read journal to document the queries it supports and their semantics. This page does that for `SqlReadJournal`.

```csharp
var readJournal = PersistenceQuery.Get(system)
    .ReadJournalFor<SqlReadJournal>(SqlReadJournal.Identifier); // "akka.persistence.query.journal.sql"
```

## Supported queries

`SqlReadJournal` implements all of the predefined queries:

| Query | Interface | Completes |
|---|---|---|
| `PersistenceIds()` | `IPersistenceIdsQuery` | never (live) |
| `CurrentPersistenceIds()` | `ICurrentPersistenceIdsQuery` | after the current ids |
| `EventsByPersistenceId(id, from, to)` | `IEventsByPersistenceIdQuery` | when `to` is reached, otherwise never |
| `CurrentEventsByPersistenceId(id, from, to)` | `ICurrentEventsByPersistenceIdQuery` | after the stored events |
| `EventsByTag(tag, offset)` | `IEventsByTagQuery` | never (live) |
| `CurrentEventsByTag(tag, offset)` | `ICurrentEventsByTagQuery` | after the stored events |
| `AllEvents(offset)` | `IAllEventsQuery` | never (live) |
| `CurrentAllEvents(offset)` | `ICurrentAllEventsQuery` | after the stored events |

Live queries poll the database. The current queries have different completion rules.

- `CurrentAllEvents` and `CurrentEventsByTag` read the journal's maximum `ordering` when the stream starts and use it to decide when to stop polling. A batch can include events beyond that ordering if concurrent writes become visible before the batch is read.
- `CurrentEventsByPersistenceId` reads batches within the requested sequence number range. It stops when it reaches `toSequenceNr` or reads a batch smaller than `max-buffer-size`.
- `CurrentPersistenceIds` reads the distinct persistence IDs in one database query and completes.

## Offsets

Every event in the journal table has an `ordering` column: a database-generated, increasing number shared by all persistence ids. `EventEnvelope.Offset` is always a `Sequence` holding that value, for all event queries, including `EventsByPersistenceId`.

`EventsByTag`, `CurrentEventsByTag`, `AllEvents` and `CurrentAllEvents` accept:

- `Offset.NoOffset()` or `Offset.Sequence(0)`: start from the beginning.
- `Offset.Sequence(n)`: return events with `ordering > n`. The offset is **exclusive**, so to resume a projection store the last processed `envelope.Offset` and pass it back unchanged.
- `Offset.FromEnd(count)`: start with the last `count` matching events, then continue like a normal query.

Any other offset type is treated as `NoOffset`.

`EventsByPersistenceId` and `CurrentEventsByPersistenceId` take sequence numbers instead of offsets. `fromSequenceNr` and `toSequenceNr` are both inclusive.

## Ordering and gaps

All-events and by-tag queries emit events in `ordering` order. Queries for a single persistence ID emit events in sequence number order.

`ordering` values can be committed out of order. A transaction that received ordering 11 may commit before one that received 10. An all-events or by-tag query that has already emitted 11 would then miss 10. The journal sequence actor limits those queries to the highest `ordering` it considers safe to read. When it finds a gap, it waits for the missing values. If the gap remains after `journal-sequence-retrieval.max-tries` checks spaced `journal-sequence-retrieval.query-delay` apart (10 × 1s by default), the actor treats the gap as permanent and lets queries move past it.

This means:

- An event can be emitted later than it was written, by up to about `query-delay × max-tries` when there is a gap. Gaps also appear when a transaction rolls back, because the reserved `ordering` value is never used.
- An event whose transaction commits after its gap was given up on is skipped by queries that have already moved past it. It is still in the journal, and it is returned by a new query that starts from an earlier offset.

Deleted events (`DeleteMessages`) are not returned by any query.

## Event adapters and tags

Events go through the read-side event adapters of the write journal named in `write-plugin`. An adapter that turns one stored event into several produces several envelopes with the same offset.

`EventsByTag` reads tags from the tag table or from the legacy CSV `tags` column, depending on `tag-read-mode`. See [Configuration](configuration.md) and the tag table migration in the [Features/Architecture](features.md) page.

## Polling and latency

Live event queries wait `refresh-interval` before polling again after a batch smaller than `max-buffer-size`. For all-events and by-tag queries, the sequence actor checks for changes to the highest readable `ordering` separately using `journal-sequence-retrieval.query-delay`. Both settings affect how soon those queries can emit new events.

```hocon
akka.persistence.query.journal.sql {
  max-buffer-size = 500
  refresh-interval = 1s
  journal-sequence-retrieval {
    query-delay = 1s
    max-tries = 10
  }
}
```

`PersistenceIds()` reads all distinct persistence ids every `refresh-interval` and emits the ones it hasn't seen yet. Each id is emitted once.
