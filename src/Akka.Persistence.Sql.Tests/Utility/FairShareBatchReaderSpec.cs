// -----------------------------------------------------------------------
//  <copyright file="FairShareBatchReaderSpec.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Channels;
using System.Threading.Tasks;
using Akka.Persistence.Sql.Utility;
using Xunit;

namespace Akka.Persistence.Sql.Tests.Utility
{
    public class FairShareBatchReaderSpec
    {
        private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

        private readonly Channel<Request> _channel = Channel.CreateUnbounded<Request>(new UnboundedChannelOptions { SingleReader = true });

        [Theory(DisplayName = "A burst should be divided over the free batches, in sizes that are used for queries")]
        [InlineData(1, new[] { 1 })]
        [InlineData(3, new[] { 1, 1, 1 })]
        [InlineData(5, new[] { 2, 1, 1, 1 })]
        [InlineData(9, new[] { 4, 2, 2, 1 })]
        [InlineData(16, new[] { 4, 4, 4, 4 })]
        [InlineData(30, new[] { 8, 8, 8, 6 })]
        [InlineData(100, new[] { 10, 10, 10, 10 })]
        public void Burst(int keys, int[] expected)
        {
            var reader = CreateReader(parallelism: 4, maxBatchSize: 10);
            Write(Enumerable.Range(0, keys).Select(i => $"key-{i}"));

            var sizes = new List<int>();
            while (sizes.Count < 4 && reader.TryRead(out var batch))
                sizes.Add(batch.Count);

            Assert.Equal(expected, sizes);
        }

        [Fact(DisplayName = "The only free batch should take as many waiting keys as fit")]
        public void OneFreeBatch()
        {
            var reader = CreateReader(parallelism: 4, maxBatchSize: 10);
            for (var i = 0; i < 4; i++)
            {
                Write([$"busy-{i}"]);
                Assert.Single(Read(reader));
            }

            Write(Enumerable.Range(0, 15).Select(i => $"key-{i}"));
            reader.BatchFinished();
            Assert.Equal(Enumerable.Range(0, 10).Select(i => $"key-{i}"), Read(reader));

            reader.BatchFinished();
            reader.BatchFinished();
            Assert.Equal(["key-10", "key-11", "key-12", "key-13"], Read(reader));
            Assert.Equal(["key-14"], Read(reader));
        }

        [Fact(DisplayName = "Requests for a waiting key should join it without counting towards the batch size")]
        public void SameKey()
        {
            var reader = CreateReader(parallelism: 1, maxBatchSize: 2);
            Write(["a", "a", "b", "c", "a", "b", "d"]);

            Assert.Equal(["a", "a", "a", "b", "b"], Read(reader));
            reader.BatchFinished();

            // The key is no longer waiting, so a new request for it starts at the end.
            Write(["a"]);
            Assert.Equal(["c", "d"], Read(reader));
            reader.BatchFinished();
            Assert.Equal(["a"], Read(reader));
        }

        [Fact(DisplayName = "Cancelled requests should be dropped without counting towards the batch size")]
        public void Cancelled()
        {
            var reader = CreateReader(parallelism: 1, maxBatchSize: 2);
            var requests = Write(["a", "b", "b", "c"]);
            requests[0].IsCancelled = true;
            requests[1].IsCancelled = true;

            Assert.Equal(["b", "c"], Read(reader));
            reader.BatchFinished();

            Write(["d"])[0].IsCancelled = true;
            Assert.False(reader.TryRead(out _));
            Assert.False(reader.WaitToReadAsync().IsCompleted);
        }

        [Fact(DisplayName = "The reader should only complete after all requests have been returned")]
        public async Task Completion()
        {
            var reader = CreateReader(parallelism: 1, maxBatchSize: 2);
            Write(["a", "b", "c"]);
            Assert.Equal(["a", "b"], Read(reader));

            // "c" has already been taken from the channel, so the channel itself completes right away.
            _channel.Writer.Complete();
            await _channel.Reader.Completion.WaitAsync(Deadline);
            Assert.False(reader.Completion.IsCompleted);
            Assert.True(await reader.WaitToReadAsync());

            reader.BatchFinished();
            Assert.Equal(["c"], Read(reader));
            await reader.Completion.WaitAsync(Deadline);
            Assert.False(await reader.WaitToReadAsync());
        }

        [Fact(DisplayName = "A failure of the channel should be passed on")]
        public async Task Failure()
        {
            var reader = CreateReader(parallelism: 1, maxBatchSize: 2);
            _channel.Writer.Complete(new ApplicationException("boom"));

            await Assert.ThrowsAsync<ApplicationException>(() => reader.Completion.WaitAsync(Deadline));
        }

        private FairShareBatchReader<string, Request> CreateReader(int parallelism, int maxBatchSize)
            => new(_channel.Reader, request => request.Key, request => request.IsCancelled, parallelism, maxBatchSize);

        private Request[] Write(IEnumerable<string> keys)
        {
            var requests = keys.Select(key => new Request(key)).ToArray();
            foreach (var request in requests)
                Assert.True(_channel.Writer.TryWrite(request));
            return requests;
        }

        private static IEnumerable<string> Read(FairShareBatchReader<string, Request> reader)
        {
            Assert.True(reader.TryRead(out var batch));
            return batch.Select(request => request.Key);
        }

        private sealed class Request
        {
            public Request(string key) => Key = key;

            public string Key { get; }
            public bool IsCancelled { get; set; }
        }
    }
}
