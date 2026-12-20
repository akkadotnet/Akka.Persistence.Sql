// Single-round-trip shapes for the SQL Server tagged insert, against the tables Akka creates (same indexes), compared
// with the journal DAO's current two-round-trip path. Also times ways to build the JSON tag parameter.
using System.Buffers;
using System.Collections.Immutable;
using System.Data;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Akka.Actor;
using Akka.Configuration;
using Akka.Event;
using Akka.Persistence;
using Akka.Persistence.Journal;
using Akka.Persistence.Sql;
using Akka.Persistence.Sql.Config;
using Akka.Persistence.Sql.Db;
using Akka.Persistence.Sql.Journal.Dao;
using Akka.Streams;
using Microsoft.Data.SqlClient;
using static Shared;

var cs = args[0];
var mode = args[1];
if (mode == "json")
{
    JsonBuild.Run(cs);
    return;
}

var rounds = int.Parse(args[2]);
var only = args.Length > 3 ? args[3] : "";
var sys = ActorSystem.Create("bench", "akka.loglevel = WARNING");
var materializer = ActorMaterializer.Create(sys, ActorMaterializerSettings.Create(sys));

(string Name, int Clients, int Events, int Writes, int Tags)[] scenarios =
[
    ("1 client, 10 events, 2 tags", 1, 10, 300, 2),
    ("1 client, 100 events, 2 tags", 1, 100, 150, 2),
    ("3 clients, 100 events, 2 tags", 3, 100, 100, 2),
    ("3 clients, 100 events, 4 tags", 3, 100, 100, 4),
];
// raw-* go straight through Microsoft.Data.SqlClient; l2-* through linq2db; dao-* through the journal DAO.
string[] variants = ["dao-literals", "dao-json", "l2-output-json", "l2-join-back", "l2-execute-join-back", "l2-execute-join-back-json"];
if (args.Length > 4) variants = args[4].Split(',');

var tables = new Dictionary<string, string>();
var daos = new Dictionary<string, ByteArrayJournalDao>();
foreach (var v in variants)
{
    var table = "st_" + v.Replace("-", "_");
    tables[v] = table;
    var config = new JournalConfig(ConfigurationFactory.ParseString($$"""
        connection-string = "{{cs}}"
        provider-name = "SqlServer.2022"
        tag-write-mode = TagTable
        tagtable-asqueryable-insert-mode = parameterized
        tagtable-asqueryable-tags-as-json = {{(v == "dao-json" ? "on" : "off")}}
        default.journal.table-name = "{{table}}"
        default.metadata.table-name = "{{table}}_metadata"
        default.tag.table-name = "{{table}}_tags"
        """).WithFallback(SqlPersistence.DefaultJournalConfiguration));
    var dao = new ByteArrayJournalDao(sys.Scheduler.Advanced, materializer, new AkkaPersistenceDataConnectionFactory(config),
        config, sys.Serialization, Logging.GetLogger(sys, "bench"), "bench", CancellationToken.None);
    await dao.InitializeTables(CancellationToken.None);
    daos[v] = dao;
}

await Check();

