// -----------------------------------------------------------------------
//  <copyright file="SqlitePooledPayloadSpec.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using System;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Akka.Persistence.Sql.Tests.Sqlite;

public class SqlitePooledPayloadSpec : PooledPayloadSpecBase
{
    // Keeps the in-memory database until the test is done
    private readonly SqliteConnection _keepAlive;

    public SqlitePooledPayloadSpec(ITestOutputHelper output) : base(output)
    {
        ConnectionString = $"Data Source=pooled-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        _keepAlive = new SqliteConnection(ConnectionString);
        _keepAlive.Open();
    }

    protected override string ProviderName => LinqToDB.ProviderName.SQLiteMS;

    protected override string ConnectionString { get; }

    // Microsoft.Data.Sqlite accepts pooled memory from version 11. Test with -p:MicrosoftSqliteVersion=11.0.1
    protected override bool Supported => typeof(SqliteConnection).Assembly.GetName().Version!.Major >= 11;

    protected override void AfterAll()
    {
        base.AfterAll();
        _keepAlive.Dispose();
    }
}
