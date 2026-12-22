// Compares how the SQL Server tag rows are sent, through the real journal DAO (write queue, transaction, tables).
using System.Collections.Immutable;
using System.Diagnostics;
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

const string BatchRequests = "SELECT cntr_value FROM sys.dm_os_performance_counters WHERE counter_name = 'Batch Requests/sec'";
var cs = args[0];
var rounds = int.Parse(args[1]);
var only = args.Length > 2 ? args[2] : ""; // run only the scenarios whose name contains this
var sys = ActorSystem.Create("bench", "akka.loglevel = WARNING");
var materializer = ActorMaterializer.Create(sys, ActorMaterializerSettings.Create(sys));

// name, clients, events per write, writes per client, tags per event
(string Name, int Clients, int Events, int Writes, int Tags)[] scenarios =
[
    ("1 client, 1 event, 2 tags", 1, 1, 400, 2),
    ("1 client, 10 events, 2 tags", 1, 10, 300, 2),
    ("1 client, 100 events, 2 tags", 1, 100, 150, 2),
    ("3 clients, 100 events, 2 tags", 3, 100, 100, 2),
    ("3 clients, 100 events, 4 tags", 3, 100, 100, 4),
    ("300 clients, 1 event, 2 tags", 300, 1, 40, 2),
];
string[] modes = ["inline", "parameterized"];
string[] tagStyles = ["literals", "parameters", "json"];
var variants = modes.SelectMany(m => tagStyles.Select(t => (Mode: m, Tags: t))).ToArray();
var daos = new Dictionary<(string, string), (ByteArrayJournalDao Dao, string Table)>();
foreach (var v in variants)
{
    var table = $"j_{v.Mode}_{v.Tags}";
    var config = new JournalConfig(ConfigurationFactory.ParseString($$"""
        connection-string = "{{cs}}"
        provider-name = "SqlServer.2022"
        auto-initialize = true
        tag-write-mode = TagTable
        tagtable-asqueryable-insert-mode = {{v.Mode}}
        prefer-parameters-on-multirow-insert = {{(v.Tags == "parameters" ? "true" : "false")}}
        tagtable-asqueryable-tags-as-json = {{(v.Tags == "json" ? "on" : "off")}}
        default.journal.table-name = "{{table}}"
        default.metadata.table-name = "{{table}}_metadata"
        default.tag.table-name = "{{table}}_tags"
        """).WithFallback(SqlPersistence.DefaultJournalConfiguration));
    var dao = new ByteArrayJournalDao(sys.Scheduler.Advanced, materializer, new AkkaPersistenceDataConnectionFactory(config),
        config, sys.Serialization, Logging.GetLogger(sys, "bench"), "bench", CancellationToken.None);
    await dao.InitializeTables(CancellationToken.None);
    daos[v] = (dao, table);
}

