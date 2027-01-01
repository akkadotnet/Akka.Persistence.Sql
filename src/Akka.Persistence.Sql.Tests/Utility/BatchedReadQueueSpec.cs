// -----------------------------------------------------------------------
//  <copyright file="BatchedReadQueueSpec.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Akka.Persistence.Sql.Utility;
using Akka.Streams;
using Xunit;

namespace Akka.Persistence.Sql.Tests.Utility
{
    public class BatchedReadQueueSpec : Akka.TestKit.Xunit.TestKit
    {
        private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

        private readonly ConcurrentQueue<Read> _reads = new();
        private readonly SemaphoreSlim _readStarted = new(0);
        private readonly CancellationTokenSource _shutdown = new();

        public BatchedReadQueueSpec(ITestOutputHelper output) : base(output: output)
        {
        }

        [Fact(DisplayName = "A request on an idle queue is read on its own")]
        public async Task IdleQueue()
        {
            using var queue = CreateQueue(parallelism: 2, batchSize: 10);
            var result = queue.ReadAsync("a", CancellationToken.None);

            var read = await NextRead();
            Assert.Equal(["a"], read.Keys);
            read.Complete();

            Assert.Equal("result-a", await result.WaitAsync(Deadline));
        }

        [Fact(DisplayName = "Requests are batched while all reads are busy, up to the batch size and parallelism")]
        public async Task BoundedReads()
        {
            using var queue = CreateQueue(parallelism: 2, batchSize: 10);
            var results = new List<Task<string?>> { queue.ReadAsync("busy-1", CancellationToken.None) };
            var first = await NextRead();
            results.Add(queue.ReadAsync("busy-2", CancellationToken.None));
            var second = await NextRead();

            results.AddRange(Enumerable.Range(0, 100).Select(i => queue.ReadAsync($"key-{i}", CancellationToken.None)));
            Assert.False(await _readStarted.WaitAsync(200), "A third read was started with parallelism 2");

            first.Complete();
            second.Complete();
            var all = Task.WhenAll(results);
            var sizes = new List<int>();
            while (sizes.Sum() < 100)
            {
                var read = await NextRead();
                sizes.Add(read.Keys.Count);
                read.Complete();
            }

            await all.WaitAsync(Deadline);
            Assert.All(sizes, size => Assert.InRange(size, 1, 10));
            Assert.InRange(sizes.Count, 10, 13);
        }

        [Fact(DisplayName = "Reads that complete synchronously are batched without offloading them")]
        public async Task SynchronousReads()
        {
            using var firstStarted = new SemaphoreSlim(0);
            using var release = new ManualResetEventSlim();
            var sizes = new ConcurrentQueue<int>();
            using var queue = new BatchedReadQueue<string, string>(
                parallelism: 1,
                maxBatchSize: 10,
                read: (keys, _) =>
                {
                    sizes.Enqueue(keys.Count);
                    firstStarted.Release();
                    release.Wait(Deadline);
                    return Task.FromResult<IReadOnlyDictionary<string, string>>(keys.ToDictionary(k => k, k => $"result-{k}"));
                },
                offloadReads: false,
                materializer: ActorMaterializer.Create(Sys),
                shutdownToken: _shutdown.Token);

            var first = queue.ReadAsync("first", CancellationToken.None);
            Assert.True(await firstStarted.WaitAsync(Deadline));
            var others = Enumerable.Range(0, 15).Select(i => queue.ReadAsync($"key-{i}", CancellationToken.None)).ToArray();
            release.Set();

            Assert.Equal("result-first", await first.WaitAsync(Deadline));
            Assert.Equal(Enumerable.Range(0, 15).Select(i => $"result-key-{i}"), await Task.WhenAll(others).WaitAsync(Deadline));
            Assert.Equal([1, 10, 5], sizes);
        }

