// Exercises InsertWithOutputQuery on SQL Server with the table-variable lowering prototype.
using System.Diagnostics;
using System.Text.Json;
using LinqToDB;
using LinqToDB.Async;
using LinqToDB.Data;
using LinqToDB.DataProvider.SqlServer;
using LinqToDB.Mapping;

var cs = args[0];
var mode = args.Length > 1 ? args[1] : "check";
var options = new DataOptions().UseSqlServer(cs, SqlServerVersion.v2022, SqlServerProvider.MicrosoftDataSqlClient);

await using (var db = new DataConnection(options))
{
    await db.ExecuteAsync("DROP TABLE IF EXISTS tags; DROP TABLE IF EXISTS journal");
    await db.CreateTableAsync<Journal>();
    await db.CreateTableAsync<Tag>();
}

if (mode == "check")
{
    await Check("tags as VALUES", fk: false, json: false);
    await Check("tags as OPENJSON", fk: false, json: true);
    await Check("tags as OPENJSON, FK on tags", fk: true, json: true);
    await CheckSelect();
    await CheckRollback();
}
else
{
    await Bench(int.Parse(args[2]));
}

async Task Check(string name, bool fk, bool json)
{
    await using var db = new DataConnection(options);
    if (fk)
        await db.ExecuteAsync("IF OBJECT_ID('fk_tags') IS NULL ALTER TABLE tags ADD CONSTRAINT fk_tags FOREIGN KEY (ordering_id) REFERENCES journal(ordering)");
    var pid = "pid-" + Guid.NewGuid().ToString("N")[..8];
    await WriteSingle(db, pid, 1, 5, json, hashJoin: !fk);
    Console.WriteLine($"=== {name}\n{db.LastQuery}");
    var rows = await db.GetTable<Journal>().Where(j => j.PersistenceId == pid).ToListAsync();
    var tags = await db.GetTable<Tag>().Where(t => t.PersistenceId == pid).ToListAsync();
    var correlated = tags.All(t => rows.Single(r => r.SequenceNumber == t.SequenceNumber).Ordering == t.OrderingId);
    Console.WriteLine($"--> journal rows {rows.Count}, tag rows {tags.Count}, correlated {correlated}\n");
}

async Task CheckSelect()
{
    await using var db = new DataConnection(options);
    var pid = "pid-" + Guid.NewGuid().ToString("N")[..8];
    var result = await db.GetTable<Journal>()
        .InsertWithOutputQuery(() => new Journal { PersistenceId = pid, SequenceNumber = 1, Message = new byte[] { 1 } })
        .Select(j => new { j.Ordering, j.SequenceNumber })
        .ToListAsync();
    Console.WriteLine($"=== select over the output\n{db.LastQuery}\n--> {result.Count} row(s), ordering {result[0].Ordering}\n");
}

async Task CheckRollback()
{
    await using var db = new DataConnection(options);
    var pid = "pid-" + Guid.NewGuid().ToString("N")[..8];
    await using (var tx = await db.BeginTransactionAsync())
    {
        // Duplicate tag for the same row: the second statement fails on the primary key.
        try
        {
            await WriteSingle(db, pid, 1, 1, json: true, tagsFor: _ => new[] { "dup", "dup" });
            Console.WriteLine("=== rollback: no error?!");
        }
        catch (Exception e)
        {
            Console.WriteLine($"=== rollback: second statement failed as expected ({e.GetType().Name})");
        }

        await tx.RollbackAsync();
    }

    var left = await db.GetTable<Journal>().CountAsync(j => j.PersistenceId == pid);
    Console.WriteLine($"--> journal rows left after rollback: {left}\n");
}

static Task WriteSingle(DataConnection db, string pid, long first, int count, bool json, Func<long, string[]> tagsFor = null, bool hashJoin = true, bool parameterize = false)
{
    tagsFor ??= static _ => new[] { "perf-tag-0", "perf-tag-1" };
    var rows = Enumerable.Range(0, count)
        .Select(i => new JournalIns { PersistenceId = pid, SequenceNumber = first + i, Message = new byte[100] })
        .ToList();
    var tagRows = rows
        .SelectMany(r => tagsFor(r.SequenceNumber).Select(t => new TagIns { PersistenceId = r.PersistenceId, SequenceNumber = r.SequenceNumber, Tag = t }))
        .ToList();

    IQueryable<TagIns> tagSource;
    if (json)
    {
        var payload = JsonSerializer.Serialize(tagRows.Select(t => new { p = t.PersistenceId, s = t.SequenceNumber, t = t.Tag }));
        var parameter = new DataParameter("tags", payload, DataType.NVarChar);
        tagSource = db.FromSql<TagIns>(
            $"SELECT * FROM OPENJSON({parameter}) WITH (PersistenceId nvarchar(255) '$.p', SequenceNumber bigint '$.s', Tag nvarchar(64) '$.t')");
    }
    else
    {
        tagSource = tagRows.AsQueryable(db);
    }

    var source = parameterize ? rows.AsQueryable(db, static b => b.Parameterize()) : rows.AsQueryable(db);
    var inserted = source
        .InsertWithOutputQuery(db.GetTable<Journal>(), r => new Journal { PersistenceId = r.PersistenceId, SequenceNumber = r.SequenceNumber, Message = r.Message })
        .Select(j => new { j.Ordering, j.PersistenceId, j.SequenceNumber });

    var query =
        from e in inserted
        join t in tagSource on new { e.PersistenceId, e.SequenceNumber } equals new { t.PersistenceId, t.SequenceNumber }
        select new { e.Ordering, e.PersistenceId, e.SequenceNumber, t.Tag };

    // A query-wide HASH JOIN hint cannot be honoured when the target has a foreign key (Msg 8622).
    var final = hashJoin ? query.AsSqlServer().OptionHashJoin() : query;
    return final
        .InsertAsync(db.GetTable<Tag>(), x => new Tag { OrderingId = x.Ordering, PersistenceId = x.PersistenceId, SequenceNumber = x.SequenceNumber, TagValue = x.Tag });
}

