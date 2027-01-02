// -----------------------------------------------------------------------
//  <copyright file="PayloadParameterSpecBase.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace Akka.Persistence.Sql.Tests;

/// <summary>
/// Multi-row journal inserts send payloads as parameters when they are large on average, and write
/// them into the SQL text otherwise. What is stored must not depend on that.
/// </summary>
public abstract class PayloadParameterSpecBase(ITestOutputHelper output)
    : Akka.TestKit.Xunit.TestKit(SqlPersistence.DefaultConfiguration.ToString(), output)
{
    protected abstract string ProviderName { get; }

    protected abstract string ConnectionString { get; }

    /// <summary>Why an empty payload can't be written into the SQL text, or <c>null</c> if it can.</summary>
    protected virtual string? EmptyLiteralProblem => null;

    [Theory]
    [InlineData("", new[] { 3999, 3999, 3999 }, false)]
    [InlineData("", new[] { 4000, 4000, 4000 }, true)]
    [InlineData("", new[] { 100, 200, 11_700 }, true)] // averages 4000
    [InlineData("", new[] { 100, 200, 11_699 }, false)]
    [InlineData("parameterize-payloads-from-bytes = 10", new[] { 10, 10 }, true)]
    [InlineData("parameterize-payloads-from-bytes = 0", new[] { 9000, 9000 }, false)]
    [InlineData("parameterize-payloads-from-bytes = -1", new[] { 9000, 9000 }, false)]
    [InlineData("prefer-parameters-on-multirow-insert = true", new[] { 10, 20 }, true)]
    [InlineData("tag-write-mode = Csv", new[] { 4000, 4000 }, true)]
    [InlineData("tag-write-mode = Csv", new[] { 10, 20 }, false)]
    public async Task Journal_rows_use_parameters_when_the_average_payload_is_large(string settings, int[] sizes, bool parameters)
    {
        await using var fixture = await JournalPayloadFixture.Create(Sys, ProviderName, ConnectionString, settings);
        var payloads = sizes.Select((size, i) => Bytes(size, i)).ToArray();

        await fixture.WriteAsync("pid", payloads);

        Assert.NotEmpty(fixture.Commands.JournalParameters);
        Assert.All(fixture.Commands.JournalParameters, count => Assert.Equal(parameters, count > 0));
        Assert.Equal(payloads, (await fixture.ReadAsync()).Select(r => r.Message));
    }

    [Theory]
    [InlineData(new[] { 10, 0, 0 }, false)]
    [InlineData(new[] { 20_000, 0, 0 }, true)]
    public async Task Empty_payloads_are_stored(int[] sizes, bool parameters)
    {
        if (!parameters && EmptyLiteralProblem is { } problem)
            Assert.Skip(problem);
        await using var fixture = await JournalPayloadFixture.Create(Sys, ProviderName, ConnectionString);
        var payloads = sizes.Select((size, i) => Bytes(size, i)).ToArray();

        await fixture.WriteAsync("pid", payloads);

        Assert.All(fixture.Commands.JournalParameters, count => Assert.Equal(parameters, count > 0));
        Assert.Equal(payloads, (await fixture.ReadAsync()).Select(r => r.Message));
    }

    [Fact]
    public async Task Large_payloads_do_not_change_how_tag_rows_are_written()
    {
        await using var fixture = await JournalPayloadFixture.Create(Sys, ProviderName, ConnectionString);

        await fixture.WriteAsync("pid", [Bytes(9000, 1), Bytes(9000, 2)], tags: ["a", "b"]);

        Assert.NotEmpty(fixture.Commands.TagParameters);
        Assert.All(fixture.Commands.TagParameters, count => Assert.Equal(0, count));
        Assert.Equal(4, await fixture.CountTagsAsync());
    }

    [Fact]
    public async Task More_rows_than_fit_in_one_command_are_all_stored()
    {
        // Needs more parameters than SQL Server and SQLite allow in one command
        await using var fixture = await JournalPayloadFixture.Create(
            Sys, ProviderName, ConnectionString, "max-row-by-row-size = 1000");
        var payloads = Enumerable.Range(0, 400).Select(i => Bytes(4000, i)).ToArray();

        await fixture.WriteAsync("pid", payloads);

        Assert.All(fixture.Commands.JournalParameters, count => Assert.NotEqual(0, count));
        Assert.Equal(payloads, (await fixture.ReadAsync()).Select(r => r.Message));
    }

    private static byte[] Bytes(int size, int seed)
    {
        var bytes = new byte[size];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }
}
