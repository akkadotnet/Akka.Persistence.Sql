// -----------------------------------------------------------------------
//  <copyright file="KeyFilter.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;

namespace Akka.Persistence.Sql.Utility
{
    internal static class KeyFilter
    {
        internal const string UnusedKey = "akka-persistence-sql-unused-";

        /// <summary>
        ///     Builds <c>row => column == key1 || column == key2 || ...</c> with every key sent as a parameter.
        /// </summary>
        /// <remarks>
        ///     LinqToDB writes the values of <c>keys.Contains(column)</c> into the SQL text as literals. Every
        ///     batch of keys would then be a new statement, and a new entry in the server's plan cache.
        /// </remarks>
        public static Expression<Func<TRow, bool>> AnyOf<TRow, TKey>(
            Expression<Func<TRow, TKey>> column,
            IReadOnlyList<TKey> keys)
        {
            if (keys.Count == 0)
                throw new ArgumentException("At least one key is required.", nameof(keys));

            // A member of a captured object is what LinqToDB turns into a parameter.
            // A plain constant would become a literal.
            var filter = keys
                .Select(key => Expression.Property(Expression.Constant(new Parameter<TKey>(key)), nameof(Parameter<TKey>.Key)))
                .Select(parameter => Expression.Equal(column.Body, parameter))
                .Aggregate(Expression.OrElse);

            return Expression.Lambda<Func<TRow, bool>>(filter, column.Parameters);
        }

        /// <summary>
        ///     The next larger number of keys to use in a query: a power of 2, but at most <paramref name="maxSize"/>.
        /// </summary>
        /// <remarks>
        ///     Every number of keys is a different query. LinqToDB only keeps 16 compiled queries that differ in
        ///     nothing else, and compiles the others again every time, which takes longer than running them.
        /// </remarks>
        public static int FixedSize(int count, int maxSize)
        {
            var size = 1;
            while (size < count && size < maxSize)
                size *= 2;

            return Math.Max(count, Math.Min(size, maxSize));
        }

        /// <summary>
        ///     Adds unused keys until there are <see cref="FixedSize"/> keys.
        /// </summary>
        /// <remarks>
        ///     The added keys are all different, because LinqToDB leaves out conditions with an equal value.
        ///     Nothing prevents a row from having one of these keys, so callers have to ignore such rows.
        /// </remarks>
        public static IReadOnlyList<string> PadToFixedSize(IReadOnlyList<string> keys, int maxSize)
        {
            var missing = FixedSize(keys.Count, maxSize) - keys.Count;
            return missing == 0
                ? keys
                : keys.Concat(Enumerable.Range(1, missing).Select(static i => $"{UnusedKey}{i}")).ToList();
        }

        private sealed class Parameter<TKey>
        {
            public Parameter(TKey key) => Key = key;
            public TKey Key { get; }
        }
    }
}
