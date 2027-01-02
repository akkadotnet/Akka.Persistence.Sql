// -----------------------------------------------------------------------
//  <copyright file="JournalPayloadFixture.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Akka.Event;
using Akka.Persistence.Journal;
using Akka.Persistence.Sql.Config;
using Akka.Persistence.Sql.Db;
using Akka.Persistence.Sql.Journal.Dao;
using Akka.Persistence.Sql.Journal.Types;
using Akka.Streams;
using LinqToDB;
using LinqToDB.Async;
using LinqToDB.Interceptors;

namespace Akka.Persistence.Sql.Tests;

/// <summary>A journal DAO on its own tables, which records the insert commands it sends.</summary>
internal sealed class JournalPayloadFixture : IAsyncDisposable
{
    private readonly CancellationTokenSource _shutdown = new();
    private readonly ActorMaterializer _materializer;

    private JournalPayloadFixture(ActorSystem system, string providerName, string connectionString, string settings, Func<DataOptions, DataOptions> configure, IInterceptor[] interceptors)
    {
        // Short, because MySQL limits the index names made from it to 64 characters
        var journalTable = $"pl_{Guid.NewGuid().ToString("N")[..12]}";
        Commands = new InsertRecorder(journalTable, $"{journalTable}_tags");
        var config = new JournalConfig(
            ConfigurationFactory.ParseString($$"""
                    provider-name = "{{providerName}}"
                    connection-string = "{{connectionString}}"
                    {{settings}}
                    default.journal.table-name = "{{journalTable}}"
                    default.metadata.table-name = "{{journalTable}}_metadata"
                    default.tag.table-name = "{{journalTable}}_tags"
                    """)
                .WithFallback(SqlPersistence.DefaultJournalConfiguration));
        var options = new DataOptions().UseConnectionString(providerName, config.ConnectionString).UseInterceptor(Commands);
        foreach (var interceptor in interceptors)
            options = options.UseInterceptor(interceptor);

        Factory = new AkkaPersistenceDataConnectionFactory(config.WithDataOptions(configure(options)));
        _materializer = ActorMaterializer.Create((ExtendedActorSystem)system, ActorMaterializerSettings.Create(system));
        Dao = new ByteArrayJournalDao(
            system.Scheduler.Advanced, _materializer, Factory, config, system.Serialization,
            Logging.GetLogger(system, nameof(JournalPayloadFixture)), "payload-test", _shutdown.Token);
    }

    public AkkaPersistenceDataConnectionFactory Factory { get; }
    public ByteArrayJournalDao Dao { get; }
    public InsertRecorder Commands { get; }

    public static Task<JournalPayloadFixture> Create(
        ActorSystem system, string providerName, string connectionString, string settings = "", params IInterceptor[] interceptors)
        => Create(system, providerName, connectionString, settings, static options => options, interceptors);

    public static async Task<JournalPayloadFixture> Create(
        ActorSystem system, string providerName, string connectionString, string settings,
        Func<DataOptions, DataOptions> configure, params IInterceptor[] interceptors)
    {
        var fixture = new JournalPayloadFixture(system, providerName, connectionString, settings, configure, interceptors);
        await fixture.Dao.InitializeTables(CancellationToken.None);
        fixture.Commands.Clear();
        return fixture;
    }

    /// <summary>Writes the payloads as one atomic write, so they always share a batch.</summary>
    public async Task WriteAsync(
        string persistenceId, IEnumerable<object> payloads, string[]? tags = null, CancellationToken cancellationToken = default)
    {
        var events = payloads
            .Select((p, i) => (IPersistentRepresentation)new Persistent(
                tags is null ? p : new Tagged(p, tags.ToImmutableHashSet()), i + 1, persistenceId, writerGuid: "writer"))
            .ToImmutableList();
        var rejections = await Dao.AsyncWriteMessages([new AtomicWrite(events)], cancellationToken);
        if (rejections.Single() is { } rejection)
            throw rejection;
    }

    public async Task<List<JournalRow>> ReadAsync(string? persistenceId = null)
    {
        await using var connection = Factory.GetConnection();
        return await connection.GetTable<JournalRow>()
            .Where(r => persistenceId == null || r.PersistenceId == persistenceId)
            .OrderBy(r => r.PersistenceId).ThenBy(r => r.SequenceNumber)
            .ToListAsync();
    }

    public async Task<int> CountTagsAsync()
    {
        await using var connection = Factory.GetConnection();
        return await connection.GetTable<JournalTagRow>().CountAsync();
    }

    public void Shutdown() => _shutdown.Cancel();

    public async ValueTask DisposeAsync()
    {
        Dao.CompleteWriteQueue();
        await _shutdown.CancelAsync();
        _materializer.Shutdown();
        await _materializer.Supervisor.GracefulStop(TimeSpan.FromSeconds(5));
        _shutdown.Dispose();
    }
}

internal sealed class InsertRecorder(string journalTable, string tagTable) : CommandInterceptor
{
    private readonly ConcurrentQueue<(string Table, int Parameters, Type[] Types)> _inserts = new();

    /// <summary>Parameter count of every journal INSERT sent.</summary>
    public int[] JournalParameters => Parameters(journalTable);

    /// <summary>Parameter count of every tag INSERT sent.</summary>
    public int[] TagParameters => Parameters(tagTable);

    /// <summary>The .NET types of all journal parameter values.</summary>
    public Type[] JournalValueTypes
        => _inserts.Where(i => i.Table == journalTable).SelectMany(i => i.Types).Distinct().ToArray();

    public void Clear() => _inserts.Clear();

    private int[] Parameters(string table) => _inserts.Where(i => i.Table == table).Select(i => i.Parameters).ToArray();

    public override DbCommand CommandInitialized(CommandEventData eventData, DbCommand command)
    {
        if (!command.CommandText.Contains("INSERT INTO", StringComparison.OrdinalIgnoreCase))
            return command;

        // The tag table's name starts with the journal table's name
        var table = command.CommandText.Contains(tagTable) ? tagTable : journalTable;
        _inserts.Enqueue((
            table,
            command.Parameters.Count,
            command.Parameters.Cast<DbParameter>().Select(p => p.Value?.GetType() ?? typeof(object)).ToArray()));
        return command;
    }
}
