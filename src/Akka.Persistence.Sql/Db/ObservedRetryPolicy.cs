// -----------------------------------------------------------------------
//  <copyright file="ObservedRetryPolicy.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using System;
using System.Threading;
using System.Threading.Tasks;
using LinqToDB.Data.RetryPolicy;

namespace Akka.Persistence.Sql.Db
{
    /// <summary>
    ///     Leaves retrying to another policy, and reports every attempt that failed.
    /// </summary>
    internal sealed class ObservedRetryPolicy : IRetryPolicy
    {
        private readonly IRetryPolicy _policy;
        private readonly Action _attemptFailed;

        public ObservedRetryPolicy(IRetryPolicy policy, Action attemptFailed)
        {
            _policy = policy;
            _attemptFailed = attemptFailed;
        }

        public TResult Execute<TResult>(Func<TResult> operation)
            => _policy.Execute(
                () =>
                {
                    try
                    {
                        return operation();
                    }
                    catch
                    {
                        _attemptFailed();
                        throw;
                    }
                });

        public void Execute(Action operation)
            => _policy.Execute(
                () =>
                {
                    try
                    {
                        operation();
                    }
                    catch
                    {
                        _attemptFailed();
                        throw;
                    }
                });

        public Task<TResult> ExecuteAsync<TResult>(
            Func<CancellationToken, Task<TResult>> operation,
            CancellationToken cancellationToken = default)
            => _policy.ExecuteAsync(
                async token =>
                {
                    try
                    {
                        return await operation(token);
                    }
                    catch
                    {
                        _attemptFailed();
                        throw;
                    }
                },
                cancellationToken);

        public Task ExecuteAsync(
            Func<CancellationToken, Task> operation,
            CancellationToken cancellationToken = default)
            => _policy.ExecuteAsync(
                async token =>
                {
                    try
                    {
                        await operation(token);
                    }
                    catch
                    {
                        _attemptFailed();
                        throw;
                    }
                },
                cancellationToken);
    }
}
