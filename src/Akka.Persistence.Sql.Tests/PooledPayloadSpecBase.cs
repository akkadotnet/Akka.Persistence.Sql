// -----------------------------------------------------------------------
//  <copyright file="PooledPayloadSpecBase.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Akka.Persistence.Sql.Db;
using Akka.Persistence.Sql.Journal.Types;
using Akka.Serialization;
using LinqToDB;
using LinqToDB.Async;
using LinqToDB.Common;
using LinqToDB.Data.RetryPolicy;
using LinqToDB.Interceptors;
using Xunit;

namespace Akka.Persistence.Sql.Tests;

/// <summary>
/// Large SerializerV2 payloads are written from pooled memory if the driver supports it. The pool used here
/// overwrites memory as soon as it is returned, so using it too late stores wrong data.
/// </summary>
public abstract class PooledPayloadSpecBase(ITestOutputHelper output) : Akka.TestKit.Xunit.TestKit(Config, output)
{
    private const int Large = 20_000;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    private static readonly string Config = ConfigurationFactory.ParseString($$"""
        akka.actor {
            serializers {
                pooled-v2 = "{{typeof(V2Serializer).AssemblyQualifiedName}}"
                pooled-v2-sized = "{{typeof(SizedV2Serializer).AssemblyQualifiedName}}"
                pooled-v1 = "{{typeof(V1Serializer).AssemblyQualifiedName}}"
            }
            serialization-bindings {
                "{{typeof(V2Event).AssemblyQualifiedName}}" = pooled-v2
                "{{typeof(SizedV2Event).AssemblyQualifiedName}}" = pooled-v2-sized
                "{{typeof(V1Event).AssemblyQualifiedName}}" = pooled-v1
            }
        }
        """).WithFallback(SqlPersistence.DefaultConfiguration).ToString();

    protected abstract string ProviderName { get; }

    protected abstract string ConnectionString { get; }

    /// <summary>Whether the driver under test takes pooled memory. Otherwise the same tests check the byte[] path.</summary>
    protected abstract bool Supported { get; }

    /// <summary>Whether the driver stops a command whose token is already cancelled.</summary>
    protected virtual bool CancelsCommands => true;

    [Theory]
    [InlineData("", false, false)]
    [InlineData("", true, false)]
    [InlineData("", false, true)]
    [InlineData("", true, true)]
    [InlineData("tag-write-mode = Csv", false, true)]
    [InlineData("tag-write-mode = Csv", true, true)]
    [InlineData("default.journal.use-writer-uuid-column = false", false, false)]
    [InlineData("tagtable-asqueryable-insert-mode = inline", false, true)]
    [InlineData("tagtable-asqueryable-insert-mode = parameterized", false, true)]
    [InlineData("max-row-by-row-size = 1", false, false)]
    public async Task Pooled_and_array_payloads_are_stored_the_same(string settings, bool oneByOne, bool tagged)
    {
        var tags = tagged ? new[] { "a", "b" } : null;
        var events = new[] { 0, 100, 3999, 4000, 100_000 }
            .SelectMany(size => new object[]
            {
                new V2Event(Bytes(size, 1)), new SizedV2Event(Bytes(size, 2)), new V1Event(Bytes(size, 3)), Bytes(size, 4),
            })
            .ToArray();

        var stored = new List<List<JournalRow>>();
        foreach (var pooled in new[] { true, false })
        {
            await using var fixture = await JournalPayloadFixture.Create(
                Sys, ProviderName, ConnectionString, $"use-pooled-payloads = {(pooled ? "true" : "false")}\n{settings}");
            var pool = pooled ? UsePool(fixture) : null;

            if (oneByOne)
            {
                for (var i = 0; i < events.Length; i++)
                    await fixture.WriteAsync($"pid-{i:00}", [events[i]], tags);
            }
            else
                await fixture.WriteAsync("pid", events, tags);

            pool?.AssertAllReturned();
            stored.Add(await fixture.ReadAsync());
            Assert.Equal(pooled && Supported && !settings.Contains("asqueryable"), fixture.Commands.JournalValueTypes.Contains(typeof(ReadOnlyMemory<byte>)));
            Assert.Equal(tagged && !settings.Contains("Csv") ? 2 * events.Length : 0, settings.Contains("Csv") ? 0 : await fixture.CountTagsAsync());
        }

        Assert.Equal(events.Length, stored[0].Count);
        for (var i = 0; i < events.Length; i++)
        {
            var (pooled, array) = (stored[0][i], stored[1][i]);
            Assert.Equal(array.Message, pooled.Message);
            Assert.Equal(array.Identifier, pooled.Identifier);
            Assert.Equal(array.Manifest, pooled.Manifest);
            Assert.Equal(array.PersistenceId, pooled.PersistenceId);
            Assert.Equal(array.SequenceNumber, pooled.SequenceNumber);
            Assert.Equal(array.Tags, pooled.Tags);
            Assert.Equal(array.WriterUuid, pooled.WriterUuid);
            Assert.Equal(array.Deleted, pooled.Deleted);
            Assert.Equal(Payload(events[i]), pooled.Message);
        }
    }

