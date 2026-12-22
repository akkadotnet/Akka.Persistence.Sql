using System;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Akka.Event;
using Akka.Persistence.Journal;
using Akka.Persistence.Sql.Config;
using Akka.Persistence.Sql.Db;
using Akka.Persistence.Sql.Journal.Dao;
using Akka.Persistence.Sql.Journal.Types;
using Akka.Streams;
using LinqToDB;
using LinqToDB.Async;
using LinqToDB.Interceptors;
using Xunit;

namespace Akka.Persistence.Sql.Tests;

/// <summary>
/// Correctness checks for the tag-table AsQueryable insert path: large atomic writes are split
/// into commands that respect the provider's parameter limit, every command runs in the same
/// transaction, and tag rows are correlated to the right journal ordering.
/// </summary>
public abstract class TagTableFastInsertSpecBase : Akka.TestKit.Xunit.TestKit
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);

    protected TagTableFastInsertSpecBase(ITestOutputHelper output)
        : base(SqlPersistence.DefaultConfiguration.ToString(), output)
    {
    }

    /// <summary>LinqToDB's BulkCopy parameter limit for the provider under test.</summary>
    protected abstract int ProviderMaxParameters { get; }

    /// <summary>
    /// A parameter limit above <see cref="ProviderMaxParameters"/> that the database under test accepts,
    /// or <c>null</c> when there is no headroom (e.g. SQL Server's hard limit of 2100).
    /// </summary>
    protected virtual int? RaisedMaxParameters => null;

    /// <summary>
    /// Whether the provider supports <c>tagtable-asqueryable-single-statement</c> (PostgreSQL only).
    /// </summary>
    protected virtual bool SupportsSingleStatementTagInsert => false;

    /// <summary>
    /// Whether the provider supports <c>tagtable-asqueryable-tags-as-json</c> (SQL Server only).
    /// </summary>
    protected virtual bool SupportsTagsAsJson => false;

    protected abstract string ConnectionString(string databaseId);

    protected abstract string ProviderName { get; }

    protected virtual void Cleanup(string databaseId)
    {
    }

    public enum WriteSize
    {
        ExactlyOneCommand,
        OneRowOverOneCommand,
        Thousand,
    }

    [Theory]
    [InlineData(TagTableQueryableInsertMode.Parameterized, "")]
    [InlineData(TagTableQueryableInsertMode.Inline, "")]
    [InlineData(TagTableQueryableInsertMode.Parameterized, "custom-provider")]
    [InlineData(TagTableQueryableInsertMode.Inline, "custom-provider")]
    public async Task Fast_insert_uses_the_provider_resolved_from_data_options(
        TagTableQueryableInsertMode mode, string configuredProvider)
    {
        await using var fixture = await Fixture.Create(
            this, mode, writerUuid: true, configuredProvider: configuredProvider);

        Assert.Null(await fixture.WriteAtomic("pid", 1, 12).WaitAsync(Deadline));

        Assert.Equal(1, fixture.Counter.JournalInserts);
        await AssertRowsAndTagsCorrelate(fixture, 12);
    }

    [Theory]
    [InlineData(TagTableQueryableInsertMode.Parameterized, true, WriteSize.ExactlyOneCommand)]
    [InlineData(TagTableQueryableInsertMode.Parameterized, true, WriteSize.OneRowOverOneCommand)]
    [InlineData(TagTableQueryableInsertMode.Parameterized, true, WriteSize.Thousand)]
    [InlineData(TagTableQueryableInsertMode.Parameterized, false, WriteSize.ExactlyOneCommand)]
    [InlineData(TagTableQueryableInsertMode.Parameterized, false, WriteSize.Thousand)]
    [InlineData(TagTableQueryableInsertMode.Inline, true, WriteSize.ExactlyOneCommand)]
    [InlineData(TagTableQueryableInsertMode.Inline, true, WriteSize.OneRowOverOneCommand)]
    [InlineData(TagTableQueryableInsertMode.Inline, true, WriteSize.Thousand)]
    [InlineData(TagTableQueryableInsertMode.Inline, false, WriteSize.ExactlyOneCommand)]
    [InlineData(TagTableQueryableInsertMode.Inline, false, WriteSize.Thousand)]
    public async Task Large_atomic_write_is_split_by_provider_parameter_limit(
        TagTableQueryableInsertMode mode,
        bool writerUuid,
        WriteSize size)
    {
        var parametersPerRow = BaseByteArrayJournalDao.JournalInsertParametersPerRow(mode, writerUuid);
        var rowsPerCommand = ProviderMaxParameters / parametersPerRow;
        var events = size switch
        {
            WriteSize.ExactlyOneCommand => rowsPerCommand,
            WriteSize.OneRowOverOneCommand => rowsPerCommand + 1,
            _ => 1000,
        };
        await using var fixture = await Fixture.Create(this, mode, writerUuid);

        var result = await fixture.WriteAtomic("pid", 1, events).WaitAsync(Deadline);

        Assert.Null(result);
        Assert.Equal((events + rowsPerCommand - 1) / rowsPerCommand, fixture.Counter.JournalInserts);
        // The per-row estimate must match what LinqToDB actually sends, not just stay under it.
        Assert.Equal(events * parametersPerRow, fixture.Counter.JournalParameters.Sum());
        Assert.All(fixture.Counter.JournalParameters, p => Assert.InRange(p, 1, ProviderMaxParameters));
        await AssertRowsAndTagsCorrelate(fixture, events);
    }

    [Theory]
    [InlineData(TagTableQueryableInsertMode.Parameterized, 1)]
    [InlineData(TagTableQueryableInsertMode.Parameterized, 250)]
    [InlineData(TagTableQueryableInsertMode.Inline, 1)]
    [InlineData(TagTableQueryableInsertMode.Inline, 250)]
    public async Task Write_without_tags_uses_bulk_copy_instead_of_the_fast_path(TagTableQueryableInsertMode mode, int events)
    {
        await using var fixture = await Fixture.Create(this, mode, writerUuid: true);

        var result = await fixture.WriteAtomic("pid", 1, events, tagSelector: static _ => Array.Empty<string>()).WaitAsync(Deadline);

        Assert.Null(result);
        // The fast path reads generated orderings back with INSERT ... OUTPUT/RETURNING.
        Assert.Equal(0, fixture.Counter.JournalInserts);
        await using var connection = fixture.Factory.GetConnection();
        var sequenceNumbers = await connection.GetTable<JournalRow>().Select(r => r.SequenceNumber).ToListAsync();
        Assert.Equal(Enumerable.Range(1, events).Select(i => (long)i), sequenceNumbers.OrderBy(n => n));
        Assert.Equal(0, await connection.GetTable<JournalTagRow>().CountAsync());
    }

    [Theory]
    [InlineData(TagTableQueryableInsertMode.Parameterized)]
    [InlineData(TagTableQueryableInsertMode.Inline)]
    public async Task Single_tagged_event_uses_the_row_insert_path_instead_of_the_fast_path(TagTableQueryableInsertMode mode)
    {
        await using var fixture = await Fixture.Create(this, mode, writerUuid: true);

        var result = await fixture.WriteAtomic(
                "pid", 7, 1, tagSelector: static _ => new[] { "all", "only" })
            .WaitAsync(Deadline);

        Assert.Null(result);
        Assert.Equal(0, fixture.Counter.JournalInserts);
        await using var connection = fixture.Factory.GetConnection();
        var row = await connection.GetTable<JournalRow>().SingleAsync();
        var tags = await connection.GetTable<JournalTagRow>().ToListAsync();
        Assert.Equal(7, row.SequenceNumber);
        Assert.Equal(new[] { "all", "only" }, tags.Select(t => t.TagValue).OrderBy(t => t));
        Assert.All(tags, t => Assert.Equal(row.Ordering, t.OrderingId));
    }

    [Theory]
    [InlineData(TagTableQueryableInsertMode.Parameterized)]
    [InlineData(TagTableQueryableInsertMode.Inline)]
    public async Task Batch_with_one_tagged_event_among_untagged_ones_still_uses_the_fast_path(TagTableQueryableInsertMode mode)
    {
        await using var fixture = await Fixture.Create(this, mode, writerUuid: true);

        var result = await fixture.WriteAtomic(
                "pid", 1, 10, tagSelector: static seq => seq == 10 ? new[] { "all", "last" } : Array.Empty<string>())
            .WaitAsync(Deadline);

        Assert.Null(result);
        Assert.Equal(1, fixture.Counter.JournalInserts);
        await using var connection = fixture.Factory.GetConnection();
        var row = await connection.GetTable<JournalRow>().SingleAsync(r => r.SequenceNumber == 10);
        var tags = await connection.GetTable<JournalTagRow>().ToListAsync();
        Assert.Equal(new[] { "all", "last" }, tags.Select(t => t.TagValue).OrderBy(t => t));
        Assert.All(tags, t => Assert.Equal(row.Ordering, t.OrderingId));
    }

    [Theory]
    [InlineData(TagTableQueryableInsertMode.Parameterized)]
    [InlineData(TagTableQueryableInsertMode.Inline)]
    public async Task Configured_max_parameters_lowers_rows_per_command(TagTableQueryableInsertMode mode)
    {
        const int maxParameters = 70;
        var rowsPerCommand = maxParameters / BaseByteArrayJournalDao.JournalInsertParametersPerRow(mode, true);
        await using var fixture = await Fixture.Create(this, mode, writerUuid: true, maxParameters: maxParameters);

        var result = await fixture.WriteAtomic("pid", 1, 95).WaitAsync(Deadline);

        Assert.Null(result);
        Assert.Equal((95 + rowsPerCommand - 1) / rowsPerCommand, fixture.Counter.JournalInserts);
        Assert.All(fixture.Counter.JournalParameters, p => Assert.InRange(p, 1, maxParameters));
        await AssertRowsAndTagsCorrelate(fixture, 95);
    }

    [Theory]
    [InlineData(TagTableQueryableInsertMode.Parameterized)]
    [InlineData(TagTableQueryableInsertMode.Inline)]
    public async Task Configured_max_parameters_can_raise_the_provider_limit(TagTableQueryableInsertMode mode)
    {
        Assert.SkipUnless(RaisedMaxParameters is not null, "The database has no headroom above the LinqToDB limit.");
        var maxParameters = RaisedMaxParameters!.Value;
        var parametersPerRow = BaseByteArrayJournalDao.JournalInsertParametersPerRow(mode, true);
        // Cross both default parameter budgets with the fewest events; doubling a full command
        // needlessly turns this boundary check into a throughput test on PostgreSQL.
        const int parametersPerTag = 4;
        var events = ProviderMaxParameters / parametersPerRow + 1;
        var tagParameters = Enumerable.Range(1, events).Sum(seq => ExpectedTags(seq).Length * parametersPerTag);
        while (tagParameters <= ProviderMaxParameters)
            tagParameters += ExpectedTags(++events).Length * parametersPerTag;
        Assert.InRange(events * parametersPerRow, ProviderMaxParameters + 1, maxParameters);
        await using var fixture = await Fixture.Create(
            this, mode, writerUuid: true, maxParameters: maxParameters, preferParametersOnMultiRowInsert: true,
            tagBatchSize: maxParameters / parametersPerTag);

        var result = await fixture.WriteAtomic("pid", 1, events).WaitAsync(Deadline);

        Assert.Null(result);
        Assert.Equal(1, fixture.Counter.JournalInserts);
        Assert.Equal(events * parametersPerRow, fixture.Counter.JournalParameters.Single());
        // LinqToDB 6.5.0+ lets MaxParametersForBatch raise its own limit for the tag-table BulkCopy too.
        Assert.InRange(fixture.Counter.TagParameters.Max(), ProviderMaxParameters + 1, maxParameters);
        await AssertRowsAndTagsCorrelate(fixture, events);
    }

    [Theory]
    [InlineData(TagTableQueryableInsertMode.Parameterized)]
    [InlineData(TagTableQueryableInsertMode.Inline)]
    public async Task Configured_max_parameters_also_limits_parameterized_tag_inserts(TagTableQueryableInsertMode mode)
    {
        // 4 parameters per tag row -> at most 17 tag rows per command with a limit of 70.
        const int maxParameters = 70;
        await using var fixture = await Fixture.Create(
            this, mode, writerUuid: true, maxParameters: maxParameters, preferParametersOnMultiRowInsert: true);

        var result = await fixture.WriteAtomic("pid", 1, 95).WaitAsync(Deadline);

        Assert.Null(result);
        Assert.NotEmpty(fixture.Counter.TagParameters);
        Assert.All(fixture.Counter.TagParameters, p => Assert.InRange(p, 1, maxParameters));
        await AssertRowsAndTagsCorrelate(fixture, 95);
    }

    [Theory]
    [InlineData(TagTableQueryableInsertMode.Parameterized, true, 95, false)]
    [InlineData(TagTableQueryableInsertMode.Parameterized, false, 1000, false)]
    [InlineData(TagTableQueryableInsertMode.Inline, true, 1000, false)]
    [InlineData(TagTableQueryableInsertMode.Inline, false, 95, false)]
    [InlineData(TagTableQueryableInsertMode.Parameterized, true, 1000, true)]
    [InlineData(TagTableQueryableInsertMode.Inline, false, 1000, true)]
    public async Task Single_statement_writes_rows_and_tags_in_one_command_per_chunk(
        TagTableQueryableInsertMode mode,
        bool writerUuid,
        int events,
        bool unnest)
    {
        Assert.SkipUnless(SupportsSingleStatementTagInsert, "Single-statement tag insert is PostgreSQL only.");
        // Small enough to need several commands, so chunking counts tag parameters too.
        const int maxParameters = 500;
        await using var fixture = await Fixture.Create(
            this, mode, writerUuid, maxParameters: maxParameters, singleStatement: true, unnest: unnest);

        var result = await fixture.WriteAtomic("pid", 1, events).WaitAsync(Deadline);

        Assert.Null(result);
        // No separate tag command and no RETURNING rows read back: every chunk is one statement.
        Assert.Empty(fixture.Counter.TagParameters);
        Assert.Equal(0, fixture.Counter.JournalInserts);
        Assert.True(fixture.Counter.CombinedParameters.Length > 1);
        Assert.All(fixture.Counter.CombinedParameters, p => Assert.InRange(p, 1, maxParameters));
        // UNNEST sends the tags as a fixed number of array parameters per command.
        var expectedParameters = Enumerable.Range(1, events).Sum(seq =>
            BaseByteArrayJournalDao.JournalInsertParametersPerRow(mode, writerUuid) +
            ExpectedTags(seq).Length * (unnest ? 0 : BaseByteArrayJournalDao.TagInsertParametersPerRow(mode)));
        if (unnest)
            expectedParameters += fixture.Counter.CombinedParameters.Length * BaseByteArrayJournalDao.UnnestTagParameters;
        Assert.Equal(expectedParameters, fixture.Counter.CombinedParameters.Sum() + fixture.Counter.JournalParameters.Sum());
        await AssertRowsAndTagsCorrelate(fixture, events);
    }

    [Theory]
    [InlineData(TagTableQueryableInsertMode.Parameterized, false)]
    [InlineData(TagTableQueryableInsertMode.Inline, false)]
    [InlineData(TagTableQueryableInsertMode.Parameterized, true)]
    [InlineData(TagTableQueryableInsertMode.Inline, true)]
    public async Task Single_statement_chunk_without_tags_is_a_plain_insert(TagTableQueryableInsertMode mode, bool unnest)
    {
        Assert.SkipUnless(SupportsSingleStatementTagInsert, "Single-statement tag insert is PostgreSQL only.");
        // Only the first event is tagged; with 10 rows per command the later chunks have no tags.
        var maxParameters = BaseByteArrayJournalDao.JournalInsertParametersPerRow(mode, true) * 10 +
                            (unnest
                                ? BaseByteArrayJournalDao.UnnestTagParameters
                                : 2 * BaseByteArrayJournalDao.TagInsertParametersPerRow(mode));
        await using var fixture = await Fixture.Create(
            this, mode, writerUuid: true, maxParameters: maxParameters, singleStatement: true, unnest: unnest);

        var result = await fixture.WriteAtomic(
                "pid", 1, 35, tagSelector: static seq => seq == 1 ? new[] { "all", "first" } : Array.Empty<string>())
            .WaitAsync(Deadline);

        Assert.Null(result);
        Assert.Single(fixture.Counter.CombinedParameters);
        Assert.Equal(3, fixture.Counter.JournalParameters.Length);
        await using var connection = fixture.Factory.GetConnection();
        Assert.Equal(35, await connection.GetTable<JournalRow>().CountAsync());
        var first = await connection.GetTable<JournalRow>().SingleAsync(r => r.SequenceNumber == 1);
        var tags = await connection.GetTable<JournalTagRow>().ToListAsync();
        Assert.Equal(new[] { "all", "first" }, tags.Select(t => t.TagValue).OrderBy(t => t));
        Assert.All(tags, t => Assert.Equal(first.Ordering, t.OrderingId));
    }

    [Theory]
    [InlineData(TagTableQueryableInsertMode.Parameterized)]
    [InlineData(TagTableQueryableInsertMode.Inline)]
    public async Task Single_statement_event_whose_tags_exceed_the_limit_falls_back_to_two_commands(TagTableQueryableInsertMode mode)
    {
        Assert.SkipUnless(SupportsSingleStatementTagInsert, "Single-statement tag insert is PostgreSQL only.");
        const int maxParameters = 60;
        // Event 3 alone needs more parameters than one command may hold in the VALUES form.
        var manyTags = Enumerable.Range(0, 40).Select(i => $"tag-{i}").ToArray();
        await using var fixture = await Fixture.Create(
            this, mode, writerUuid: true, maxParameters: maxParameters, singleStatement: true);

        var result = await fixture.WriteAtomic(
                "pid", 1, 6, tagSelector: seq => seq == 3 ? manyTags : new[] { "all" })
            .WaitAsync(Deadline);

        Assert.Null(result);
        Assert.All(fixture.Counter.CombinedParameters, p => Assert.InRange(p, 1, maxParameters));
        // Event 3 went as a journal insert reading its ordering back, then a separate tag insert, which
        // BulkCopy keeps within the limit (literal values by default, so possibly no parameters at all).
        Assert.Equal(1, fixture.Counter.JournalInserts);
        Assert.NotEmpty(fixture.Counter.TagParameters);
        Assert.All(fixture.Counter.TagParameters, p => Assert.InRange(p, 0, maxParameters));
        await using var connection = fixture.Factory.GetConnection();
        var rows = await connection.GetTable<JournalRow>().ToListAsync();
        var tags = await connection.GetTable<JournalTagRow>().ToListAsync();
        Assert.Equal(6, rows.Count);
        foreach (var row in rows)
        {
            var expected = row.SequenceNumber == 3 ? manyTags : new[] { "all" };
            Assert.Equal(expected.OrderBy(t => t), tags.Where(t => t.OrderingId == row.Ordering).Select(t => t.TagValue).OrderBy(t => t));
        }
        Assert.Equal(6 - 1 + manyTags.Length, tags.Count);
    }

    // The HOCON provider-name may differ from the provider DataOptions selects: the experimental
    // settings must follow the provider actually used, in both directions.
    [Theory]
    [InlineData(TagTableQueryableInsertMode.Parameterized, "custom-provider")]
    [InlineData(TagTableQueryableInsertMode.Inline, "custom-provider")]
    [InlineData(TagTableQueryableInsertMode.Parameterized, "PostgreSQL.15")]
    [InlineData(TagTableQueryableInsertMode.Inline, "PostgreSQL.15")]
    [InlineData(TagTableQueryableInsertMode.Parameterized, "SqlServer.2022")]
    [InlineData(TagTableQueryableInsertMode.Inline, "SqlServer.2022")]
    public async Task Experimental_tag_insert_settings_follow_the_provider_resolved_from_data_options(
        TagTableQueryableInsertMode mode, string configuredProvider)
    {
        await using var fixture = await Fixture.Create(
            this, mode, writerUuid: true, configuredProvider: configuredProvider,
            singleStatement: true, tagsAsJson: true);

        Assert.Null(await fixture.WriteAtomic("pid", 1, 12).WaitAsync(Deadline));

        if (SupportsSingleStatementTagInsert)
        {
            Assert.Single(fixture.Counter.CombinedParameters);
            Assert.Empty(fixture.Counter.TagParameters);
        }
        else
        {
            Assert.Empty(fixture.Counter.CombinedParameters);
            Assert.Equal(1, fixture.Counter.JournalInserts);
            Assert.NotEmpty(fixture.Counter.TagParameters);
            // One JSON parameter on SQL Server; a row of parameters per tag elsewhere.
            Assert.All(fixture.Counter.TagParameters, p => Assert.Equal(SupportsTagsAsJson, p == 1));
        }

        await AssertRowsAndTagsCorrelate(fixture, 12);
    }

    [Theory]
    [InlineData(TagTableQueryableInsertMode.Parameterized, false)]
    [InlineData(TagTableQueryableInsertMode.Inline, false)]
    [InlineData(TagTableQueryableInsertMode.Parameterized, true)]
    [InlineData(TagTableQueryableInsertMode.Inline, true)]
    public async Task Single_statement_failure_in_a_later_command_rolls_back_the_whole_atomic_write(
        TagTableQueryableInsertMode mode,
        bool unnest)
    {
        Assert.SkipUnless(SupportsSingleStatementTagInsert, "Single-statement tag insert is PostgreSQL only.");
        const int maxParameters = 500;
        await using var fixture = await Fixture.Create(
            this, mode, writerUuid: true, maxParameters: maxParameters, singleStatement: true, unnest: unnest);
        // A row late in the write already exists, so a later command fails on the unique key.
        Assert.Null(await fixture.WriteAtomic("pid", 250, 1).WaitAsync(Deadline));
        fixture.Counter.Reset();

        await Assert.ThrowsAnyAsync<DbException>(() => fixture.WriteAtomic("pid", 1, 300).WaitAsync(Deadline));

        Assert.True(fixture.Counter.CombinedParameters.Length > 1);
        await AssertRowsAndTagsCorrelate(fixture, expectedRows: 1);
    }

    [Theory]
    [InlineData(TagTableQueryableInsertMode.Parameterized, 95)]
    [InlineData(TagTableQueryableInsertMode.Parameterized, 1000)]
    [InlineData(TagTableQueryableInsertMode.Inline, 95)]
    [InlineData(TagTableQueryableInsertMode.Inline, 1000)]
    public async Task Tags_as_json_use_one_parameter_per_chunk(TagTableQueryableInsertMode mode, int events)
    {
        Assert.SkipUnless(SupportsTagsAsJson, "Tags as JSON are SQL Server only.");
        await using var fixture = await Fixture.Create(this, mode, writerUuid: true, tagsAsJson: true);

        var result = await fixture.WriteAtomic("pid", 1, events).WaitAsync(Deadline);

        Assert.Null(result);
        Assert.Equal(fixture.Counter.JournalInserts, fixture.Counter.TagParameters.Length);
        Assert.All(fixture.Counter.TagParameters, p => Assert.Equal(1, p));
        await AssertRowsAndTagsCorrelate(fixture, events);
    }

    [Fact]
    public async Task Tags_as_json_keep_special_characters()
    {
        Assert.SkipUnless(SupportsTagsAsJson, "Tags as JSON are SQL Server only.");
        var tags = new[] { "it's", "\"quoted\"", "back\\slash", "tab\tand\nnewline", "<&>+", "\u00e9\u4e2d", "\ud83d\ude80", new string('x', 64) };
        await using var fixture = await Fixture.Create(this, TagTableQueryableInsertMode.Inline, writerUuid: true, tagsAsJson: true);

        // Several events: a write with a single tagged event takes the row-insert path, not the JSON one.
        Assert.Null(await fixture.WriteAtomic("p'id\"\u00e9", 1, 3, _ => tags).WaitAsync(Deadline));

        Assert.Equal(new[] { 1 }, fixture.Counter.TagParameters);
        await using var connection = fixture.Factory.GetConnection();
        var rows = await connection.GetTable<JournalRow>().ToListAsync();
        var stored = await connection.GetTable<JournalTagRow>().ToListAsync();
        Assert.Equal(3, rows.Count);
        foreach (var row in rows)
        {
            var rowTags = stored.Where(t => t.OrderingId == row.Ordering).ToList();
            Assert.Equal(tags.OrderBy(t => t, StringComparer.Ordinal), rowTags.Select(t => t.TagValue).OrderBy(t => t, StringComparer.Ordinal));
            Assert.All(rowTags, t => Assert.Equal(row.SequenceNumber, t.SequenceNumber));
        }
        Assert.All(stored, t => Assert.Equal("p'id\"\u00e9", t.PersistenceId));
    }

    [Fact]
    public async Task Tags_as_json_without_tags_send_no_tag_command()
    {
        Assert.SkipUnless(SupportsTagsAsJson, "Tags as JSON are SQL Server only.");
        await using var fixture = await Fixture.Create(this, TagTableQueryableInsertMode.Inline, writerUuid: true, tagsAsJson: true);

        Assert.Null(await fixture.WriteAtomic("pid", 1, 5, _ => Array.Empty<string>()).WaitAsync(Deadline));

        Assert.Empty(fixture.Counter.TagParameters);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Tag_longer_than_the_column_fails_and_rolls_back(bool tagsAsJson)
    {
        Assert.SkipUnless(SupportsTagsAsJson, "Tags as JSON are SQL Server only.");
        await using var fixture = await Fixture.Create(this, TagTableQueryableInsertMode.Inline, writerUuid: true, tagsAsJson: tagsAsJson);

        var exception = await Assert.ThrowsAnyAsync<DbException>(
            () => fixture.WriteAtomic("pid", 1, 3, _ => new[] { new string('x', 65) }).WaitAsync(Deadline));

        Assert.Contains("truncated", exception.Message);
        await AssertRowsAndTagsCorrelate(fixture, expectedRows: 0);
    }

    [Theory]
    [InlineData(TagTableQueryableInsertMode.Parameterized)]
    [InlineData(TagTableQueryableInsertMode.Inline)]
    public async Task Failure_in_a_later_command_rolls_back_the_whole_atomic_write(TagTableQueryableInsertMode mode)
    {
        // The conflicting row is the first row of the third command.
        var rowsPerCommand = ProviderMaxParameters / BaseByteArrayJournalDao.JournalInsertParametersPerRow(mode, true);
        var conflictingSequenceNr = rowsPerCommand * 2L + 1;
        await using var fixture = await Fixture.Create(this, mode, writerUuid: true);
        Assert.Null(await fixture.WriteAtomic("pid", conflictingSequenceNr, 1).WaitAsync(Deadline));
        fixture.Counter.Reset();

        await Assert.ThrowsAnyAsync<DbException>(
            () => fixture.WriteAtomic("pid", 1, rowsPerCommand * 3).WaitAsync(Deadline));

        // Every command before the one holding the conflicting row ran; none of their rows may survive.
        // Some providers (SQL Server) open the failing command's OUTPUT reader before raising the error,
        // so it may be counted as well.
        var completedBeforeConflict = (int)((conflictingSequenceNr - 1) / rowsPerCommand);
        Assert.True(completedBeforeConflict > 0);
        Assert.InRange(fixture.Counter.JournalInserts, completedBeforeConflict, completedBeforeConflict + 1);
        await AssertRowsAndTagsCorrelate(fixture, expectedRows: 1);
    }

    private static async Task AssertRowsAndTagsCorrelate(Fixture fixture, int expectedRows)
    {
        await using var connection = fixture.Factory.GetConnection();
        var rows = await connection.GetTable<JournalRow>().ToListAsync();
        var tags = await connection.GetTable<JournalTagRow>().ToListAsync();

        Assert.Equal(expectedRows, rows.Count);
        Assert.Equal(rows.Sum(r => ExpectedTags(r.SequenceNumber).Length), tags.Count);

        var ordering = rows.ToDictionary(r => (r.PersistenceId, r.SequenceNumber), r => r.Ordering);
        foreach (var tag in tags)
        {
            Assert.Equal(ordering[(tag.PersistenceId, tag.SequenceNumber)], tag.OrderingId);
            Assert.Contains(tag.TagValue, ExpectedTags(tag.SequenceNumber));
        }
    }

    // Every third event is untagged; the rest carry two tags derived from the sequence number.
    private static string[] ExpectedTags(long sequenceNr)
        => sequenceNr % 3 == 0 ? Array.Empty<string>() : new[] { "all", $"seq-{sequenceNr % 7}" };

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly TagTableFastInsertSpecBase _spec;
        private readonly string _databaseId = Guid.NewGuid().ToString("N");
        private readonly CancellationTokenSource _shutdown = new();
        private readonly ActorMaterializer _materializer;
        private readonly JournalConfig _initConfig;

        private Fixture(
            TagTableFastInsertSpecBase spec,
            TagTableQueryableInsertMode mode,
            bool writerUuid,
            int maxParameters,
            bool preferParametersOnMultiRowInsert,
            int tagBatchSize,
            string? configuredProvider,
            bool singleStatement,
            bool unnest,
            bool tagsAsJson)
        {
            _spec = spec;
            var journalTable = $"fi_{_databaseId}";
            var tagTable = $"fi_{_databaseId}_tags";
            Counter = new JournalInsertCounter(journalTable, tagTable);
            var config = ConfigurationFactory.ParseString($$"""
                provider-name = "{{configuredProvider ?? spec.ProviderName}}"
                connection-string = "{{spec.ConnectionString(_databaseId)}}"
                tag-write-mode = TagTable
                tagtable-asqueryable-insert-mode = {{mode.ToString().ToLowerInvariant()}}
                tagtable-asqueryable-insert-max-parameters = {{maxParameters}}
                prefer-parameters-on-multirow-insert = {{(preferParametersOnMultiRowInsert ? "true" : "false")}}
                db-round-trip-max-tag-batch-size = {{tagBatchSize}}
                tagtable-asqueryable-single-statement = {{(singleStatement ? "on" : "off")}}
                tagtable-asqueryable-single-statement-unnest = {{(unnest ? "on" : "off")}}
                tagtable-asqueryable-tags-as-json = {{(tagsAsJson ? "on" : "off")}}
                use-clone-connection = false
                default.journal {
                  table-name = "{{journalTable}}"
                  use-writer-uuid-column = {{(writerUuid ? "true" : "false")}}
                }
                default.metadata.table-name = "{{journalTable}}_metadata"
                default.tag.table-name = "{{tagTable}}"
                """).WithFallback(SqlPersistence.DefaultJournalConfiguration);
            var journalConfig = new JournalConfig(config);
            // Tables are created with the real provider name: the DDL follows the HOCON provider-name.
            _initConfig = new JournalConfig(
                ConfigurationFactory.ParseString($"provider-name = \"{spec.ProviderName}\"").WithFallback(config));
            var options = new DataOptions()
                .UseConnectionString(spec.ProviderName, journalConfig.ConnectionString)
                .UseInterceptor(Counter);
            Factory = new AkkaPersistenceDataConnectionFactory(journalConfig.WithDataOptions(options));
            _materializer = ActorMaterializer.Create(spec.Sys, ActorMaterializerSettings.Create(spec.Sys));
            Dao = new ByteArrayJournalDao(spec.Sys.Scheduler.Advanced, _materializer, Factory, journalConfig,
                spec.Sys.Serialization, Logging.GetLogger(spec.Sys, nameof(Fixture)), "fast-insert-test", _shutdown.Token);
        }

        public static async Task<Fixture> Create(
            TagTableFastInsertSpecBase spec,
            TagTableQueryableInsertMode mode,
            bool writerUuid,
            int maxParameters = 0,
            bool preferParametersOnMultiRowInsert = false,
            int tagBatchSize = 1000,
            string? configuredProvider = null,
            bool singleStatement = false,
            bool unnest = false,
            bool tagsAsJson = false)
        {
            var fixture = new Fixture(
                spec, mode, writerUuid, maxParameters, preferParametersOnMultiRowInsert, tagBatchSize, configuredProvider,
                singleStatement, unnest, tagsAsJson);
            await fixture.InitializeTables();
            fixture.Counter.Reset();
            return fixture;
        }

        private async Task InitializeTables()
        {
            var factory = new AkkaPersistenceDataConnectionFactory(_initConfig);
            var dao = new ByteArrayJournalDao(_spec.Sys.Scheduler.Advanced, _materializer, factory, _initConfig,
                _spec.Sys.Serialization, Logging.GetLogger(_spec.Sys, nameof(Fixture)), "fast-insert-test-init", _shutdown.Token);
            try
            {
                await dao.InitializeTables(CancellationToken.None);
            }
            finally
            {
                dao.CompleteWriteQueue();
            }
        }

        public AkkaPersistenceDataConnectionFactory Factory { get; }
        public ByteArrayJournalDao Dao { get; }
        public JournalInsertCounter Counter { get; }

        public async Task<Exception?> WriteAtomic(
            string persistenceId,
            long fromSequenceNr,
            int count,
            Func<long, string[]>? tagSelector = null)
        {
            var tagsFor = tagSelector ?? ExpectedTags;
            var events = Enumerable.Range(0, count)
                .Select(i => fromSequenceNr + i)
                .Select(seq =>
                {
                    var tags = tagsFor(seq);
                    object payload = tags.Length == 0
                        ? new byte[] { 1, 2, 3 }
                        : new Tagged(new byte[] { 1, 2, 3 }, tags.ToImmutableHashSet());
                    return (IPersistentRepresentation)new Persistent(payload, seq, persistenceId, writerGuid: "writer");
                })
                .ToImmutableList();

            var results = await Dao.AsyncWriteMessages(new[] { new AtomicWrite(events) }, CancellationToken.None);
            return results.Single();
        }

        public async ValueTask DisposeAsync()
        {
            Dao.CompleteWriteQueue();
            _shutdown.Cancel();
            _materializer.Shutdown();
            await _materializer.Supervisor.GracefulStop(TimeSpan.FromSeconds(5));
            _shutdown.Dispose();
            _spec.Cleanup(_databaseId);
        }
    }

    private sealed class JournalInsertCounter : CommandInterceptor
    {
        private readonly string _journalTable;
        private readonly string _tagTable;
        private readonly ConcurrentQueue<int> _journalParameters = new();
        private readonly ConcurrentQueue<int> _tagParameters = new();
        private readonly ConcurrentQueue<int> _combinedParameters = new();
        private int _journalInserts;

        public JournalInsertCounter(string journalTable, string tagTable)
        {
            _journalTable = journalTable;
            _tagTable = tagTable;
        }

        /// <summary>Journal INSERT commands that executed (opened their OUTPUT/RETURNING reader).</summary>
        public int JournalInserts => Volatile.Read(ref _journalInserts);

        /// <summary>Parameter count of every journal INSERT command sent.</summary>
        public int[] JournalParameters => _journalParameters.ToArray();

        /// <summary>Parameter count of every tag-table INSERT command sent.</summary>
        public int[] TagParameters => _tagParameters.ToArray();

        /// <summary>
        /// Parameter count of every single-statement command, which inserts journal rows in a CTE and
        /// tag rows from its RETURNING output.
        /// </summary>
        public int[] CombinedParameters => _combinedParameters.ToArray();

        public void Reset()
        {
            Interlocked.Exchange(ref _journalInserts, 0);
            _journalParameters.Clear();
            _tagParameters.Clear();
            _combinedParameters.Clear();
        }

        public override DbCommand CommandInitialized(CommandEventData eventData, DbCommand command)
        {
            if (IsCombinedInsert(command))
                _combinedParameters.Enqueue(command.Parameters.Count);
            else if (IsInsertInto(command, _tagTable))
                _tagParameters.Enqueue(command.Parameters.Count);
            else if (IsInsertInto(command, _journalTable))
                _journalParameters.Enqueue(command.Parameters.Count);
            return command;
        }

        // The AsQueryable path uses INSERT ... OUTPUT/RETURNING, which runs as a reader.
        public override void AfterExecuteReader(CommandEventData eventData, DbCommand command,
            CommandBehavior commandBehavior, DbDataReader dataReader)
        {
            if (!IsInsertInto(command, _tagTable) && IsInsertInto(command, _journalTable))
                Interlocked.Increment(ref _journalInserts);
        }

        // The tag table name contains the journal table name, so count INSERTs rather than names.
        private bool IsCombinedInsert(DbCommand command)
            => command.CommandText.Contains(_tagTable, StringComparison.OrdinalIgnoreCase) &&
               command.CommandText.Split("INSERT INTO", StringSplitOptions.None).Length > 2;

        private static bool IsInsertInto(DbCommand command, string table)
            => command.CommandText.Contains("INSERT INTO", StringComparison.OrdinalIgnoreCase) &&
               command.CommandText.Contains(table, StringComparison.OrdinalIgnoreCase);
    }
}
