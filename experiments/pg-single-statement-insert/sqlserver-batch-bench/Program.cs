// Compares, on SQL Server, today's two round trips (INSERT ... OUTPUT read back, then a tag INSERT)
// with one command batch that stages the OUTPUT rows in a table variable and inserts the tags from it.
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;

var cs = args[0];
const int Rows = 100, Tags = 2, Writes = 300;
var concurrency = args.Length > 1 ? int.Parse(args[1]) : 1;
var payload = new byte[100];

await using (var c = new SqlConnection(cs))
{
    await c.OpenAsync();
    await using var cmd = new SqlCommand("""
        DROP TABLE IF EXISTS tags; DROP TABLE IF EXISTS journal;
        CREATE TABLE journal (ordering bigint IDENTITY PRIMARY KEY, deleted bit NOT NULL, persistence_id nvarchar(255) NOT NULL,
          sequence_number bigint NOT NULL, created bigint NOT NULL, tags nvarchar(100) NULL, message varbinary(max) NOT NULL,
          identifier int NULL, manifest nvarchar(500) NOT NULL, writer_uuid nvarchar(128) NULL,
          CONSTRAINT uq_journal UNIQUE (persistence_id, sequence_number));
        CREATE TABLE tags (ordering_id bigint NOT NULL, tag nvarchar(64) NOT NULL, persistence_id nvarchar(255) NOT NULL,
          sequence_nr bigint NOT NULL, PRIMARY KEY (ordering_id, tag));
        """, c);
    await cmd.ExecuteNonQueryAsync();
}

if (args.Length > 2 && args[2] == "stats")
{
    foreach (var v in new[] { "two-trip", "batch-values", "batch-openjson" })
    {
        Console.WriteLine($"== {v}");
        await Run(v, $"stats-{v}", 3, statistics: true);
    }
    return;
}

long seqBase = 0;
string[] variants = args.Length > 2 && args[2] == "param" ? ["two-trip-p", "batch-values-p", "batch-openjson-p"] : ["two-trip", "batch-values", "batch-openjson"];
var results = variants.ToDictionary(v => v, _ => new List<double>());
for (var round = 0; round < 4; round++)
{
    foreach (var v in round % 2 == 0 ? variants : variants.Reverse().ToArray())
    {
        var start = Interlocked.Add(ref seqBase, (long)Writes * Rows);
        var sw = Stopwatch.StartNew();
        await Task.WhenAll(Enumerable.Range(0, concurrency).Select(w => Run(v, $"pid-{v}-{round}-{w}", Writes / concurrency)));
        sw.Stop();
        if (round > 0) // first round is warm-up
            results[v].Add(sw.Elapsed.TotalMilliseconds / Writes);
    }
}
foreach (var (v, r) in results)
    Console.WriteLine($"{v,-15} concurrency={concurrency}: {r.Average():F2} ms/write  ({string.Join(" / ", r.Select(x => x.ToString("F2")))})");

