// -----------------------------------------------------------------------
//  <copyright file="BatchedReadQueue.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Akka.Streams;
using Akka.Streams.Dsl;

namespace Akka.Persistence.Sql.Utility
{
    /// <summary>
    ///     Answers many concurrent single-key reads with a bounded number of multi-key reads.
    /// </summary>
    /// <remarks>
    ///     A request is read immediately while fewer than <c>parallelism</c> reads are running, so an idle
    ///     queue adds no waiting time. Requests that are waiting when a read starts are combined, see
    ///     <see cref="FairShareBatchReader{TKey,TRequest}"/>. At most <c>parallelism</c> connections are therefore in
    ///     use at any time. A request never joins a read that is already running, because its result could be outdated.
    /// </remarks>
    internal sealed class BatchedReadQueue<TKey, TResult> : IDisposable
        where TKey : notnull
        where TResult : class
    {
        private readonly FairShareBatchReader<TKey, Request> _batches;
        private readonly Func<IReadOnlyList<TKey>, CancellationToken, Task<IReadOnlyDictionary<TKey, TResult>>> _read;
        private readonly Channel<Request> _requests;
        private readonly CancellationToken _shutdownToken;
        private readonly Task _terminated;

        /// <param name="parallelism">Maximum number of reads running at the same time.</param>
        /// <param name="maxBatchSize">Maximum number of distinct keys in one read.</param>
        /// <param name="read">
        ///     Reads the given distinct keys. Keys missing from the returned dictionary have no result.
        /// </param>
        /// <param name="offloadReads">
        ///     If true, reads start on the thread pool. If false, they start inside the stream, where a read that does
        ///     not run asynchronously holds up all others. In that case <paramref name="parallelism"/> should be 1,
        ///     or the waiting requests are divided over reads that can not run at the same time.
        /// </param>
        /// <param name="materializer">Runs the stream that forms the batches.</param>
        /// <param name="shutdownToken">Cancels all running reads and waiting callers.</param>
        public BatchedReadQueue(
            int parallelism,
            int maxBatchSize,
            Func<IReadOnlyList<TKey>, CancellationToken, Task<IReadOnlyDictionary<TKey, TResult>>> read,
            bool offloadReads,
            IMaterializer materializer,
            CancellationToken shutdownToken)
        {
            _read = read;
            _shutdownToken = shutdownToken;
            _requests = Channel.CreateUnbounded<Request>(new UnboundedChannelOptions { SingleReader = true });

            _batches = new FairShareBatchReader<TKey, Request>(
                _requests.Reader,
                static request => request.Key,
                static request => request.CancellationToken.IsCancellationRequested,
                parallelism,
                maxBatchSize);

            _terminated = Source.ChannelReader<List<Request>>(_batches)
                .SelectAsyncUnordered(parallelism, batch => offloadReads ? Task.Run(() => RunBatch(batch)) : RunBatch(batch))
                .WatchTermination(Keep.Right)
                .To(Sink.Ignore<Done>())
                .Run(materializer);

            _terminated.ContinueWith(
                task => _requests.Writer.TryComplete(task.Exception?.GetBaseException()),
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default);
        }

        /// <summary>
        ///     Reads a single key. Returns <c>null</c> if there is no result for it.
        /// </summary>
        public async Task<TResult?> ReadAsync(TKey key, CancellationToken cancellationToken)
        {
            // Linked before queueing, so cancelling releases the caller even if its batch is never run.
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownToken);
            cts.Token.ThrowIfCancellationRequested();

            var request = new Request(key, cancellationToken);
            if (!_requests.Writer.TryWrite(request))
                throw QueueClosed();

            try
            {
                // A stream that stops drops the requests it has not started to read, and nothing completes them.
                await Task.WhenAny(request.Completion.Task, _terminated).WaitAsync(cts.Token);
                if (!request.Completion.Task.IsCompleted)
                    throw QueueClosed();

                return await request.Completion.Task;
            }
            finally
            {
                // Nothing completes a cancelled request that was still waiting. WhenAny would stay registered with
                // the stream for each of them, until the stream ends.
                request.Completion.TrySetCanceled(CancellationToken.None);
            }
        }