var elapsed = new Dictionary<(string, string), List<double>>();
foreach (var s in scenarios.Where(x => x.Name.Contains(only)))
{
    for (var round = 0; round <= rounds; round++)
    {
        for (var k = 0; k < variants.Length; k++)
        {
            var v = variants[(k + round) % variants.Length];
            var t = tables[v];
            await Exec($"TRUNCATE TABLE {t}; TRUNCATE TABLE {t}_tags; CHECKPOINT; DBCC FREEPROCCACHE WITH NO_INFOMSGS");
            var events = s.Clients * s.Events * s.Writes;
            var counters = await Counters();
            var sw = Stopwatch.StartNew();
            await Task.WhenAll(Enumerable.Range(0, s.Clients).Select(async c =>
            {
                var pid = $"entity-{round}-{c}";
                var tags = Enumerable.Range(0, s.Tags).Select(i => i == 0 ? "all-events" : $"tag-{i}-{c % 20}").ToArray();
                await using var connection = new SqlConnection(cs);
                await using var db = new LinqToDB.Data.DataConnection(Linq2DbShapes.Options(cs));
                if (v.StartsWith("raw-"))
                    await connection.OpenAsync();
                for (var w = 0; w < s.Writes; w++)
                {
                    var first = (long)w * s.Events + 1;
                    if (v.StartsWith("dao-"))
                        await WriteDao(daos[v], pid, first, s.Events, tags);
                    else if (v.EndsWith("-serial"))
                    {
                        // Same writes, but only one client in the database at a time.
                        await Shared.SerialGate.WaitAsync();
                        try { await Linq2DbShapes.Write(db, v[..^"-serial".Length], t, pid, first, s.Events, tags); }
                        finally { Shared.SerialGate.Release(); }
                    }
                    else if (v.EndsWith("-conn"))
                    {
                        // A pooled connection per write, as the DAO does.
                        await using var perWrite = new LinqToDB.Data.DataConnection(Linq2DbShapes.Options(cs));
                        await Linq2DbShapes.Write(perWrite, v[..^"-conn".Length], t, pid, first, s.Events, tags);
                    }
                    else if (v.StartsWith("l2-"))
                        await Linq2DbShapes.Write(db, v, t, pid, first, s.Events, tags);
                    else
                        await WriteRaw(connection, v, t, pid, first, s.Events, tags);
                }
            }));
            sw.Stop();
            var after = await Counters();
            if (only != "")
            {
                Console.WriteLine($"  {v,-26} round {round}: {sw.Elapsed.TotalMilliseconds * 1000 / events,7:F1} us/event, {after.Requests - counters.Requests} requests, {after.Commits - counters.Commits} commits, latch waits/ms journal {await Scalar($"SELECT SUM(page_latch_wait_count) FROM sys.dm_db_index_operational_stats(DB_ID(), OBJECT_ID('{t}'), NULL, NULL)")}/{await Scalar($"SELECT SUM(page_latch_wait_in_ms) FROM sys.dm_db_index_operational_stats(DB_ID(), OBJECT_ID('{t}'), NULL, NULL)")}, tags {await Scalar($"SELECT SUM(page_latch_wait_count) FROM sys.dm_db_index_operational_stats(DB_ID(), OBJECT_ID('{t}_tags'), NULL, NULL)")}/{await Scalar($"SELECT SUM(page_latch_wait_in_ms) FROM sys.dm_db_index_operational_stats(DB_ID(), OBJECT_ID('{t}_tags'), NULL, NULL)")}");
                await using var qc = new SqlConnection(cs);
                await qc.OpenAsync();
                await using var qs = new SqlCommand($"""
                    SELECT LEFT(REPLACE(REPLACE(SUBSTRING(st.text, q.statement_start_offset / 2 + 1, 400), CHAR(13), ' '), CHAR(10), ' '), 90),
                           SUM(q.execution_count), SUM(q.total_elapsed_time) / 1000.0 / SUM(q.execution_count), SUM(q.total_worker_time) / 1000.0 / SUM(q.execution_count), COUNT(*)
                    FROM sys.dm_exec_query_stats q CROSS APPLY sys.dm_exec_sql_text(q.sql_handle) st
                    WHERE st.text LIKE '%{t}%' AND st.text NOT LIKE '%dm_exec%' AND st.text LIKE '%INSERT%'
                    GROUP BY LEFT(REPLACE(REPLACE(SUBSTRING(st.text, q.statement_start_offset / 2 + 1, 400), CHAR(13), ' '), CHAR(10), ' '), 90)
                    """, qc);
                await using var rd = await qs.ExecuteReaderAsync();
                while (await rd.ReadAsync())
                    Console.WriteLine($"      {rd.GetInt64(1),5} exec, {rd.GetDecimal(2),7:F2} ms elapsed, {rd.GetDecimal(3),6:F2} ms cpu, {rd.GetInt32(4)} plans: {rd.GetString(0)}");
            }
            await Verify(t, events, events * s.Tags, $"{s.Name} {v}");
            if (round == 0)
                continue;
            if (!elapsed.TryGetValue((s.Name, v), out var list))
                elapsed[(s.Name, v)] = list = [];
            list.Add(sw.Elapsed.TotalMilliseconds * 1000 / events);
        }
    }

    Console.WriteLine($"\n### {s.Name} (microseconds per event, median of {rounds}; change = median round-by-round difference)");
    var baseline = elapsed[(s.Name, "dao-json")];
    foreach (var v in variants)
    {
        var r = elapsed[(s.Name, v)];
        Console.WriteLine($"{v,-20} {Median(r),7:F1} ({r.Min():F1}-{r.Max():F1})  vs dao-json {Change(baseline, r)}");
    }
}

