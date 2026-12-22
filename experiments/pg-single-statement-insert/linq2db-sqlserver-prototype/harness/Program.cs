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
else if (mode == "diag")
{
    await Diag(int.Parse(args[2]), args[3].Split(','), int.Parse(args[4]));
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

static Task WriteSingle(DataConnection db, string pid, long first, int count, bool json, Func<long, string[]> tagsFor = null, bool hashJoin = true, bool parameterize = false, string suffix = "")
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
        .InsertWithOutputQuery(db.GetTable<Journal>().TableName("journal" + suffix), r => new Journal { PersistenceId = r.PersistenceId, SequenceNumber = r.SequenceNumber, Message = r.Message })
        .Select(j => new { j.Ordering, j.PersistenceId, j.SequenceNumber });

    var query =
        from e in inserted
        join t in tagSource on new { e.PersistenceId, e.SequenceNumber } equals new { t.PersistenceId, t.SequenceNumber }
        select new { e.Ordering, e.PersistenceId, e.SequenceNumber, t.Tag };

    // A query-wide HASH JOIN hint cannot be honoured when the target has a foreign key (Msg 8622).
    var final = hashJoin ? query.AsSqlServer().OptionHashJoin() : query;
    return final
        .InsertAsync(db.GetTable<Tag>().TableName("tags" + suffix), x => new Tag { OrderingId = x.Ordering, PersistenceId = x.PersistenceId, SequenceNumber = x.SequenceNumber, TagValue = x.Tag });
}

static async Task WriteTwoTrip(DataConnection db, string pid, long first, int count, bool parameterize, string suffix = "", bool jsonTags = false)
{
    var rows = Enumerable.Range(0, count)
        .Select(i => new JournalIns { PersistenceId = pid, SequenceNumber = first + i, Message = new byte[100] })
        .ToList();
    var inserted = new List<(long Ordering, string PersistenceId, long SequenceNumber)>(count);
    var source = parameterize ? rows.AsQueryable(db, static b => b.Parameterize()) : rows.AsQueryable(db);
    await foreach (var j in source.InsertWithOutputAsync(
        db.GetTable<Journal>().TableName("journal" + suffix),
        r => new Journal { PersistenceId = r.PersistenceId, SequenceNumber = r.SequenceNumber, Message = r.Message },
        j => new { j.Ordering, j.PersistenceId, j.SequenceNumber }))
        inserted.Add((j.Ordering, j.PersistenceId, j.SequenceNumber));
    if (jsonTags)
    {
        var payload = JsonSerializer.Serialize(inserted.SelectMany(e => new[] { "perf-tag-0", "perf-tag-1" }
            .Select(t => new { o = e.Ordering, p = e.PersistenceId, s = e.SequenceNumber, t })));
        await db.ExecuteAsync(
            $"INSERT INTO tags{suffix} (ordering_id, persistence_id, sequence_nr, tag) SELECT o, p, s, t FROM OPENJSON(@tags) WITH (o bigint, p nvarchar(255), s bigint, t nvarchar(64))",
            new DataParameter("tags", payload, DataType.NVarChar));
        return;
    }

    await db.GetTable<Tag>().TableName("tags" + suffix).BulkCopyAsync(
        new BulkCopyOptions { BulkCopyType = BulkCopyType.MultipleRows },
        inserted.SelectMany(e => new[] { "perf-tag-0", "perf-tag-1" }
            .Select(t => new Tag { OrderingId = e.Ordering, PersistenceId = e.PersistenceId, SequenceNumber = e.SequenceNumber, TagValue = t })));
}

