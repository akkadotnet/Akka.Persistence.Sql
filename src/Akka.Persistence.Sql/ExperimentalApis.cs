// -----------------------------------------------------------------------
//  <copyright file="ExperimentalApis.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

namespace Akka.Persistence.Sql
{
    /// <summary>
    ///     Diagnostic IDs reported by the compiler when opt-in APIs are used.
    /// </summary>
    internal static class ExperimentalApis
    {
        /// <summary>
        ///     Direct access to the persistence tables, outside the supported Akka.Persistence APIs.
        /// </summary>
        public const string AdvancedAccess = "AKSQL001";
    }
}