await sys.Terminate();

static Task WriteDao(ByteArrayJournalDao dao, string pid, long first, int count, string[] tags)
{
    var set = tags.ToImmutableHashSet();
    var batch = Enumerable.Range(0, count)
        .Select(i => (IPersistentRepresentation)new Persistent(new Tagged(new byte[100], set), first + i, pid, writerGuid: "writer"))
        .ToImmutableList();
    return dao.AsyncWriteMessages([new AtomicWrite(batch)], CancellationToken.None).ContinueWith(t =>
    {
        var e = t.Result.FirstOrDefault(x => x != null);
        if (e != null) throw e;
    });
}

static async Task WriteRaw(SqlConnection connection, string v, string t, string pid, long first, int count, string[] tags)
{
    await using var tx = (SqlTransaction)await connection.BeginTransactionAsync();
    if (v == "raw-join-back-params")
    {
        await WriteJoinBackParams(connection, tx, t, pid, first, count, tags);
        await tx.CommitAsync();
        return;
    }

    var withTags = v != "raw-two-commands";
    var rows = new SqlParameter("@rows", SqlDbType.NVarChar, -1) { Value = RowsJson(pid, first, count, tags, withTags) };
    string sql = v switch
    {
        "raw-two-commands" => $"INSERT INTO {t} ({RowColumns}) OUTPUT inserted.ordering, inserted.persistence_id, inserted.sequence_number SELECT {RowValues} FROM {RowSource}",
        "raw-table-variable" => $"""
            SET NOCOUNT ON;
            DECLARE @out TABLE (o bigint, p nvarchar(255), s bigint);
            INSERT INTO {t} ({RowColumns}) OUTPUT inserted.ordering, inserted.persistence_id, inserted.sequence_number INTO @out
            SELECT {RowValues} FROM {RowSource};
            INSERT INTO {t}_tags (ordering_id, persistence_id, sequence_nr, tag)
            SELECT o.o, o.p, o.s, g.value FROM @out o INNER HASH JOIN {RowSource} r ON r.p = o.p AND r.s = o.s CROSS APPLY OPENJSON(r.t) g;
            """,
        "raw-merge" => $"""
            SET NOCOUNT ON;
            DECLARE @out TABLE (o bigint, i int);
            MERGE INTO {t} USING (SELECT * FROM {RowSource}) r ON 1 = 0
            WHEN NOT MATCHED THEN INSERT ({RowColumns}) VALUES ({RowValues.Replace("c, p, s, 0, m, f, d, w", "r.c, r.p, r.s, 0, r.m, r.f, r.d, r.w")})
            OUTPUT inserted.ordering, r.i INTO @out;
            INSERT INTO {t}_tags (ordering_id, persistence_id, sequence_nr, tag)
            SELECT o.o, r.p, r.s, g.value FROM @out o INNER HASH JOIN {RowSource} r ON r.i = o.i CROSS APPLY OPENJSON(r.t) g;
            """,
        "raw-join-back" => $"""
            SET NOCOUNT ON;
            INSERT INTO {t} ({RowColumns}) SELECT {RowValues} FROM {RowSource};
            INSERT INTO {t}_tags (ordering_id, persistence_id, sequence_nr, tag)
            SELECT j.ordering, r.p, r.s, g.value FROM {RowSource} r
            JOIN {t} j ON j.persistence_id = r.p AND j.sequence_number = r.s
            CROSS APPLY OPENJSON(r.t) g;
            """,
        _ => throw new ArgumentException(v),
    };

    await using (var cmd = new SqlCommand(sql, connection, tx))
    {
        cmd.Parameters.Add(rows);
        if (v == "raw-two-commands")
        {
            var inserted = new List<(long, string, long)>(count);
            await using (var reader = await cmd.ExecuteReaderAsync())
                while (await reader.ReadAsync())
                    inserted.Add((reader.GetInt64(0), reader.GetString(1), reader.GetInt64(2)));
            await using var tagCmd = new SqlCommand(
                $"INSERT INTO {t}_tags (ordering_id, persistence_id, sequence_nr, tag) SELECT o, p, s, t FROM OPENJSON(@tags) WITH (o bigint, p nvarchar(4000), s bigint, t nvarchar(4000))",
                connection, tx);
            tagCmd.Parameters.Add(new SqlParameter("@tags", SqlDbType.NVarChar, -1) { Value = TagsJson(inserted, tags) });
            await tagCmd.ExecuteNonQueryAsync();
        }
        else
        {
            await cmd.ExecuteNonQueryAsync();
        }
    }

    await tx.CommitAsync();
}