        public void Dispose()
            => _requests.Writer.TryComplete();

        private async Task<Done> RunBatch(List<Request> batch)
        {
            try
            {
                await ReadAndComplete(batch);
            }
            catch (Exception) when (batch.Count > 1 && HasWaitingCallers(batch))
            {
                await ReadKeysSeparately(batch);
            }
            catch (Exception e)
            {
                Fail(batch, e);
            }
            finally
            {
                // Before the stream asks for the next batch, which depends on the number of running reads.
                _batches.BatchFinished();
            }

            return Done.Instance;
        }

        private async Task ReadAndComplete(List<Request> batch)
        {
            var results = await ReadBatch(batch);
            foreach (var request in batch)
                request.Completion.TrySetResult(results.GetValueOrDefault(request.Key));
        }

        /// <summary>
        ///     Every caller reports a failure to its circuit breaker, so a single error of a large batch would be enough
        ///     to open it. The snapshot store allows only 5 failures. The keys of a failed batch are therefore read once
        ///     more, each on its own, because the error could also be caused by one of them.
        /// </summary>
        private async Task ReadKeysSeparately(List<Request> batch)
        {
            var failuresInARow = 0;
            Exception? failure = null;
            foreach (var sameKey in batch.GroupBy(static request => request.Key).Select(static group => group.ToList()))
            {
                // Two different keys in a row: the database is the problem. Do not wait for it with every other key.
                if (failuresInARow == 2)
                {
                    Fail(sameKey, failure!);
                    continue;
                }

                // Cancelled, so nobody needs the result.
                if (!HasWaitingCallers(sameKey))
                    continue;

                try
                {
                    await ReadAndComplete(sameKey);
                    failuresInARow = 0;
                }
                catch (Exception e)
                {
                    Fail(sameKey, e);
                    // A cancelled read says nothing about the database.
                    if (HasWaitingCallers(sameKey))
                    {
                        failure = e;
                        failuresInARow++;
                    }
                }
            }
        }

        private static void Fail(List<Request> batch, Exception cause)
        {
            foreach (var request in batch)
                request.Fail(cause);
        }

        private bool HasWaitingCallers(List<Request> batch)
            => !_shutdownToken.IsCancellationRequested &&
               batch.Exists(static request => !request.CancellationToken.IsCancellationRequested);

        private async Task<IReadOnlyDictionary<TKey, TResult>> ReadBatch(List<Request> batch)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownToken);

            // One cancelled caller must not cancel the read for the others, but a read nobody waits for
            // anymore has to stop, or an unresponsive database would occupy the read slots forever.
            var waiting = batch.Count;
            var registrations = new List<CancellationTokenRegistration>(batch.Count);
            try
            {
                foreach (var request in batch)
                {
                    registrations.Add(
                        request.CancellationToken.Register(
                            () =>
                            {
                                if (Interlocked.Decrement(ref waiting) == 0)
                                    cts.Cancel();
                            }));
                }

                return await _read(batch.Select(static request => request.Key).Distinct().ToList(), cts.Token);
            }
            finally
            {
                foreach (var registration in registrations)
                    await registration.DisposeAsync();
            }
        }

        private InvalidOperationException QueueClosed()
            => new("Failed to read, the read queue was closed.", _terminated.Exception?.GetBaseException());

        private sealed class Request
        {
            public Request(TKey key, CancellationToken cancellationToken)
            {
                Key = key;
                CancellationToken = cancellationToken;
            }

            public TKey Key { get; }
            public CancellationToken CancellationToken { get; }
            public TaskCompletionSource<TResult?> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public void Fail(Exception cause)
            {
                Completion.TrySetException(cause);
                // The caller may have been cancelled in the meantime. Observe the exception for it.
                _ = Completion.Task.Exception;
            }
        }
    }
}
