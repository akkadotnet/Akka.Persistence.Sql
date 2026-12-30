---
uid: custom-queries
title: Custom Queries (Escape Hatch)
---

# Custom Queries (Escape Hatch)

Use the standard Akka.Persistence.Query APIs, such as `EventsByTag`, whenever they fit. When they don't, for example
to match tags by prefix or to join events with your own tables, the `Advanced` properties give you direct access to the
configured tables and connection.

> [!WARNING]
> `Advanced` is not part of the supported API. Row types, table layout and mappings may change in any release, and a
> careless write can corrupt your journal.

Using it is a compile error (`AKSQL001`) until you opt in, either around the code that needs it or for a whole project
with `<NoWarn>$(NoWarn);AKSQL001</NoWarn>`:

```csharp
#pragma warning disable AKSQL001
```

## Querying Through the Read Journal

```csharp
using LinqToDB;
using LinqToDB.Async;

var journal = system.ReadJournalFor<SqlReadJournal>(SqlReadJournal.Identifier);
var max = await journal.Advanced.GetMaxOrderingIdAsync(cancellationToken);

var rows = await journal.Advanced.QueryAsync(
    (connection, token) =>
    {
        var db = connection.Advanced;
        return db.Journal
            .Where(r => r.Ordering > offset && r.Ordering <= max && !r.Deleted
                && db.Tags.Any(t => t.OrderingId == r.Ordering && t.TagValue.StartsWith("device_")))
            .OrderBy(r => r.Ordering)
            .Take(500)
            .ToListAsync(token);
    },
    cancellationToken);

var envelopes = rows.SelectMany(journal.Advanced.ToEnvelopes);
```

- **`QueryAsync`** runs your query in a transaction with the configured `read-isolation-level`. It commits when your
  query completes and rolls back when it throws, so it is **not** read-only. Each call takes one of the
  `max-concurrent-queries` slots until it completes, so slow queries can hold up normal ones. Materialize the results
  before returning, because the connection is then disposed.
- **`GetMaxOrderingIdAsync`** returns the highest ordering that is safe to read up to. Concurrent transactions can
  commit out of order, so a reader that stores its offset and uses `MAX(ordering)` instead can skip events permanently.
  The value lags slightly behind recent writes and is 0 until the first poll completes after startup.
- **`ToEnvelopes`** deserializes a row and applies the write journal's event adapters. One row can produce several
  envelopes, or none.

## Things to Know

- `Journal` includes soft-deleted events. Filter on `!r.Deleted`.
- `Tags` throws when the tag mode is `Csv`, because there is no tag table. Query `JournalRow.Tags` instead.
- With `TagTable`, query results don't include tags. If you need them on the envelopes, load them from `Tags` and set
  `JournalRow.TagArray` before calling `ToEnvelopes`.
- Save your offset from the rows you read, not from the envelopes: an event adapter can drop every event in a batch.

## Using the LinqToDB Connection

`connection.Advanced.Connection` is the underlying LinqToDB `DataConnection`, for features that need one, such as
recursive CTEs, raw SQL and bulk copy. The `AkkaDataConnection` owns it, so don't dispose it yourself.

```csharp
var count = await journal.Advanced.QueryAsync(
    (connection, token) => connection.Advanced.Connection.ExecuteAsync<long>(
        $"SELECT COUNT(*) FROM {connection.Advanced.Journal.TableName}", token));
```

`TableName` is the configured name without its schema. Add `SchemaName` if your tables are not in the default schema.
