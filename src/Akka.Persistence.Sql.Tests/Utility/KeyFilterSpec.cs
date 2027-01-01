// -----------------------------------------------------------------------
//  <copyright file="KeyFilterSpec.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using System.Linq;
using Akka.Persistence.Sql.Utility;
using Xunit;

namespace Akka.Persistence.Sql.Tests.Utility
{
    public class KeyFilterSpec
    {
        [Theory(DisplayName = "The number of keys should be a power of 2 or the maximum")]
        [InlineData(1, 25, 1)]
        [InlineData(2, 25, 2)]
        [InlineData(3, 25, 4)]
        [InlineData(9, 25, 16)]
        [InlineData(17, 25, 25)]
        [InlineData(25, 25, 25)]
        [InlineData(1, 1, 1)]
        [InlineData(5, 7, 7)]
        [InlineData(9, 7, 9)]
        public void FixedSize(int count, int maxSize, int expected)
        {
            Assert.Equal(expected, KeyFilter.FixedSize(count, maxSize));

            var keys = Enumerable.Range(0, count).Select(i => $"key-{i}").ToList();
            var padded = KeyFilter.PadToFixedSize(keys, maxSize);
            Assert.Equal(expected, padded.Count);
            Assert.Equal(keys, padded.Take(count));
            Assert.Equal(expected, padded.Distinct().Count());
        }
    }
}