async Task Run(string variant, string pid, int writes, bool statistics = false)
{
    await using var c = new SqlConnection(cs);
    await c.OpenAsync();
    if (statistics)
    {
        c.InfoMessage += (_, e) => Console.WriteLine("   " + e.Message.ReplaceLineEndings(" ").Trim());
        await new SqlCommand("SET STATISTICS TIME ON", c).ExecuteNonQueryAsync();
    }
    for (var i = 0; i < writes; i++)
    {
        var first = (long)i * Rows + 1;
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var p = variant.EndsWith("-p");
        switch (p ? variant[..^2] : variant)
        {
            case "two-trip":
            {
                var cmd = JournalInsert(c, tx, pid, first, outputInto: false, p);
                var inserted = new List<(long Ordering, string Pid, long Seq)>(Rows);
                await using (var r = await cmd.ExecuteReaderAsync())
                    while (await r.ReadAsync())
                        inserted.Add((r.GetInt64(0), r.GetString(1), r.GetInt64(2)));
                var sb = new StringBuilder("INSERT INTO tags (ordering_id, tag, persistence_id, sequence_nr) VALUES ");
                var n = 0;
                var tagCmd = new SqlCommand { Connection = c, Transaction = tx };
                foreach (var row in inserted)
                    for (var t = 0; t < Tags; t++)
                    {
                        if (p)
                        {
                            sb.Append(n == 0 ? "" : ",").Append($"(@o{n},@t{n},@tp{n},@ts{n})");
                            tagCmd.Parameters.Add(new SqlParameter($"@o{n}", System.Data.SqlDbType.BigInt) { Value = row.Ordering });
                            tagCmd.Parameters.Add(new SqlParameter($"@t{n}", System.Data.SqlDbType.NVarChar, 64) { Value = $"perf-tag-{t}" });
                            tagCmd.Parameters.Add(new SqlParameter($"@tp{n}", System.Data.SqlDbType.NVarChar, 255) { Value = row.Pid });
                            tagCmd.Parameters.Add(new SqlParameter($"@ts{n}", System.Data.SqlDbType.BigInt) { Value = row.Seq });
                        }
                        else
                            sb.Append(n == 0 ? "" : ",").Append($"({row.Ordering},N'perf-tag-{t}',N'{row.Pid}',{row.Seq})");
                        n++;
                    }
                tagCmd.CommandText = sb.ToString();
                await tagCmd.ExecuteNonQueryAsync();
                break;
            }
            case "batch-values":
            {
                var cmd = JournalInsert(c, tx, pid, first, outputInto: true, p);
                var sb = new StringBuilder(cmd.CommandText).Append(
                    ";\nINSERT INTO tags (ordering_id, tag, persistence_id, sequence_nr) SELECT i.ordering, t.tag, i.persistence_id, i.sequence_number FROM @ins i JOIN (VALUES ");
                for (var s = 0; s < Rows; s++)
                    for (var t = 0; t < Tags; t++)
                    {
                        if (p)
                        {
                            var n = s * Tags + t;
                            sb.Append(n == 0 ? "" : ",").Append($"(@tp{n},@ts{n},@t{n})");
                            cmd.Parameters.Add(new SqlParameter($"@tp{n}", System.Data.SqlDbType.NVarChar, 255) { Value = pid });
                            cmd.Parameters.Add(new SqlParameter($"@ts{n}", System.Data.SqlDbType.BigInt) { Value = first + s });
                            cmd.Parameters.Add(new SqlParameter($"@t{n}", System.Data.SqlDbType.NVarChar, 64) { Value = $"perf-tag-{t}" });
                        }
                        else
                            sb.Append(s + t == 0 ? "" : ",").Append($"(N'{pid}',{first + s},N'perf-tag-{t}')");
                    }
                sb.Append(") t(pid, seq, tag) ON t.pid = i.persistence_id AND t.seq = i.sequence_number");
                cmd.CommandText = sb.ToString();
                await cmd.ExecuteNonQueryAsync();
                break;
            }
            case "batch-openjson":
            {
                var cmd = JournalInsert(c, tx, pid, first, outputInto: true, p);
                var tags = new List<object>(Rows * Tags);
                for (var s = 0; s < Rows; s++)
                    for (var t = 0; t < Tags; t++)
                        tags.Add(new { p = pid, s = first + s, t = $"perf-tag-{t}" });
                cmd.CommandText += """
                    ;
                    INSERT INTO tags (ordering_id, tag, persistence_id, sequence_nr)
                    SELECT i.ordering, t.tag, i.persistence_id, i.sequence_number FROM @ins i
                    JOIN OPENJSON(@tags) WITH (pid nvarchar(255) '$.p', seq bigint '$.s', tag nvarchar(64) '$.t') t
                      ON t.pid = i.persistence_id AND t.seq = i.sequence_number
                    OPTION (HASH JOIN)
                    """;
                cmd.Parameters.Add(new SqlParameter("@tags", System.Data.SqlDbType.NVarChar, -1) { Value = JsonSerializer.Serialize(tags) });
                await cmd.ExecuteNonQueryAsync();
                break;
            }
        }
        await tx.CommitAsync();
    }
}

// Same shape as the AsQueryable inline mode: strings and the payload as parameters, numbers inlined.
SqlCommand JournalInsert(SqlConnection c, SqlTransaction tx, string pid, long first, bool outputInto, bool parameterizeAll)
{
    var cmd = new SqlCommand { Connection = c, Transaction = tx };
    var sb = new StringBuilder();
    if (outputInto)
        sb.Append("DECLARE @ins TABLE (ordering bigint, persistence_id nvarchar(255), sequence_number bigint);\n");
    sb.Append("INSERT INTO journal (deleted, persistence_id, sequence_number, created, message, identifier, manifest, writer_uuid) OUTPUT inserted.ordering, inserted.persistence_id, inserted.sequence_number ");
    if (outputInto)
        sb.Append("INTO @ins ");
    sb.Append("SELECT 0, v.p, v.s, v.c, v.m, v.i, v.mf, v.w FROM (VALUES ");
    for (var s = 0; s < Rows; s++)
    {
        if (parameterizeAll)
        {
            sb.Append(s == 0 ? "" : ",").Append($"(@p{s},@s{s},@c{s},@m{s},@i{s},@mf{s},@w{s})");
            cmd.Parameters.Add(new SqlParameter($"@s{s}", System.Data.SqlDbType.BigInt) { Value = first + s });
            cmd.Parameters.Add(new SqlParameter($"@c{s}", System.Data.SqlDbType.BigInt) { Value = DateTime.UtcNow.Ticks });
            cmd.Parameters.Add(new SqlParameter($"@i{s}", System.Data.SqlDbType.Int) { Value = 1 });
        }
        else
            sb.Append(s == 0 ? "" : ",").Append($"(@p{s},{first + s},{DateTime.UtcNow.Ticks},@m{s},1,@mf{s},@w{s})");
        cmd.Parameters.Add(new SqlParameter($"@p{s}", System.Data.SqlDbType.NVarChar, 255) { Value = pid });
        cmd.Parameters.Add(new SqlParameter($"@m{s}", System.Data.SqlDbType.VarBinary, -1) { Value = payload });
        cmd.Parameters.Add(new SqlParameter($"@mf{s}", System.Data.SqlDbType.NVarChar, 500) { Value = "" });
        cmd.Parameters.Add(new SqlParameter($"@w{s}", System.Data.SqlDbType.NVarChar, 128) { Value = "writer" });
    }
    sb.Append(") v(p, s, c, m, i, mf, w)");
    cmd.CommandText = sb.ToString();
    return cmd;
}