// The parent insert alone; both return the same rows to the client, with or without a table variable in between.
static async Task WriteJournalOnly(DataConnection db, string pid, long first, int count, bool tableVariable)
{
    var source = Enumerable.Range(0, count)
        .Select(i => new JournalIns { PersistenceId = pid, SequenceNumber = first + i, Message = new byte[100] })
        .ToList().AsQueryable(db, static b => b.Parameterize());
    if (tableVariable)
    {
        await source
            .InsertWithOutputQuery(db.GetTable<Journal>(), r => new Journal { PersistenceId = r.PersistenceId, SequenceNumber = r.SequenceNumber, Message = r.Message })
            .Select(j => new { j.Ordering, j.PersistenceId, j.SequenceNumber }).ToListAsync();
        return;
    }

    await foreach (var _ in source.InsertWithOutputAsync(
        db.GetTable<Journal>(),
        r => new Journal { PersistenceId = r.PersistenceId, SequenceNumber = r.SequenceNumber, Message = r.Message },
        j => new { j.Ordering, j.PersistenceId, j.SequenceNumber }))
    {
    }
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

// Where the time goes: waits of the writer sessions, and CPU, duration and compile time per statement.
async Task Diag(int concurrency, string[] variants, int rounds)
{
    const int rowsPerWrite = 100;
    const int writes = 300;
    var waits = variants.ToDictionary(v => v, _ => new Dictionary<string, (long Count, long Ms, long Signal)>());
    var stats = variants.ToDictionary(v => v, _ => new Dictionary<string, double[]>());
    var elapsed = variants.ToDictionary(v => v, _ => new List<double>());
    var objects = variants.ToDictionary(v => v, _ => new Dictionary<string, (long Count, long Ms)>());
    for (var round = 0; round <= rounds; round++)
    {
        foreach (var v in round % 2 == 0 ? variants : variants.Reverse().ToArray())
        {
            await using (var reset = new DataConnection(options))
            {
                var sequentialKey = v.Contains("-ofsk") ? "ON" : "OFF";
                for (var w = -1; w < concurrency; w++)
                {
                    var x = w < 0 ? "" : $"_{w}";
                    await reset.ExecuteAsync($"DROP TABLE IF EXISTS tags{x}; DROP TABLE IF EXISTS journal{x}");
                    await reset.CreateTableAsync<Journal>("journal" + x);
                    await reset.CreateTableAsync<Tag>("tags" + x);
                    await reset.ExecuteAsync($"ALTER INDEX ALL ON journal{x} SET (OPTIMIZE_FOR_SEQUENTIAL_KEY = {sequentialKey}); ALTER INDEX ALL ON tags{x} SET (OPTIMIZE_FOR_SEQUENTIAL_KEY = {sequentialKey})");
                }

                await reset.ExecuteAsync("CHECKPOINT; DBCC FREEPROCCACHE WITH NO_INFOMSGS");
            }

            var sessionWaits = new System.Collections.Concurrent.ConcurrentBag<(string, long, long, long)>();
            var sw = Stopwatch.StartNew();
            var ends = new double[concurrency];
            await Task.WhenAll(Enumerable.Range(0, concurrency).Select(async w =>
            {
                await using var db = new DataConnection(v.Contains("-gap") ? options.UseInterceptor(new RewriteInterceptor("SET NOCOUNT OFF;", "WAITFOR DELAY '00:00:00.002'; SET NOCOUNT OFF;"))
                    : v.Contains("-sort") ? options.UseInterceptor(new RewriteInterceptor("OPTION (HASH JOIN)", "ORDER BY [e].[Ordering], [t].[Tag] OPTION (HASH JOIN)"))
                    : options);
                var pid = $"{v}-{round}-{w}";
                var suffix = v.Contains("-sep") ? $"_{w}" : "";
                for (var i = 0; i < writes / concurrency; i++)
                {
                    await using var tx = await db.BeginTransactionAsync();
                    var first = (long)i * rowsPerWrite + 1;
                    var p = v.Contains("-p");
                    if (v.StartsWith("journal-"))
                        await WriteJournalOnly(db, pid, first, rowsPerWrite, tableVariable: v.Contains("tablevar"));
                    else if (v.StartsWith("two-trip"))
                        await WriteTwoTrip(db, pid, first, rowsPerWrite, p, suffix, v.Contains("-json"));
                    else
                        await WriteSingle(db, pid, first, rowsPerWrite, json: true, parameterize: p, suffix: suffix, hashJoin: !v.Contains("-nohint"));
                    await tx.CommitAsync();
                }
                ends[w] = sw.Elapsed.TotalMilliseconds;

                foreach (var r in await db.QueryToListAsync<WaitRow>("SELECT wait_type AS Name, waiting_tasks_count AS Tasks, wait_time_ms AS Ms, signal_wait_time_ms AS Signal FROM sys.dm_exec_session_wait_stats WHERE session_id = @@SPID"))
                    sessionWaits.Add((r.Name, r.Tasks, r.Ms, r.Signal));
            }));
            if (round == 0)
                continue;

            elapsed[v].Add(ends.Max() / writes);
            foreach (var (n, c, ms, sig) in sessionWaits)
            {
                waits[v].TryGetValue(n, out var old);
                waits[v][n] = (old.Count + c, old.Ms + ms, old.Signal + sig);
            }

            await using var read = new DataConnection(options);
            foreach (var r in await read.QueryToListAsync<WaitRow>("""
                SELECT CASE WHEN o.name LIKE 'journal%' THEN 'page latch on journal' ELSE 'page latch on tags' END AS Name,
                    SUM(i.page_latch_wait_count) AS Tasks, SUM(i.page_latch_wait_in_ms) AS Ms, CAST(0 AS bigint) AS Signal
                FROM sys.dm_db_index_operational_stats(DB_ID(), NULL, NULL, NULL) i JOIN sys.tables o ON o.object_id = i.object_id
                GROUP BY CASE WHEN o.name LIKE 'journal%' THEN 'page latch on journal' ELSE 'page latch on tags' END
                """))
            {
                objects[v].TryGetValue(r.Name, out var old);
                objects[v][r.Name] = (old.Count + r.Tasks, old.Ms + r.Ms);
            }

            foreach (var r in await read.QueryToListAsync<StatRow>("""
                SELECT LEFT(REPLACE(REPLACE(LTRIM(SUBSTRING(t.text, q.statement_start_offset / 2 + 1, 30)), CHAR(10), ' '), CHAR(13), ' '), 20) AS Name,
                    SUM(q.execution_count) AS Executions, COUNT_BIG(*) AS Plans, SUM(q.plan_generation_num) AS Generations,
                    SUM(q.total_worker_time) / 1000.0 AS Cpu, SUM(q.total_elapsed_time) / 1000.0 AS Elapsed,
                    SUM(q.total_logical_reads) AS Reads, MAX(q.max_dop) AS Dop, CAST(MAX(q.max_grant_kb) AS bigint) AS GrantKb
                FROM sys.dm_exec_query_stats q CROSS APPLY sys.dm_exec_sql_text(q.sql_handle) t
                WHERE t.text LIKE '%journal%' OR t.text LIKE '%tags%'
                GROUP BY LEFT(REPLACE(REPLACE(LTRIM(SUBSTRING(t.text, q.statement_start_offset / 2 + 1, 30)), CHAR(10), ' '), CHAR(13), ' '), 20)
                """))
            {
                var a = stats[v].TryGetValue(r.Name, out var e) ? e : stats[v][r.Name] = new double[8];
                a[0] += r.Executions; a[1] += r.Plans; a[2] += r.Generations; a[3] += r.Cpu; a[4] += r.Elapsed; a[5] += r.Reads;
                a[6] = Math.Max(a[6], r.Dop); a[7] = Math.Max(a[7], r.GrantKb);
            }
        }
    }

    double total = writes * rounds;
    foreach (var v in variants)
    {
        Console.WriteLine($"\n=== {v}, writers={concurrency}: median {elapsed[v].Order().ElementAt(rounds / 2):F2} ms/write; time in one write {elapsed[v].Order().ElementAt(rounds / 2) * concurrency:F2} ms ({string.Join(" / ", elapsed[v].Select(x => x.ToString("F2")))})");
        foreach (var (n, a) in stats[v].OrderByDescending(x => x.Value[4]).Take(5))
            Console.WriteLine($"  {n,-22} exec {a[0] / total:F2}/write, plans {a[1] / rounds:F0}, gen {a[2] / rounds:F0}, cpu {a[3] / total:F3} ms, elapsed {a[4] / total:F3} ms, reads {a[5] / total:F0}, dop {a[6]}, grant {a[7]} KB");
        foreach (var (n, x) in objects[v])
            Console.WriteLine($"  {n,-31} {x.Count / total:F2}/write, {x.Ms / total:F3} ms/write");
        foreach (var (n, x) in waits[v].OrderByDescending(x => x.Value.Ms).Take(7))
            Console.WriteLine($"  wait {n,-26} {x.Count / total:F2}/write, {x.Ms / total:F3} ms/write (signal {x.Signal / total:F3})");
    }
}

// Edits the generated batch, to try variations without changing the prototype.
public class RewriteInterceptor(string find, string replacement) : LinqToDB.Interceptors.CommandInterceptor
{
    public override System.Data.Common.DbCommand CommandInitialized(LinqToDB.Interceptors.CommandEventData eventData, System.Data.Common.DbCommand command)
    {
        if (command.CommandText.Contains("@CTE_1"))
        {
            if (!command.CommandText.Contains(find))
                throw new InvalidOperationException($"'{find}' not found in: {command.CommandText}");
            command.CommandText = command.CommandText.Replace(find, replacement);
        }

        return command;
    }
}

public class WaitRow { public string Name { get; set; } public long Tasks { get; set; } public long Ms { get; set; } public long Signal { get; set; } }
public class StatRow
{
    public string Name { get; set; } public long Executions { get; set; } public long Plans { get; set; } public long Generations { get; set; }
    public double Cpu { get; set; } public double Elapsed { get; set; } public long Reads { get; set; } public long Dop { get; set; } public long GrantKb { get; set; }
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