    [Fact]
    public async Task Large_payload_in_a_batch_of_small_ones_is_stored()
    {
        // The average is below the threshold, so this batch is written into the SQL text
        await using var fixture = await JournalPayloadFixture.Create(Sys, ProviderName, ConnectionString);
        var pool = UsePool(fixture);
        var events = Enumerable.Range(0, 20).Select(i => new V2Event(Bytes(i == 7 ? Large : 10, i))).ToArray();

        await fixture.WriteAsync("pid", events);

        Assert.All(fixture.Commands.JournalParameters, count => Assert.Equal(0, count));
        Assert.Equal(events.Select(Payload), (await fixture.ReadAsync()).Select(r => r.Message));
        pool.AssertAllReturned();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task Memory_is_returned_after_the_commit(int count)
    {
        await using var fixture = await JournalPayloadFixture.Create(Sys, ProviderName, ConnectionString);
        var pool = UsePool(fixture);
        var visible = new ConcurrentQueue<int>();
        pool.Returning = () =>
        {
            // Another connection only sees the rows once they are committed
            using var connection = fixture.Factory.GetConnection();
            visible.Enqueue(connection.GetTable<JournalRow>().Count());
        };

        await fixture.WriteAsync("pid", Events(count));

        Assert.Equal(Supported ? Enumerable.Repeat(count, count) : [], visible);
        await AssertStored(fixture, "pid", count);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(3, false)]
    [InlineData(3, true)]
    public async Task Memory_of_a_failed_write_is_not_returned(int count, bool tagged)
    {
        await using var fixture = await JournalPayloadFixture.Create(Sys, ProviderName, ConnectionString);
        await fixture.WriteAsync("pid", Events(1));
        var pool = UsePool(fixture);

        // Sequence number 1 is taken
        await Assert.ThrowsAnyAsync<Exception>(() => fixture.WriteAsync("pid", Events(count), tagged ? ["a"] : null).WaitAsync(Deadline));

        pool.AssertNoneReturned(Supported ? count : 0);
        await AssertStored(fixture, "pid", 1);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task Memory_of_a_cancelled_write_is_not_returned(int count)
    {
        Assert.SkipUnless(CancelsCommands, "The driver finishes the write anyway.");
        using var cancellation = new CancellationTokenSource();
        var gate = new InsertGate { OnInsert = (_, _) => { cancellation.Cancel(); return Task.CompletedTask; } };
        await using var fixture = await JournalPayloadFixture.Create(Sys, ProviderName, ConnectionString, "", gate);
        var pool = UsePool(fixture);
        gate.Enabled = true;

        await Assert.ThrowsAnyAsync<Exception>(
            () => fixture.WriteAsync("pid", Events(count), cancellationToken: cancellation.Token).WaitAsync(Deadline));

        pool.AssertNoneReturned(Supported ? count : 0);
        gate.Enabled = false;
        Assert.Empty(await fixture.ReadAsync());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task Memory_of_a_retried_write_is_not_returned(int count)
    {
        Assert.SkipUnless(CancelsCommands, "The first attempt is made to fail by cancelling it.");
        TrackingPool pool = null!;
        var policy = new RetryOnce { BeforeRetry = () => pool.AssertNoneReturned(Supported ? count : 0) };
        var gate = new InsertGate { OnInsert = (_, _) => { policy.FailNext = true; return Task.CompletedTask; } };
        await using var fixture = await JournalPayloadFixture.Create(
            Sys, ProviderName, ConnectionString, "", o => o.UseRetryPolicy(policy), gate);
        pool = UsePool(fixture);
        gate.Enabled = true;

        await fixture.WriteAsync("pid", Events(count)).WaitAsync(Deadline);

        // The retry succeeded, but the driver may still be reading the memory for the first attempt
        Assert.Equal(1, policy.Retries);
        pool.AssertNoneReturned(Supported ? count : 0);
        await AssertStored(fixture, "pid", count);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task Memory_is_returned_when_a_retry_policy_had_nothing_to_do(int count)
    {
        var policy = new RetryOnce { BeforeRetry = () => { } };
        await using var fixture = await JournalPayloadFixture.Create(
            Sys, ProviderName, ConnectionString, "", o => o.UseRetryPolicy(policy));
        var pool = UsePool(fixture);

        await fixture.WriteAsync("pid", Events(count)).WaitAsync(Deadline);

        Assert.Equal(0, policy.Retries);
        Assert.Equal(Supported ? count : 0, pool.Returned);
        pool.AssertAllReturned();
        await AssertStored(fixture, "pid", count);
    }

    [Fact]
    public async Task Memory_is_not_returned_at_shutdown_while_the_write_is_running()
    {
        Assert.SkipUnless(CancelsCommands, "The driver finishes the write anyway.");
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new InsertGate
        {
            // Ignores the cancellation, like a driver that is busy sending
            OnInsert = async (_, _) =>
            {
                running.TrySetResult();
                await resume.Task;
            },
        };
        await using var fixture = await JournalPayloadFixture.Create(Sys, ProviderName, ConnectionString, "", gate);
        var pool = UsePool(fixture);
        gate.Enabled = true;

        var write = fixture.WriteAsync("pid", Events(3));
        await running.Task.WaitAsync(Deadline);
        fixture.Shutdown();

        // The caller stops waiting, but the write goes on
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write.WaitAsync(Deadline));
        pool.AssertNoneReturned(Supported ? 3 : 0);

        gate.Enabled = false;
        resume.SetResult();
        await Task.Delay(500);
        pool.AssertNoneReturned(Supported ? 3 : 0);
        Assert.Empty(await fixture.ReadAsync());
    }

    [Fact]
    public async Task Concurrent_writers_do_not_share_memory()
    {
        const int writers = 8, writes = 6, events = 7;
        await using var fixture = await JournalPayloadFixture.Create(Sys, ProviderName, ConnectionString);
        var pool = UsePool(fixture);

        await Task.WhenAll(Enumerable.Range(0, writers).Select(async writer =>
        {
            for (var write = 0; write < writes; write++)
                await fixture.WriteAsync($"pid-{writer}-{write}", Events(write % 3 == 0 ? 1 : events, writer * 100 + write));
        })).WaitAsync(Deadline);

        for (var writer = 0; writer < writers; writer++)
        for (var write = 0; write < writes; write++)
            await AssertStored(fixture, $"pid-{writer}-{write}", write % 3 == 0 ? 1 : events, writer * 100 + write);
        pool.AssertAllReturned();
        Assert.Equal(Supported, pool.Reused > 0);
    }

    private TrackingPool UsePool(JournalPayloadFixture fixture)
    {
        Assert.Equal(Supported, fixture.Factory.SupportsPooledPayloads);
        var pool = new TrackingPool();
        fixture.Dao.PooledSerializer!.PayloadPool = pool;
        return pool;
    }

    private static V2Event[] Events(int count, int seed = 0)
        => Enumerable.Range(0, count).Select(i => new V2Event(Bytes(Large + i, seed * 1000 + i))).ToArray();

    private static async Task AssertStored(JournalPayloadFixture fixture, string persistenceId, int count, int seed = 0)
        => Assert.Equal(Events(count, seed).Select(Payload), (await fixture.ReadAsync(persistenceId)).Select(r => r.Message));

    private static byte[] Payload(object @event) => @event is ITestEvent e ? e.Data : (byte[])@event;

    private static byte[] Bytes(int size, int seed)
    {
        var bytes = new byte[size];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    public interface ITestEvent
    {
        byte[] Data { get; }
    }

    public sealed record V2Event(byte[] Data) : ITestEvent;

    public sealed record SizedV2Event(byte[] Data) : ITestEvent;

    public sealed record V1Event(byte[] Data) : ITestEvent;

    public class V2Serializer(ExtendedActorSystem system) : SerializerV2(system)
    {
        public override int Identifier => 7_700_001;

        public override string Manifest(object obj) => "v2";

        public override int Serialize(object obj, IBufferWriter<byte> writer)
        {
            // Throws outside WithTransport, where actor references in the payload would lose their address
            Akka.Serialization.Serialization.GetCurrentTransportInformation();

            // In pieces, so that the buffer has to grow
            var data = ((ITestEvent)obj).Data;
            foreach (var piece in data.Chunk(1000))
                writer.Write(piece);
            return data.Length;
        }

        public override object Deserialize(ReadOnlySequence<byte> bytes, string manifest) => new V2Event(bytes.ToArray());
    }

    public sealed class SizedV2Serializer(ExtendedActorSystem system) : V2Serializer(system)
    {
        public override int Identifier => 7_700_002;

        public override int SizeHint(object obj) => ((ITestEvent)obj).Data.Length;
    }

    public sealed class V1Serializer(ExtendedActorSystem system) : Serializer(system)
    {
        public override int Identifier => 7_700_003;

        public override bool IncludeManifest => true;

        public override byte[] ToBinary(object obj) => ((ITestEvent)obj).Data;

        public override object FromBinary(byte[] bytes, Type type) => new V1Event(bytes);
    }

    /// <summary>Cancels a command on request, and then executes the same command again.</summary>
    private sealed class RetryOnce : IRetryPolicy
    {
        public volatile bool FailNext;

        public int Retries { get; private set; }

        public required Action BeforeRetry { get; init; }

        public TResult Execute<TResult>(Func<TResult> operation) => operation();

        public void Execute(Action operation) => operation();

        public async Task<TResult> ExecuteAsync<TResult>(Func<CancellationToken, Task<TResult>> operation, CancellationToken cancellationToken)
        {
            if (FailNext)
            {
                FailNext = false;
                await Assert.ThrowsAnyAsync<Exception>(() => operation(new CancellationToken(true)));
                BeforeRetry();
                Retries++;
            }

            return await operation(cancellationToken);
        }

        public Task ExecuteAsync(Func<CancellationToken, Task> operation, CancellationToken cancellationToken)
            => ExecuteAsync<object?>(
                async token =>
                {
                    await operation(token);
                    return null;
                },
                cancellationToken);
    }

    /// <summary>Runs code just before a journal insert is executed.</summary>
    private sealed class InsertGate : CommandInterceptor
    {
        private int _attempts;

        public volatile bool Enabled;

        public Func<int, CancellationToken, Task> OnInsert { get; init; } = (_, _) => Task.CompletedTask;

        public override async Task<Option<int>> ExecuteNonQueryAsync(
            CommandEventData eventData, DbCommand command, Option<int> result, CancellationToken cancellationToken)
        {
            if (Enabled && command.CommandText.Contains("INSERT INTO", StringComparison.OrdinalIgnoreCase))
                await OnInsert(Interlocked.Increment(ref _attempts), cancellationToken);
            return result;
        }
    }

    /// <summary>Overwrites memory when it is returned, and then hands it out again.</summary>
    private sealed class TrackingPool : ArrayPool<byte>
    {
        private readonly Lock _lock = new();
        private readonly HashSet<byte[]> _rented = new(ReferenceEqualityComparer.Instance);
        private readonly Stack<byte[]> _free = new();

        public int Returned { get; private set; }

        public int Reused { get; private set; }

        public Action? Returning { get; set; }

        public override byte[] Rent(int minimumLength)
        {
            lock (_lock)
            {
                byte[] array;
                if (_free.Count > 0 && _free.Peek().Length >= minimumLength)
                {
                    array = _free.Pop();
                    Reused++;
                }
                else
                    array = new byte[minimumLength];
                _rented.Add(array);
                return array;
            }
        }

        public override void Return(byte[] array, bool clearArray = false)
        {
            // While serializing, a buffer that is too small is returned too. Those are smaller than a payload.
            if (array.Length >= Large)
                Returning?.Invoke();

            lock (_lock)
            {
                Assert.True(_rented.Remove(array), "Returned twice, or not from this pool");
                Array.Fill(array, (byte)0xDD);
                _free.Push(array);
                if (array.Length >= Large)
                    Returned++;
            }
        }

        public void AssertAllReturned()
        {
            lock (_lock)
                Assert.Empty(_rented);
        }

        public void AssertNoneReturned(int rented)
        {
            lock (_lock)
            {
                Assert.Equal(0, Returned);
                Assert.Equal(rented, _rented.Count);
            }
        }
    }
}