// Journal rows as ordinary parameters (one VALUES row each, as the DAO's parameterized mode sends them), tags as one
// JSON parameter, and the orderings read back through the unique (persistence_id, sequence_number) index.
static async Task WriteJoinBackParams(SqlConnection connection, SqlTransaction tx, string t, string pid, long first, int count, string[] tags)
{
    var sql = new StringBuilder("SET NOCOUNT ON;\nINSERT INTO ").Append(t).Append(" (").Append(RowColumns).Append(") VALUES ");
    await using var cmd = new SqlCommand { Connection = connection, Transaction = tx };
    var message = new byte[100];
    for (var i = 0; i < count; i++)
    {
        if (i > 0) sql.Append(',');
        sql.Append($"(@c{i}, @p{i}, @s{i}, 0, @m{i}, @f{i}, @d{i}, @w{i})");
        cmd.Parameters.Add(new SqlParameter($"@c{i}", SqlDbType.BigInt) { Value = 638700000000000000L + i });
        cmd.Parameters.Add(new SqlParameter($"@p{i}", SqlDbType.NVarChar, 255) { Value = pid });
        cmd.Parameters.Add(new SqlParameter($"@s{i}", SqlDbType.BigInt) { Value = first + i });
        cmd.Parameters.Add(new SqlParameter($"@m{i}", SqlDbType.VarBinary, -1) { Value = message });
        cmd.Parameters.Add(new SqlParameter($"@f{i}", SqlDbType.NVarChar, 500) { Value = "" });
        cmd.Parameters.Add(new SqlParameter($"@d{i}", SqlDbType.Int) { Value = 1 });
        cmd.Parameters.Add(new SqlParameter($"@w{i}", SqlDbType.NVarChar, 128) { Value = "writer" });
    }

    var tagRows = Enumerable.Range(0, count).Select(i => ((long)0, pid, first + i));
    sql.Append(";\nINSERT INTO ").Append(t).Append("_tags (ordering_id, persistence_id, sequence_nr, tag)\n")
        .Append("SELECT j.ordering, g.p, g.s, g.t FROM OPENJSON(@tags) WITH (p nvarchar(255), s bigint, t nvarchar(4000)) g\n")
        .Append("JOIN ").Append(t).Append(" j ON j.persistence_id = g.p AND j.sequence_number = g.s;");
    cmd.Parameters.Add(new SqlParameter("@tags", SqlDbType.NVarChar, -1) { Value = TagsJson(tagRows, tags) });
    cmd.CommandText = sql.ToString();
    await cmd.ExecuteNonQueryAsync();
}

// Every shape must store the same rows and correlate every tag with its journal row, also with special characters.
async Task Check()
{
    var odd = new[] { "it's", "\"q\"", "back\\slash", "\u00e9\u4e2d", "\ud83d\ude80" };
    foreach (var v in variants.Where(x => !x.StartsWith("dao-") && !x.EndsWith("-serial") && !x.EndsWith("-conn")))
    {
        var t = tables[v];
        await Exec($"TRUNCATE TABLE {t}; TRUNCATE TABLE {t}_tags");
        await using var connection = new SqlConnection(cs);
        await connection.OpenAsync();
        if (v.StartsWith("l2-"))
        {
            await using var db = new LinqToDB.Data.DataConnection(Linq2DbShapes.Options(cs));
            await Linq2DbShapes.Write(db, v, t, "p'id\u00e9", 1, 7, odd);
        }
        else
            await WriteRaw(connection, v, t, "p'id\u00e9", 1, 7, odd);
        await Verify(t, 7, 7 * odd.Length, "check " + v);
        var stored = await Scalar($"SELECT COUNT(*) FROM {t}_tags WHERE tag IN (N'it''s', N'\"q\"', N'back\\slash', N'\u00e9\u4e2d', N'\ud83d\ude80') AND persistence_id = N'p''id\u00e9'");
        var message = await Scalar($"SELECT COUNT(*) FROM {t} WHERE DATALENGTH(message) = 100 AND message = 0x{new string('0', 200)}");
        Console.WriteLine($"check {v}: tags with exact values {stored}/35, messages intact {message}/7");
    }
}

