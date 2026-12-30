#### 1.6.0-rc.2 December 29th 2026 ####

Updates Akka.NET and Akka.Hosting from 1.6.0-rc.1 to 1.6.0-rc.2. The database schema and the stored event and snapshot formats don't change.

* [Make the Hosting options work with dynamic type loading off](https://github.com/akkadotnet/Akka.Persistence.Sql/pull/653) - `WithSqlPersistence` now works with the `Akka.DynamicTypeLoading` switch off. Your code and the generated HOCON don't change. The plugin still doesn't work under Native AOT. With the switch off, register `NewtonSoftJsonSerializer` in code to read rows stored with Newtonsoft.Json, and name a serializer registered with `WithCustomSerializer` in `SqlJournalOptions.Serializer` instead of `"json"`. ([#653](https://github.com/akkadotnet/Akka.Persistence.Sql/pull/653), fixes [#597](https://github.com/akkadotnet/Akka.Persistence.Sql/issues/597))

**Changes in Akka.NET 1.6.0-rc.2 that affect this plugin**

* `WithHealthCheck()` on the journal and snapshot store now reports the `unHealthyStatus` you pass, `Degraded` by default, when the plugin is unhealthy. It used to always report `Unhealthy`. Pass `HealthStatus.Unhealthy` to keep the old status. `WithConnectivityCheck()` doesn't change. ([akka.net#9355](https://github.com/akkadotnet/akka.net/pull/9355))
* If two `WithCustomSerializer` calls bind the same event or snapshot type, the last one now wins, and a `SerializationSetup` added with `AddSetup` is no longer dropped. Either can change the serializer used for new rows. Check for types bound twice before you upgrade, and keep both serializers registered so existing rows stay readable. ([akka.net#9379](https://github.com/akkadotnet/akka.net/pull/9379))

See the [Akka.NET 1.6.0-rc.2 release notes](https://github.com/akkadotnet/akka.net/releases/tag/1.6.0-rc.2) for the other changes. If you're upgrading from 1.5, read the [SQL 1.6.0-rc.1 release notes](https://github.com/akkadotnet/Akka.Persistence.Sql/releases/tag/1.6.0-rc.1) too.

#### 1.6.0-rc.1 December 27th 2026 ####

Updates Akka.NET and Akka.Hosting from 1.6.0-beta10 to 1.6.0-rc.1.

* Akka.NET now requires an explicit serializer binding for persisted event and snapshot types by default. Register bindings for your payload types, or retain the Newtonsoft.Json fallback with `WithStrictSerialization(false)` in Akka.Hosting or `akka.actor.serialization-settings.allow-unregistered-types = true` in HOCON. Rows with a stored serializer ID still use that serializer for reads. For legacy journal and snapshot rows without a serializer ID, bind the payload type to the serializer that wrote the row, or enable the fallback if it was written with Newtonsoft.Json. See the [Akka.NET 1.6.0-rc.1 release notes](https://github.com/akkadotnet/akka.net/releases/tag/1.6.0-rc.1).

**Upgrading from 1.5**

* `Akka.Persistence.Sql` and `Akka.Persistence.Sql.Hosting` target .NET 10. Move your application and Akka.NET dependencies to the 1.6 line. See the [Akka.NET 1.6 upgrade guide](https://github.com/akkadotnet/akka.net/blob/1.6.0-rc.1/GETTING_STARTED_V1.6.md).
* Register event adapters through the `journalBuilder` callback of `WithSqlPersistence(...)` in place of `JournalOptions.Adapters`. See the [SQL 1.6.0-beta2 release notes](https://github.com/akkadotnet/Akka.Persistence.Sql/releases/tag/1.6.0-beta2).
* SQL 1.5.73 already includes LinqToDB 6 and opt-in tag-table insert batching. If you're moving from an older 1.5 release with custom LinqToDB 5 providers or interceptors, see the [LinqToDB 6 migration and SQL plugin changes](https://github.com/akkadotnet/Akka.Persistence.Sql/releases/tag/1.6.0-beta4).

For earlier 1.6 previews, see also the [1.6.0-beta3 fix for source-generated serializer manifests](https://github.com/akkadotnet/Akka.Persistence.Sql/releases/tag/1.6.0-beta3).

#### 1.6.0-beta10 December 17th 2026 ####

Built against Akka.NET 1.6.0-beta10 and Akka.Hosting 1.6.0-beta10.

* Bumped to Akka.NET and Akka.Hosting 1.6.0-beta10. ([#640](https://github.com/akkadotnet/Akka.Persistence.Sql/pull/640)) Akka.NET 1.6.0-beta10 changes the default `Ask` timeout from infinite to 5 seconds and moves Serialization V2 to MessagePack 4.1.1. See [Akka.NET v1.6 breaking changes](https://github.com/akkadotnet/akka.net/blob/dev/BREAKING_CHANGES_V1.6.md).
* NuGet sorts 1.6.0-beta10 below 1.6.0-beta2 through 1.6.0-beta9. Reference this version explicitly: an update to "latest" does not offer it.

#### 1.6.0-beta5 November 4th 2026 ####

Built against Akka.NET 1.6.0-beta5 and Akka.Hosting 1.6.0-beta5.

* NuGet publishing moves to GitHub Actions with NuGet trusted publishing (OIDC), replacing the Azure DevOps tag-triggered release pipeline. ([#626](https://github.com/akkadotnet/Akka.Persistence.Sql/pull/626))
* Fixed NU1506 and NU1903 restore warnings: removed a duplicate `FluentAssertions` `PackageVersion` entry (no project's resolved version changes) and bumped `Microsoft.Data.Sqlite` / `Microsoft.Data.Sqlite.Core` from 8.0.7 to 8.0.33 so `SQLitePCLRaw` resolves to 2.1.13 instead of 2.1.6, which is affected by GHSA-2m69-gcr7-jv3q. Only test, tooling and example projects reference these; the shipped packages are unaffected. ([#628](https://github.com/akkadotnet/Akka.Persistence.Sql/pull/628))
* Bumped to Akka.NET and Akka.Hosting 1.6.0-beta5. ([#631](https://github.com/akkadotnet/Akka.Persistence.Sql/pull/631))

#### 1.6.0-beta4 November 2nd 2026 ####

Built against Akka.NET 1.6.0-beta4.

**Breaking changes**

* [Upgrade to LinqToDB 6](https://github.com/akkadotnet/Akka.Persistence.Sql/pull/580) - LinqToDB 6 is a major dependency upgrade: custom providers and integrations using changed LinqToDB 5 provider APIs must be migrated and rebuilt. Register interceptors with `DataOptions.UseInterceptor` / `UseInterceptors`; mutations made directly with `DataConnection.AddInterceptor` / `RemoveInterceptor` after construction are not copied by `AkkaDataConnection.Clone()`.

**New features**

* [Batched tag-table journal inserts](https://github.com/akkadotnet/Akka.Persistence.Sql/pull/580) - New opt-in `tagtable-asqueryable-insert-mode` journal setting (`off` by default, `parameterized` or `inline`; `TagTableQueryableInsertMode` in Akka.Persistence.Sql.Hosting). When tags are stored in the tag table on SQL Server, PostgreSQL or SQLite, it writes journal rows and their tag rows in batched commands instead of one round-trip per event. Tune it with `tagtable-asqueryable-insert-sql-length-limit` and `tagtable-asqueryable-insert-max-parameters`. The older `use-tagtable-asqueryable-literal-insert` flag still works (`true` maps to `inline`).
* [Skip the batched tag-table insert when it cannot help](https://github.com/akkadotnet/Akka.Persistence.Sql/pull/617) - Batches with no tagged events, and writes of a single tagged event, use the standard BulkCopy path even when `tagtable-asqueryable-insert-mode` is enabled, so untagged workloads get the same throughput as `off`.
* [Optional tag-table foreign key scripts](https://github.com/akkadotnet/Akka.Persistence.Sql/pull/614) - New scripts under `scripts/TagTableForeignKey` for PostgreSQL and SQL Server to clean up orphaned tag rows and add or drop an optional foreign key from the tag table to the journal, with setup and maintenance docs.
* [Document database-side journal retention](https://github.com/akkadotnet/Akka.Persistence.Sql/pull/618) - Guidance and example SQL for PostgreSQL, SQL Server, MySQL, and SQLite to purge old journal events with your own SQL without leaving orphaned tag rows behind.

**Bug fixes**

* [Fix SQL plugin materializer lifetime](https://github.com/akkadotnet/Akka.Persistence.Sql/pull/601) - Journal and snapshot store stream materializers are now owned by their plugin actors, so their streams are cleaned up when the actor stops or fails initialization.
* [Rate-limit SQL initialization retries](https://github.com/akkadotnet/Akka.Persistence.Sql/pull/603) - New `initialization-retry-delay` setting (default `1s`) for the journal and snapshot store paces restarts when the database is unavailable, instead of looping immediately and allocating heavily. Pending retry waits are cancelled when the plugin stops.
* [Complete the journal write queue on shutdown](https://github.com/akkadotnet/Akka.Persistence.Sql/pull/607) - Pending writes no longer wait forever when the journal actor stops with writes still buffered.
* [Cancel SQL queries when journal streams stop](https://github.com/akkadotnet/Akka.Persistence.Sql/pull/609) - Cancel in-flight database queries when a read-journal or journal-replay stream stops, including `Offset.FromEnd` and current-query boundary lookups. Preserve the configured scheduler for refresh delays.
* Concrete journal DAO `Messages` queries now start when their returned source is materialized. Database errors fail that source. Existing custom DAO overrides continue to dispatch; eager work performed before an override returns its source cannot receive stream cancellation through the existing signature.
* [Fix LinqToDB 6 provider overrides and connection cloning](https://github.com/akkadotnet/Akka.Persistence.Sql/pull/615) - Preserve tag-table fast-insert provider detection when supplied `DataOptions` override the HOCON provider name, and restore the `MySql.Official` alias using the MySql.Data driver.
* Restore independent cloned connections, detached external transactions, and current query settings after the LinqToDB 6 upgrade. Reuse resolved providers and retry policies without repeating their factories; use fluent options to avoid cross-target-framework record-setter incompatibilities.

**Other changes**

* Bump Akka.NET to 1.6.0-beta4
* Bump Akka.Hosting, Akka.Persistence.Hosting and Akka.Cluster.Hosting to 1.6.0-beta4

#### 1.6.0-beta3 October 7th 2026 ####

Built against Akka.NET 1.6.0-beta3.

**Bug fix**

* Fix ACKed writes that could not be recovered when events or snapshots use a source-generated (`Akka.Serialization.V2`) serializer. Under Akka.NET 1.6.0-beta2 the plugin stored a CLR type name as the manifest instead of the serializer's own manifest ([akkadotnet/akka.net#8784](https://github.com/akkadotnet/akka.net/issues/8784), fixed in Akka.NET 1.6.0-beta3). Rows already written by 1.6.0-beta2 with a CLR type name as manifest are not repaired.

**Other changes**

* Bump Akka.NET to 1.6.0-beta3
* Bump Akka.Hosting, Akka.Persistence.Hosting and Akka.Cluster.Hosting to 1.6.0-beta3
* Add a SQLite regression test for source-generated serializers

#### 1.6.0-beta2 October 6th 2026 ####

Akka.Persistence.Sql moves to the Akka.NET 1.6 line. Built against Akka.NET 1.6.0-beta2.

**Breaking changes**

* **net10.0 only.** Akka.NET 1.6 targets net10.0 only, so `Akka.Persistence.Sql` and `Akka.Persistence.Sql.Hosting` no longer ship `netstandard2.0` or `net6.0` assemblies. Stay on the `1.5.x` releases (`v1.5` branch) if you need Akka.NET 1.5 or an older runtime.
* Requires Akka.NET 1.6.0-beta2 or later and Akka.Hosting / Akka.Persistence.Hosting 1.6.0-beta2 or later.
* `JournalOptions.Adapters` no longer exists in Akka.Persistence.Hosting 1.6. Pass event adapters through the `journalBuilder` callback of `WithSqlPersistence(...)` instead.

**Other changes**

* Bump Akka.NET to 1.6.0-beta2
* Bump Akka.Hosting, Akka.Persistence.Hosting and Akka.Cluster.Hosting to 1.6.0-beta2
* Test projects move to net10.0 and Microsoft.Extensions 10.x.
* The legacy `Akka.Persistence.Sql.Common` data-compatibility tests (which depend on the archived `Akka.Persistence.Sqlite`, `SqlServer`, `PostgreSql` and `MySql` plugins) and the Redis benchmark reference are removed from this branch. They stay on `v1.5`. The compatibility *features* (`delete-compatibility-mode`, legacy table and column name mapping, the migration scripts) are unchanged.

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
