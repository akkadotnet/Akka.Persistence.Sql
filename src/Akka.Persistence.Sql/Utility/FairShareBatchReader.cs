// -----------------------------------------------------------------------
//  <copyright file="FairShareBatchReader.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Akka.Persistence.Sql.Utility
{
    /// <summary>
    ///     Combines the requests that wait in a channel into batches, at the moment a batch is read.
    /// </summary>
    /// <remarks>
    ///     Requests are grouped by key, and a batch contains all requests that wait for its keys. A key therefore
    ///     has a weight of 1, however many requests wait for it. The waiting keys are divided over the batches that
    ///     can still be started, so a burst uses all of them evenly. When only one is free, it takes as much as fits.
    ///     Intended for a single reader, which has to call <see cref="BatchFinished"/> once for every batch.
    /// </remarks>
    internal sealed class FairShareBatchReader<TKey, TRequest> : ChannelReader<List<TRequest>>
        where TKey : notnull
    {
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Func<TRequest, bool> _isCancelled;
        private readonly Func<TRequest, TKey> _keyOf;
        private readonly object _lock = new();
        private readonly int _maxBatchSize;
        private readonly int _parallelism;
        private readonly ChannelReader<TRequest> _requests;
        private readonly Dictionary<TKey, List<TRequest>> _waiting = new();
        private readonly Queue<TKey> _waitingKeys = new();
        private int _running;

        /// <param name="requests">The requests to combine. Must not be read by anyone else.</param>
        /// <param name="keyOf">Returns the key of a request.</param>
        /// <param name="isCancelled">Requests for which this returns true are dropped.</param>
        /// <param name="parallelism">Maximum number of batches that are processed at the same time.</param>
        /// <param name="maxBatchSize">Maximum number of keys in a batch.</param>
        public FairShareBatchReader(
            ChannelReader<TRequest> requests,
            Func<TRequest, TKey> keyOf,
            Func<TRequest, bool> isCancelled,
            int parallelism,
            int maxBatchSize)
        {
            _requests = requests;
            _keyOf = keyOf;
            _isCancelled = isCancelled;
            _parallelism = parallelism;
            _maxBatchSize = maxBatchSize;

            _requests.Completion.ContinueWith(
                _ => CompleteIfEmpty(),
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default);
        }

        /// <summary>
        ///     Completes when the channel has completed and all of its requests have been returned.
        /// </summary>
        public override Task Completion => _completion.Task;

        /// <summary>
        ///     Must be called when a batch has been processed, so its share is available again.
        /// </summary>
        public void BatchFinished()
            => Interlocked.Decrement(ref _running);

        public override ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default)
        {
            lock (_lock)
            {
                if (_waitingKeys.Count > 0)
                    return new ValueTask<bool>(true);
            }

            return _requests.WaitToReadAsync(cancellationToken);
        }

        public override bool TryRead([MaybeNullWhen(false)] out List<TRequest> batch)
        {
            lock (_lock)
            {
                CollectRequests();
                batch = TakeBatch();
            }

            if (_requests.Completion.IsCompleted)
                CompleteIfEmpty();

            if (batch is null)
                return false;

            Interlocked.Increment(ref _running);
            return true;
        }

        private void CollectRequests()
        {
            while (_requests.TryRead(out var request))
            {
                var key = _keyOf(request);
                if (!_waiting.TryGetValue(key, out var sameKey))
                {
                    _waiting.Add(key, sameKey = new List<TRequest>());
                    _waitingKeys.Enqueue(key);
                }

                sameKey.Add(request);
            }
        }

        private List<TRequest>? TakeBatch()
        {
            // At least 1, because the reader only asks for a batch that it can start.
            var free = Math.Max(1, _parallelism - Volatile.Read(ref _running));
            // Rounded up to a size that is used for queries anyway, instead of filling the rest with unused keys.
            var share = KeyFilter.FixedSize(Math.Min(_maxBatchSize, (_waitingKeys.Count + free - 1) / free), _maxBatchSize);

            List<TRequest>? batch = null;
            while (share > 0 && _waitingKeys.TryDequeue(out var key))
            {
                _waiting.Remove(key, out var sameKey);
                sameKey!.RemoveAll(request => _isCancelled(request));
                if (sameKey.Count == 0)
                    continue;

                share--;
                if (batch is null)
                    batch = sameKey;
                else
                    batch.AddRange(sameKey);
            }

            return batch;
        }

        private void CompleteIfEmpty()
        {
            lock (_lock)
            {
                // The input channel can complete while requests are still waiting here.
                if (_waitingKeys.Count > 0)
                    return;
            }

            if (_requests.Completion.IsFaulted)
                _completion.TrySetException(_requests.Completion.Exception!.InnerExceptions);
            else
                _completion.TrySetResult();
        }
    }
}