static async Task WriteTwoTrip(DataConnection db, string pid, long first, int count, bool parameterize)
{
    var rows = Enumerable.Range(0, count)
        .Select(i => new JournalIns { PersistenceId = pid, SequenceNumber = first + i, Message = new byte[100] })
        .ToList();
    var inserted = new List<(long Ordering, string PersistenceId, long SequenceNumber)>(count);
    var source = parameterize ? rows.AsQueryable(db, static b => b.Parameterize()) : rows.AsQueryable(db);
    await foreach (var j in source.InsertWithOutputAsync(
        db.GetTable<Journal>(),
        r => new Journal { PersistenceId = r.PersistenceId, SequenceNumber = r.SequenceNumber, Message = r.Message },
        j => new { j.Ordering, j.PersistenceId, j.SequenceNumber }))
        inserted.Add((j.Ordering, j.PersistenceId, j.SequenceNumber));
    await db.GetTable<Tag>().BulkCopyAsync(
        new BulkCopyOptions { BulkCopyType = BulkCopyType.MultipleRows },
        inserted.SelectMany(e => new[] { "perf-tag-0", "perf-tag-1" }
            .Select(t => new Tag { OrderingId = e.Ordering, PersistenceId = e.PersistenceId, SequenceNumber = e.SequenceNumber, TagValue = t })));
}

async Task Bench(int concurrency)
{
    const int rowsPerWrite = 100;
    const int writes = 300;
    const int rounds = 10; // measured, after one warm-up round
    string[] variants = ["two-trip", "single-openjson", "two-trip-p", "single-openjson-p"];
    var results = variants.ToDictionary(v => v, _ => new List<double>());
    for (var round = 0; round <= rounds; round++)
    {
        foreach (var v in round % 2 == 0 ? variants : variants.Reverse().ToArray())
        {
            // Same starting point for every measurement: empty tables and no pending checkpoint work.
            await using (var reset = new DataConnection(options))
                await reset.ExecuteAsync("TRUNCATE TABLE tags; TRUNCATE TABLE journal; CHECKPOINT");

            var sw = Stopwatch.StartNew();
            await Task.WhenAll(Enumerable.Range(0, concurrency).Select(async w =>
            {
                await using var db = new DataConnection(options);
                var pid = $"{v}-{round}-{w}";
                for (var i = 0; i < writes / concurrency; i++)
                {
                    await using var tx = await db.BeginTransactionAsync();
                    var first = (long)i * rowsPerWrite + 1;
                    var p = v.EndsWith("-p");
                    if (v.StartsWith("two-trip"))
                        await WriteTwoTrip(db, pid, first, rowsPerWrite, p);
                    else
                        await WriteSingle(db, pid, first, rowsPerWrite, json: true, parameterize: p);
                    await tx.CommitAsync();
                }
            }));

            if (round > 0)
                results[v].Add(sw.Elapsed.TotalMilliseconds / writes);
        }
    }

    // Wall time divided by the writes of all writers, so it is inverse throughput, not the latency of one write.
    foreach (var (v, r) in results)
    {
        var sorted = r.Order().ToArray();
        var median = (sorted[(rounds - 1) / 2] + sorted[rounds / 2]) / 2;
        Console.WriteLine($"{v,-18} writers={concurrency}: median {median:F2} ms/write, range {sorted[0]:F2}-{sorted[^1]:F2}, {rowsPerWrite / median * 1000:F0} parent rows/s ({string.Join(" / ", r.Select(x => x.ToString("F2")))})");
    }
}

[Table("journal")]
public class Journal
{
    [Column("ordering"), PrimaryKey, Identity] public long Ordering { get; set; }
    [Column("persistence_id", Length = 255), NotNull] public string PersistenceId { get; set; }
    [Column("sequence_number")] public long SequenceNumber { get; set; }
    [Column("message"), NotNull] public byte[] Message { get; set; }
}

[Table("tags")]
public class Tag
{
    [Column("ordering_id"), PrimaryKey(1)] public long OrderingId { get; set; }
    [Column("tag", Length = 64), PrimaryKey(2), NotNull] public string TagValue { get; set; }
    [Column("persistence_id", Length = 255), NotNull] public string PersistenceId { get; set; }
    [Column("sequence_nr")] public long SequenceNumber { get; set; }
}

public class JournalIns
{
    public string PersistenceId { get; set; }
    public long SequenceNumber { get; set; }
    public byte[] Message { get; set; }
}

public class TagIns
{
    public string PersistenceId { get; set; }
    public long SequenceNumber { get; set; }
    public string Tag { get; set; }
}