        [Fact(DisplayName = "A request does not join a running read of the same key, but one that is waiting")]
        public async Task SameKey()
        {
            using var queue = CreateQueue(parallelism: 1, batchSize: 1);
            var running = queue.ReadAsync("a", CancellationToken.None);
            var first = await NextRead();

            var waiting = Enumerable.Range(0, 5).Select(_ => queue.ReadAsync("a", CancellationToken.None)).ToArray();
            first.Complete();
            Assert.Equal("result-a", await running.WaitAsync(Deadline));
            Assert.All(waiting, request => Assert.False(request.IsCompleted));

            var second = await NextRead();
            Assert.Equal(["a"], second.Keys);
            second.Complete();
            Assert.All(await Task.WhenAll(waiting).WaitAsync(Deadline), result => Assert.Equal("result-a", result));
            Assert.Empty(_reads);
        }

        [Fact(DisplayName = "Keys without a result complete with null when other keys of the batch have one")]
        public async Task PartialResult()
        {
            using var queue = CreateQueue(parallelism: 1, batchSize: 10);
            var (busy, blocker) = await Block(queue);
            var found = queue.ReadAsync("a", CancellationToken.None);
            var missing = queue.ReadAsync("missing", CancellationToken.None);
            var sameKey = queue.ReadAsync("a", CancellationToken.None);
            blocker.Complete();

            await CompleteReadsUntil(Task.WhenAll(busy, found, missing, sameKey));

            Assert.Equal("result-a", await found);
            Assert.Null(await missing);
            Assert.Equal("result-a", await sameKey);
        }

        [Fact(DisplayName = "A failed read fails its own requests and the queue keeps working")]
        public async Task FailedRead()
        {
            using var queue = CreateQueue(parallelism: 1, batchSize: 10);
            var failed = queue.ReadAsync("a", CancellationToken.None);
            (await NextRead()).Fail(new ApplicationException("boom"));
            await Assert.ThrowsAsync<ApplicationException>(() => failed.WaitAsync(Deadline));

            var result = queue.ReadAsync("b", CancellationToken.None);
            (await NextRead()).Complete();
            Assert.Equal("result-b", await result.WaitAsync(Deadline));
        }

        [Fact(DisplayName = "The keys of a failed batch are read separately before its requests fail")]
        public async Task FailedBatch()
        {
            using var queue = CreateQueue(parallelism: 1, batchSize: 10);
            var (_, blocker) = await Block(queue);
            string[] keys = ["a", "b", "a"];
            var requests = keys.Select(key => queue.ReadAsync(key, CancellationToken.None)).ToArray();
            // Let all requests reach the batch before the only read slot is released.
            await Task.Delay(200);
            blocker.Complete();

            (await NextRead()).Fail(new ApplicationException("batch"));
            foreach (var key in new[] { "a", "b" })
            {
                var retry = await NextRead();
                Assert.Equal([key], retry.Keys);
                retry.Complete();
            }

            Assert.Equal(new[] { "result-a", "result-b", "result-a" }, await Task.WhenAll(requests).WaitAsync(Deadline));
        }

        [Fact(DisplayName = "An unavailable database is not asked for every key of a failed batch")]
        public async Task FailedBatchWithoutDatabase()
        {
            using var queue = CreateQueue(parallelism: 1, batchSize: 10);
            var (_, blocker) = await Block(queue);
            var requests = Enumerable.Range(0, 10).Select(i => queue.ReadAsync($"key-{i}", CancellationToken.None)).ToArray();
            await Task.Delay(200);
            blocker.Complete();

            foreach (var error in new[] { "batch", "first", "second" })
                (await NextRead()).Fail(new ApplicationException(error));

            var errors = new List<string>();
            foreach (var request in requests)
                errors.Add((await Assert.ThrowsAsync<ApplicationException>(() => request.WaitAsync(Deadline))).Message);
            Assert.Equal(Enumerable.Repeat("second", 9).Prepend("first"), errors);

            // The queue works again as soon as the database does.
            var next = queue.ReadAsync("next", CancellationToken.None);
            (await NextRead()).Complete();
            Assert.Equal("result-next", await next.WaitAsync(Deadline));
        }

