#### 1.5.77 December 30th 2026 ####

**Journal recovery after a node move**

* [Persist the actor's writer UUID on journal rows](https://github.com/akkadotnet/Akka.Persistence.Sql/pull/657). An entity or a persistent shard coordinator can move from node A to node B and back to A while node A stays up. The journal used to stamp all rows from A with the same UUID, so the default replay filter could discard valid events written after the move back. New writes store the persistent actor's writer UUID. The database schema is unchanged.
* **Recovering existing data.** Upgrading does not rewrite writer UUIDs already stored in the journal. In a SQLite test with legacy writer UUIDs, the default filter dropped the fourth event. Both `warn` and `off` replayed all four events in order. During controlled recovery of a confirmed case, use `akka.persistence.journal.sql.replay-filter.mode = warn` on the affected journal so replay keeps the events and logs warnings. Check that those warnings came from node moves, since `warn` also lets events from genuine writer conflicts through. A snapshot saved from incomplete state requires separate recovery because replay starts after that snapshot.

**Akka.NET and Akka.Hosting**

* [Upgrade Akka.NET and Akka.Hosting to 1.5.77](https://github.com/akkadotnet/Akka.Persistence.Sql/pull/661). Review the [Akka.NET 1.5.77 release notes](https://github.com/akkadotnet/akka.net/releases/tag/1.5.77) for changes to coordinated shutdown exit codes, persistence health-check status and Hosting configuration behavior.

**Build and documentation**

* [Fix restore warnings on the 1.5 branch](https://github.com/akkadotnet/Akka.Persistence.Sql/pull/629) by removing the duplicate FluentAssertions version entry and updating the Microsoft.Data.Sqlite packages to resolve SQLitePCLRaw 2.1.13.
* [Document supported queries](https://github.com/akkadotnet/Akka.Persistence.Sql/pull/659), including offsets, ordering gaps and how each current query completes.
* [Document tagged write batching](https://github.com/akkadotnet/Akka.Persistence.Sql/pull/660), including the default SQLite parameter limit before and after SQLite 3.32.0.

#### 1.5.73 November 2nd 2026 ####

**Akka.NET 1.5.73 and Microsoft.Extensions 9.0**

* [Bump Akka.NET to 1.5.73](https://github.com/akkadotnet/akka.net/releases/tag/1.5.73)
* [Bump Akka.Hosting to 1.5.73](https://github.com/akkadotnet/Akka.Hosting/releases/tag/1.5.73) - Akka.Hosting 1.5.73 requires Microsoft.Extensions 9.0 or later (previously 8.0), which applies to `Akka.Persistence.Sql.Hosting` consumers.

**LinqToDB 6 and opt-in tag-table insert batching**

* [Upgrade LinqToDB to 6.5.1 and add opt-in batched journal inserts](https://github.com/akkadotnet/Akka.Persistence.Sql/pull/616) - Backport of [#580](https://github.com/akkadotnet/Akka.Persistence.Sql/pull/580). Upgrades LinqToDB from 5.4 to 6.5.1 and adds optional batched journal inserts for SQL Server, PostgreSQL, and SQLite in `TagTable` mode. Batching remains off by default; FK installation remains a separate operator-applied migration.
* Retain Akka 1.5 and the existing .NET Standard 2.0/.NET 6 library targets. Preserve legacy `MySql.Official` provider selection and select batching from the actual provider supplied through `DataOptions`.
* Preserve independent cloned connections, external-transaction separation, configured retry/provider instances, mapping, command timeout, and query hints.
* **Compatibility:** the LinqToDB upgrade applies to all users, even with batching off. Custom LinqToDB 5 `IDataProvider` implementations must be adapted and recompiled. Configure interceptors through `DataOptions.UseInterceptor(s)`; direct post-construction interceptor additions/removals are not carried over to cloned connections. See the [batching and upgrade notes](https://github.com/akkadotnet/Akka.Persistence.Sql/blob/v1.5/README.md#tag-table-insert-batching).
* [Skip the tag-table fast insert for untagged batches and single tagged rows](https://github.com/akkadotnet/Akka.Persistence.Sql/pull/620) - When batched inserts are enabled, untagged batches use `BulkCopy` and single tagged rows use the regular row insert; batches containing tagged events keep the fast path.

**Bug Fixes**

* [Cancel SQL queries when journal streams stop](https://github.com/akkadotnet/Akka.Persistence.Sql/pull/621) - Cancel in-flight database queries when a read-journal or journal-replay stream stops, including `Offset.FromEnd` and current-query boundary lookups. Preserve the configured scheduler for refresh delays.
* [Complete the journal write queue on actor shutdown](https://github.com/akkadotnet/Akka.Persistence.Sql/pull/608) - Stopping the journal actor now explicitly completes its write queue and cancels pending write-receipt waits instead of leaving buffered writes awaiting promises that never complete.
* [Rate-limit SQL initialization retries](https://github.com/akkadotnet/Akka.Persistence.Sql/pull/602) - Failed journal and snapshot store initialization now waits asynchronously before restarting, controlled by the new `initialization-retry-delay` setting (default `1s`). An unreachable database no longer causes a tight initialization/restart loop.
* [Fix SQL materializer lifetime](https://github.com/akkadotnet/Akka.Persistence.Sql/pull/600) - Journal, snapshot store, and sequence actor materializers are now owned by their actors, so stream supervisors and journal queues no longer accumulate across actor restarts (for example, during repeated initialization failures).

**Operations and Documentation**

* [Add operator-run tag cleanup and opt-in FK migrations](https://github.com/akkadotnet/Akka.Persistence.Sql/pull/611) - PostgreSQL and SQL Server scripts for auditing and cleaning up orphaned tag rows, and for installing or rolling back an optional `ON DELETE CASCADE` foreign key from the tag table to the journal. Schema auto-initialization is unchanged; FK adoption remains optional. Includes [reproducible FK insert/delete benchmarks](https://github.com/akkadotnet/Akka.Persistence.Sql/pull/610).
* [Document database-side journal retention](https://github.com/akkadotnet/Akka.Persistence.Sql/pull/619) - Guidance and example SQL for PostgreSQL, SQL Server, MySQL, and SQLite to purge old journal events with your own SQL without leaving orphaned tag rows behind.

#### 1.5.70 July 23rd 2026 ####

**New Feature — FromEnd Query Offset**

Query the *last N events* by tag using a new `Offset.FromEnd(count)` offset type. Instead of streaming from a known forward offset, you specify how many recent events to return — useful for "get me the last 10 events tagged X" scenarios without knowing the current offset upfront.

```csharp
// Get the last 3 events tagged "green"
var lastThree = ReadJournal
    .CurrentEventsByTag("green", Offset.FromEnd(3))
    .RunWith(Sink.Seq<EventEnvelope>(), materializer);

// If fewer than 3 events exist, returns all of them
var allEvents = ReadJournal
    .CurrentEventsByTag("green", Offset.FromEnd(100))
    .RunWith(Sink.Seq<EventEnvelope>(), materializer);
```

* [Add FromEnd (last-N) query offset support](https://github.com/akkadotnet/Akka.Persistence.Sql/pull/589) - New `Offset.FromEnd(count)` query offset that resolves to the correct concrete start offset by looking up the max journal sequence. Implemented across all database providers (SQL Server, PostgreSQL, MySQL, SQLite).
* [Fix journal delete transaction retry scope](https://github.com/akkadotnet/Akka.Persistence.Sql/pull/592) - Move the configured retry policy outside the journal delete transaction so every retry uses a fresh connection and transaction. Prevents `Task.Delay` from throwing on negative delays and aborting the whole-transaction retry loop.
* [Bump Akka.NET to 1.5.70](https://github.com/akkadotnet/akka.net/releases/tag/1.5.70)
* [Bump Akka.Hosting to 1.5.70](https://github.com/akkadotnet/Akka.Hosting/releases/tag/1.5.70)

#### 1.5.67 April 28th 2026 ####

* [Bump Akka.NET to 1.5.67](https://github.com/akkadotnet/akka.net/releases/tag/1.5.67)
* [Bump Akka.Hosting to 1.5.67](https://github.com/akkadotnet/Akka.Hosting/releases/tag/1.5.67)

#### 1.5.62 March 26th 2026 ####

* [Bump Akka.NET to 1.5.62](https://github.com/akkadotnet/akka.net/releases/tag/1.5.62)
* [Bump Akka.Hosting to 1.5.62](https://github.com/akkadotnet/Akka.Hosting/releases/tag/1.5.62)
* [Fix SQL Server 2016 tag table compatibility bug](https://github.com/akkadotnet/Akka.Persistence.Sql/pull/581) - Fix `StringAggregate()` Linq2DB bug on SQLServer 2016 and below.

#### 1.5.60.1 February 14th 2026 ####

* [Bump Akka.NET to 1.5.60](https://github.com/akkadotnet/akka.net/releases/tag/1.5.60)
* [Bump Akka.Hosting to 1.5.60](https://github.com/akkadotnet/Akka.Hosting/releases/tag/1.5.60)
* [Fix linq2db assembly binding conflict](https://github.com/akkadotnet/Akka.Persistence.Sql/pull/572) - bumped `linq2db` from 5.4.1 to 5.4.1.9 to resolve assembly version mismatch that prevented projects from building when NuGet resolved the newer package version.

#### 1.5.59 January 26th 2026 ####

* [Bump Akka.NET to 1.5.59](https://github.com/akkadotnet/akka.net/releases/tag/1.5.59)
* [Bump Akka.Hosting to 1.5.59](https://github.com/akkadotnet/Akka.Hosting/releases/tag/1.5.59)

#### 1.5.55.1 October 29th 2025 ####

**Improved API**

This release introduces the simplified Akka.Hosting 1.5.55.1 API for connectivity health checks, eliminating redundant parameter passing:

**New Simplified API (Recommended):**
```csharp
journalBuilder: journal =>
{
    journal.WithConnectivityCheck(); // Options automatically accessed from builder
}
```

**Previous API (Still Supported):**
```csharp
journalBuilder: journal =>
{
    journal.WithConnectivityCheck(journalOptions); // Explicit parameter passing
}
```

The new API automatically accesses options from `builder.Options`, making the code cleaner and less error-prone. The previous API is marked as `[Obsolete]` but remains functional for backward compatibility.

* Update `WithConnectivityCheck()` extension methods to use simplified Akka.Hosting 1.5.55.1 API pattern
* Add comprehensive integration tests for simplified API
* Update documentation with examples for both API styles

#### 1.5.55 October 26th 2025 ####

* [Bump AkkaVersion and AkkaHostingVersion to 1.5.55](https://github.com/akkadotnet/akka.net/releases/tag/1.5.55)
* [Add SQL connectivity health checks for all database providers](https://github.com/akkadotnet/Akka.Persistence.Sql/pull/558)
* [Add customizable tags parameter to health check methods](https://github.com/akkadotnet/Akka.Persistence.Sql/pull/559)

Adds new `WithConnectivityCheck()` methods for proactive database connectivity verification with customizable tags. Supports all database providers (SQL Server, PostgreSQL, MySQL, SQLite).

#### 1.5.53 October 14th 2025 ####

**Critical Bug Fix**

This release fixes a critical regression introduced in v1.5.51.1 where `IWriteEventAdapter` and `IReadEventAdapter` instances were not being applied when loading events using `BySequenceNr` queries. This caused event tagging and other event adapter functionality to fail in production scenarios.

* **[Fix EventAdapter regression from v1.5.51.1](https://github.com/akkadotnet/Akka.Persistence.Sql/issues/552)** - Event adapters configured via `WithSqlPersistence()` now work correctly when the method is called multiple times (e.g., once for default persistence with adapters, then again for sharding configuration). Fixed by upgrading to Akka.NET v1.5.53 which includes the fix from [Akka.Hosting#669](https://github.com/akkadotnet/Akka.Hosting/pull/669).
* [Add runtime reproduction test for event adapter regression](https://github.com/akkadotnet/Akka.Persistence.Sql/pull/554)
* [Bump AkkaVersion and AkkaHostingVersion to 1.5.53](https://github.com/akkadotnet/akka.net/releases/tag/1.5.53)

#### 1.5.51.1 October 2nd 2025 ####

* [Fix health check registration bug in Akka.Hosting extensions](https://github.com/akkadotnet/Akka.Persistence.Sql/pull/549)
* [Add Akka.Hosting health check documentation to README](https://github.com/akkadotnet/Akka.Persistence.Sql/pull/548)

#### 1.5.51 October 1st 2025 ####

* [Bump AkkaVersion and AkkaHostingVersion to 1.5.51](https://github.com/akkadotnet/akka.net/releases/tag/1.5.51)

#### 1.5.44 June 23rd 2025 ####

* [Bump AkkaVersion and AkkaHostingVersion to 1.5.44](https://github.com/akkadotnet/akka.net/releases/tag/1.5.44)
* [Improve journal delete performance](https://github.com/akkadotnet/Akka.Persistence.Sql/pull/538)
* [Fix snapshot store `CancellationTokenSource` memory leak](https://github.com/akkadotnet/Akka.Persistence.Sql/pull/542)

#### 1.5.42 May 22nd 2025 ####

* [Bump AkkaVersion to 1.5.42](https://github.com/akkadotnet/akka.net/releases/tag/1.5.42)
* [Fix SqlServerRetryPolicy.GetNextDelay returns negative TimeSpan](https://github.com/akkadotnet/Akka.Persistence.Sql/pull/539)

#### 1.5.40.1 April 7th 2025 ####

* [Fix duplicate actor name for read journal sequencer actors](https://github.com/akkadotnet/Akka.Persistence.Sql/pull/531)
