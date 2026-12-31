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

        private sealed class Parameter<TKey>
        {
            public Parameter(TKey key) => Key = key;
            public TKey Key { get; }
        }
    }
}