        [Fact(DisplayName = "Cancelled requests of a failed batch do not fail the others")]
        public async Task FailedBatchWithCancelledRequests()
        {
            using var queue = CreateQueue(parallelism: 1, batchSize: 10);
            var (_, blocker) = await Block(queue);
            using var cts1 = new CancellationTokenSource();
            using var cts2 = new CancellationTokenSource();
            _ = queue.ReadAsync("a", cts1.Token);
            _ = queue.ReadAsync("b", cts2.Token);
            var last = queue.ReadAsync("c", CancellationToken.None);
            await Task.Delay(200);
            blocker.Complete();
            (await NextRead()).Fail(new ApplicationException("batch"));

            foreach (var (key, cts) in new[] { ("a", cts1), ("b", cts2) })
            {
                Assert.Equal([key], (await NextRead()).Keys);
                cts.Cancel();
            }

            (await NextRead()).Complete();
            Assert.Equal("result-c", await last.WaitAsync(Deadline));
        }

        [Fact(DisplayName = "Cancelling a request releases its caller, but only cancels the read when nobody waits for it")]
        public async Task Cancellation()
        {
            using var queue = CreateQueue(parallelism: 1, batchSize: 10);
            var (_, blocker) = await Block(queue);
            using var cts1 = new CancellationTokenSource();
            using var cts2 = new CancellationTokenSource();
            var request1 = queue.ReadAsync("a", cts1.Token);
            var request2 = queue.ReadAsync("b", cts2.Token);
            // Let both requests reach the batch before the only read slot is released.
            await Task.Delay(200);
            blocker.Complete();
            var read = await NextRead();
            Assert.Equal(2, read.Keys.Count);

            cts1.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request1.WaitAsync(Deadline));
            Assert.False(read.Token.IsCancellationRequested);

            cts2.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request2.WaitAsync(Deadline));
            Assert.True(read.Token.IsCancellationRequested);