async Task<(long Requests, long Commits)> Counters()
{
    var requests = await Scalar("SELECT cntr_value FROM sys.dm_os_performance_counters WHERE counter_name = 'Batch Requests/sec'");
    var commits = await Scalar("SELECT cntr_value FROM sys.dm_os_performance_counters WHERE counter_name = 'Transactions/sec' AND instance_name = 'bench'");
    return (requests, commits);
}

async Task Verify(string t, long rows, long tags, string what)
{
    var r = await Scalar($"SELECT COUNT(*) FROM {t}");
    var c = await Scalar($"SELECT COUNT(*) FROM {t} j JOIN {t}_tags g ON g.ordering_id = j.ordering AND g.persistence_id = j.persistence_id AND g.sequence_nr = j.sequence_number");
    var all = await Scalar($"SELECT COUNT(*) FROM {t}_tags");
    if (r != rows || c != tags || all != tags)
        throw new Exception($"{what}: {r} rows, {c} correlated of {all} tags; expected {rows} and {tags}");
}

async Task Exec(string sql)
{
    await using var connection = new SqlConnection(cs);
    await connection.OpenAsync();
    await using var command = new SqlCommand(sql, connection) { CommandTimeout = 120 };
    await command.ExecuteNonQueryAsync();
}

async Task<long> Scalar(string sql)
{
    await using var connection = new SqlConnection(cs);
    await connection.OpenAsync();
    await using var command = new SqlCommand(sql, connection) { CommandTimeout = 120 };
    return Convert.ToInt64(await command.ExecuteScalarAsync());
}

static double Median(List<double> x)
{
    var s = x.Order().ToArray();
    return (s[(s.Length - 1) / 2] + s[s.Length / 2]) / 2;
}

static string Change(List<double> a, List<double> b)
{
    var d = a.Zip(b, (x, y) => y / x - 1).ToList();
    return $"{Median(d) * 100,4:F0}% ({d.Count(x => x < 0)}/{d.Count} faster)";
}


static class Shared
{
    public static readonly SemaphoreSlim SerialGate = new(1);
    public const string RowColumns = "created, persistence_id, sequence_number, deleted, message, manifest, identifier, writer_uuid";
    public const string RowSource = """
        OPENJSON(@rows) WITH (i int '$.i', p nvarchar(255) '$.p', s bigint '$.s', c bigint '$.c', m varbinary(max) '$.m',
                              f nvarchar(500) '$.f', d int '$.d', w nvarchar(128) '$.w', t nvarchar(max) '$.t' AS JSON)
        """;
    public const string RowValues = "c, p, s, 0, m, f, d, w";

    // Journal rows (and their tags) as one JSON parameter; message as base64, which OPENJSON decodes into varbinary.
    public static string RowsJson(string pid, long first, int count, string[] tags, bool withTags)
    {
        var buffer = new ArrayBufferWriter<byte>(count * 300);
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartArray();
            var message = new byte[100];
            for (var i = 0; i < count; i++)
            {
                json.WriteStartObject();
                json.WriteNumber("i", i);
                json.WriteString("p", pid);
                json.WriteNumber("s", first + i);
                json.WriteNumber("c", 638700000000000000L + i);
                json.WriteBase64String("m", message);
                json.WriteString("f", "");
                json.WriteNumber("d", 1);
                json.WriteString("w", "writer");
                if (withTags)
                {
                    json.WriteStartArray("t");
                    foreach (var t in tags) json.WriteStringValue(t);
                    json.WriteEndArray();
                }
                json.WriteEndObject();
            }
            json.WriteEndArray();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static string TagsJson(IEnumerable<(long Ordering, string Pid, long Seq)> rows, string[] tags)
    {
        var buffer = new ArrayBufferWriter<byte>(4096);
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartArray();
            foreach (var r in rows)
                foreach (var t in tags)
                {
                    json.WriteStartObject();
                    json.WriteNumber("o", r.Ordering);
                    json.WriteString("p", r.Pid);
                    json.WriteNumber("s", r.Seq);
                    json.WriteString("t", t);
                    json.WriteEndObject();
                }
            json.WriteEndArray();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

}