var elapsed = new Dictionary<(string, (string, string)), List<double>>();
var cpu = new Dictionary<(string, (string, string)), List<double>>();
var requests = new Dictionary<(string, (string, string)), List<double>>();
foreach (var s in scenarios.Where(x => x.Name.Contains(only)))
{
    for (var round = 0; round <= rounds; round++)
    {
        for (var k = 0; k < variants.Length; k++)
        {
            var v = variants[(k + round) % variants.Length];
            var (dao, table) = daos[v];
            await Scalar($"TRUNCATE TABLE {table}; TRUNCATE TABLE {table}_tags; CHECKPOINT; SELECT 0");
            GC.Collect();
            var events = s.Clients * s.Events * s.Writes;
            var requestsBefore = await Scalar(BatchRequests);
            var cpuBefore = Process.GetCurrentProcess().TotalProcessorTime;
            var sw = Stopwatch.StartNew();
            await Task.WhenAll(Enumerable.Range(0, s.Clients).Select(async c =>
            {
                var pid = $"entity-{round}-{c}";
                var tags = Enumerable.Range(0, s.Tags).Select(t => t == 0 ? "all-events" : $"tag-{t}-{c % 20}").ToImmutableHashSet();
                for (var w = 0; w < s.Writes; w++)
                {
                    var batch = Enumerable.Range(0, s.Events)
                        .Select(i => (IPersistentRepresentation)new Persistent(new Tagged(new byte[100], tags), w * s.Events + i + 1, pid, writerGuid: "writer"))
                        .ToImmutableList();
                    var results = await dao.AsyncWriteMessages([new AtomicWrite(batch)], CancellationToken.None);
                    if (results.Any(e => e != null))
                        throw results.First(e => e != null);
                }
            }));
            sw.Stop();
            var cpuUsed = Process.GetCurrentProcess().TotalProcessorTime - cpuBefore;
            var requestCount = await Scalar(BatchRequests) - requestsBefore;
            var rows = await Scalar($"SELECT COUNT(*) FROM {table}");
            var correlated = await Scalar($"SELECT COUNT(*) FROM {table} j JOIN {table}_tags t ON t.ordering_id = j.ordering AND t.persistence_id = j.persistence_id AND t.sequence_nr = j.sequence_number");
            if (rows != events || correlated != events * s.Tags)
                throw new Exception($"{s.Name} {v}: {rows} rows, {correlated} tags; expected {events} and {events * s.Tags}");
            if (round == 0)
                continue;
            if (!elapsed.TryGetValue((s.Name, v), out var list))
                (elapsed[(s.Name, v)], cpu[(s.Name, v)]) = (list = [], []);
            if (!requests.TryGetValue((s.Name, v), out var requestList))
                requests[(s.Name, v)] = requestList = [];
            requestList.Add(requestCount);
            list.Add(sw.Elapsed.TotalMilliseconds * 1000 / events);
            cpu[(s.Name, v)].Add(cpuUsed.TotalMilliseconds * 1000 / events);
        }
    }

    Console.WriteLine($"\n### {s.Name} (microseconds per event, median of {rounds}; change is the median round-by-round difference)");
    foreach (var m in modes)
    {
        var baseline = elapsed[(s.Name, (m, "literals"))];
        foreach (var t in tagStyles)
        {
            var r = elapsed[(s.Name, (m, t))];
            Console.WriteLine($"{m,-14} {t,-11} {Median(r),8:F1} ({r.Min():F1}-{r.Max():F1})  vs literals {Change(baseline, r)}  vs parameters {Change(elapsed[(s.Name, (m, "parameters"))], r)}  client cpu {Median(cpu[(s.Name, (m, t))]):F1}  requests {Median(requests[(s.Name, (m, t))]):F0}");
            if (only != "")
                Console.WriteLine($"    by round (time/requests): {string.Join(" ", r.Zip(requests[(s.Name, (m, t))], (x, y) => $"{x:F0}/{y:F0}"))}");
        }
    }
}

Console.WriteLine("\n### Tag insert statements in the plan cache: plans, executions, execution CPU ms");
foreach (var v in variants)
{
    var like = $"INSERT INTO%{daos[v].Table}_tags%";
    var filter = $"FROM sys.dm_exec_query_stats q CROSS APPLY sys.dm_exec_sql_text(q.sql_handle) t WHERE t.text LIKE '%{like.Replace("_", "[_]")}' AND t.text NOT LIKE '%dm_exec%'";
    Console.WriteLine($"{v.Mode,-14} {v.Tags,-11} {await Scalar($"SELECT COUNT(*) {filter}")} / {await Scalar($"SELECT ISNULL(SUM(q.execution_count), 0) {filter}")} / {await Scalar($"SELECT ISNULL(SUM(q.total_worker_time) / 1000, 0) {filter}")}");
}

await sys.Terminate();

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

async Task<long> Scalar(string sql)
{
    await using var connection = new SqlConnection(cs);
    await connection.OpenAsync();
    await using var command = new SqlCommand(sql, connection) { CommandTimeout = 120 };
    return Convert.ToInt64(await command.ExecuteScalarAsync());
}