            var next = queue.ReadAsync("c", CancellationToken.None);
            (await NextRead()).Complete();
            Assert.Equal("result-c", await next.WaitAsync(Deadline));
        }

        [Fact(DisplayName = "A key that can not be read does not fail the other requests of its batch")]
        public async Task FailingKey()
        {
            using var queue = CreateQueue(parallelism: 1, batchSize: 10);
            var (_, blocker) = await Block(queue);
            string[] keys = ["a", "bad", "b", "c"];
            var requests = keys.Select(key => queue.ReadAsync(key, CancellationToken.None)).ToArray();
            await Task.Delay(200);
            blocker.Complete();

            var done = Task.WhenAll(requests).WaitAsync(Deadline);
            while (!done.IsCompleted)
            {
                if (!await _readStarted.WaitAsync(20) || !_reads.TryDequeue(out var read))
                    continue;

                if (read.Keys.Contains("bad"))
                    read.Fail(new ApplicationException("bad"));
                else
                    read.Complete();
            }

            await Assert.ThrowsAsync<ApplicationException>(() => requests[1]);
            Assert.Equal("result-a", await requests[0]);
            Assert.Equal("result-b", await requests[2]);
            Assert.Equal("result-c", await requests[3]);
        }

        [Fact(DisplayName = "Requests that are cancelled while they wait leave nothing behind")]
        public async Task CancelledRequestsAreReleased()
        {
            const int count = 10_000;
            using var queue = CreateQueue(parallelism: 1, batchSize: 10);
            var (_, blocker) = await Block(queue);
            using (var cts = new CancellationTokenSource())
            {
                var requests = Enumerable.Range(0, count).Select(i => queue.ReadAsync($"key-{i}", cts.Token)).ToArray();
                cts.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.WhenAll(requests).WaitAsync(Deadline));
            }

            blocker.Complete();
            var next = queue.ReadAsync("next", CancellationToken.None);
            (await NextRead()).Complete();
            await next.WaitAsync(Deadline);

            // Every waiting request is a continuation of the task that ends with the stream, as long as the store runs.
            var terminated = (Task)typeof(BatchedReadQueue<string, string>)
                .GetField("_terminated", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(queue)!;
            var continuations = typeof(Task).GetField("m_continuationObject", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await AwaitAssertAsync(
                () =>
                {
                    var left = continuations.GetValue(terminated) is List<object?> list
                        ? list.ToArray().Count(static item => item is not null)
                        : 1;
                    Assert.InRange(left, 0, 10);
                },
                Deadline);
        }

        [Fact(DisplayName = "Shutdown cancels running and queued requests")]
        public async Task ShutdownToken()
        {
            using var queue = CreateQueue(parallelism: 1, batchSize: 10);
            var (busy, blocker) = await Block(queue);
            var queued = queue.ReadAsync("a", CancellationToken.None);

            _shutdown.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => busy.WaitAsync(Deadline));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued.WaitAsync(Deadline));
            Assert.True(blocker.Token.IsCancellationRequested);
        }

        [Fact(DisplayName = "Requests are rejected once the stream has stopped")]
        public async Task StoppedStream()
        {
            var materializer = ActorMaterializer.Create(Sys);
            using var queue = CreateQueue(parallelism: 1, batchSize: 10, materializer);
            materializer.Shutdown();

            await AwaitAssertAsync(
                async () =>
                {
                    using var cts = new CancellationTokenSource(100);
                    await Assert.ThrowsAsync<InvalidOperationException>(() => queue.ReadAsync("a", cts.Token));
                },
                Deadline);
        }

        [Fact(DisplayName = "Requests that are waiting when the stream stops are rejected")]
        public async Task StoppedStreamWithWaitingRequests()
        {
            var materializer = ActorMaterializer.Create(Sys);
            using var queue = CreateQueue(parallelism: 1, batchSize: 2, materializer);
            await Block(queue);
            // Two requests fill the batch that waits inside the stream, the third one stays in the channel.
            var waiting = new[] { "a", "b", "c" }.Select(key => queue.ReadAsync(key, CancellationToken.None)).ToArray();
            await Task.Delay(200);

            materializer.Shutdown();

            foreach (var request in waiting)
                await Assert.ThrowsAsync<InvalidOperationException>(() => request.WaitAsync(Deadline));
        }

        protected override void AfterAll()
        {
            _shutdown.Cancel();
            base.AfterAll();
        }

        private BatchedReadQueue<string, string> CreateQueue(int parallelism, int batchSize, IMaterializer? materializer = null)
            => new(
                parallelism,
                batchSize,
                (keys, token) =>
                {
                    var read = new Read(keys, token);
                    _reads.Enqueue(read);
                    _readStarted.Release();
                    return read.Result;
                },
                offloadReads: true,
                materializer ?? ActorMaterializer.Create(Sys),
                _shutdown.Token);

        private async Task<(Task<string?> Request, Read Read)> Block(BatchedReadQueue<string, string> queue)
        {
            var request = queue.ReadAsync("blocker", CancellationToken.None);
            return (request, await NextRead());
        }

        private async Task CompleteReadsUntil(Task requests)
        {
            // Fails after the deadline, or the loop would never end if a request is not completed.
            var done = requests.WaitAsync(Deadline);
            while (!done.IsCompleted)
            {
                if (await _readStarted.WaitAsync(20) && _reads.TryDequeue(out var read))
                    read.Complete();
            }

            await done;
        }

        private async Task<Read> NextRead()
        {
            Assert.True(await _readStarted.WaitAsync(Deadline), "No read was started");
            Assert.True(_reads.TryDequeue(out var read));
            return read;
        }

        private sealed class Read
        {
            private readonly TaskCompletionSource<IReadOnlyDictionary<string, string>> _result =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public Read(IReadOnlyList<string> keys, CancellationToken token)
            {
                Keys = keys;
                Token = token;
                token.Register(() => _result.TrySetCanceled(token));
            }

            public IReadOnlyList<string> Keys { get; }
            public CancellationToken Token { get; }
            public Task<IReadOnlyDictionary<string, string>> Result => _result.Task;

            public void Complete()
                => _result.TrySetResult(Keys.Where(k => k != "missing").ToDictionary(k => k, k => $"result-{k}"));

            public void Fail(Exception cause)
                => _result.TrySetException(cause);
        }
    }
}
