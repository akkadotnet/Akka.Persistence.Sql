// -----------------------------------------------------------------------
//  <copyright file="SqlitePayloadParameterSpec.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using System;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Akka.Persistence.Sql.Tests.Sqlite;

public class SqlitePayloadParameterSpec : PayloadParameterSpecBase
{
    // Keeps the in-memory database until the test is done
    private readonly SqliteConnection _keepAlive;

    public SqlitePayloadParameterSpec(ITestOutputHelper output) : base(output)
    {
        ConnectionString = $"Data Source=payload-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        _keepAlive = new SqliteConnection(ConnectionString);
        _keepAlive.Open();
    }

    protected override string ProviderName => LinqToDB.ProviderName.SQLiteMS;

    protected override string ConnectionString { get; }

    protected override void AfterAll()
    {
        base.AfterAll();
        _keepAlive.Dispose();
    }
}
