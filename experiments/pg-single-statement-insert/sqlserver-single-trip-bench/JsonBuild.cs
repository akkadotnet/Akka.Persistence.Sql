using System.Buffers;
using System.Data;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;

// Ways to build the JSON tag parameter of tagtable-asqueryable-tags-as-json: client cost, and the server cost of
// sending UTF-8 bytes instead of a UTF-16 string.
static class JsonBuild
{
    private sealed record Tag(long OrderingId, string PersistenceId, long SequenceNumber, string TagValue);

    // What InsertTagsAsJson does today.
    private static string Utf8WriterThenString(List<Tag> tags)
    {
        var buffer = new ArrayBufferWriter<byte>(4096);
        Write(buffer, tags);
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static byte[] Utf8WriterBytes(List<Tag> tags)
    {
        var buffer = new ArrayBufferWriter<byte>(4096);
        Write(buffer, tags);
        return buffer.WrittenSpan.ToArray();
    }

    private static void Write(ArrayBufferWriter<byte> buffer, List<Tag> tags)
    {
        using var json = new Utf8JsonWriter(buffer);
        json.WriteStartArray();
        foreach (var t in tags)
        {
            json.WriteStartObject();
            json.WriteNumber("o", t.OrderingId);
            json.WriteString("p", t.PersistenceId);
            json.WriteNumber("s", t.SequenceNumber);
            json.WriteString("t", t.TagValue);
            json.WriteEndObject();
        }
        json.WriteEndArray();
    }

    // Builds the UTF-16 string directly. Escapes only what JSON requires, so non-ASCII stays as is.
    private static string StringBuilderManual(List<Tag> tags)
    {
        var sb = new StringBuilder(tags.Count * 64);
        sb.Append('[');
        for (var i = 0; i < tags.Count; i++)
        {
            var t = tags[i];
            if (i > 0) sb.Append(',');
            sb.Append("{\"o\":").Append(t.OrderingId).Append(",\"p\":\"");
            Escape(sb, t.PersistenceId);
            sb.Append("\",\"s\":").Append(t.SequenceNumber).Append(",\"t\":\"");
            Escape(sb, t.TagValue);
            sb.Append("\"}");
        }
        return sb.Append(']').ToString();
    }

    private static void Escape(StringBuilder sb, string s)
    {
        var start = 0;
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c != '"' && c != '\\' && c >= ' ') continue;
            sb.Append(s, start, i - start);
            sb.Append(c switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                _ => $"\\u{(int)c:x4}",
            });
            start = i + 1;
        }
        sb.Append(s, start, s.Length - start);
    }

    private static List<Tag> Tags(int rows, int tagsPerRow, string pid = "entity-12345-0")
        => Enumerable.Range(0, rows).SelectMany(r => Enumerable.Range(0, tagsPerRow)
            .Select(t => new Tag(1_000_000 + r, pid, r + 1, t == 0 ? "all-events" : $"tag-{t}-7"))).ToList();

    public static void Run(string cs)
    {
        Console.WriteLine("### Client: building the parameter (median of 15 batches; ns and bytes allocated per call)");
        foreach (var (rows, perRow) in new[] { (100, 2), (100, 4), (1000, 2), (100, 2), (100, 4), (1000, 2) })
        {
            var tags = Tags(rows, perRow);
            Console.WriteLine($"{rows * perRow} tag rows ({Utf8WriterThenString(tags).Length} chars, {Utf8WriterBytes(tags).Length} UTF-8 bytes)");
            Time("  Utf8JsonWriter + GetString (today)", () => Utf8WriterThenString(tags));
            Time("  Utf8JsonWriter, bytes only", () => Utf8WriterBytes(tags));
            Time("  StringBuilder", () => StringBuilderManual(tags));
        }

        Console.WriteLine("\n### Correctness");
        var odd = new List<Tag> { new(1, "p'id\"\\", 1, "tab\tnew\nline \u00e9\u4e2d \ud83d\ude80 ctl\u0001") };
        Console.WriteLine($"  StringBuilder parses back equal: {Equal(StringBuilderManual(odd), odd)}");
        Console.WriteLine($"  Utf8JsonWriter parses back equal: {Equal(Utf8WriterThenString(odd), odd)}");
        var lone = new List<Tag> { new(1, "p", 1, "bad\ud800") };
        try
        {
            using var doc = JsonDocument.Parse(Utf8WriterThenString(lone));
            var back = doc.RootElement[0].GetProperty("t").GetString()!;
            Console.WriteLine($"  Utf8JsonWriter with a lone surrogate: no error, stored as {string.Join(" ", back.Select(c => ((int)c).ToString("X4")))} (sent: 0062 0061 0064 D800)");
        }
        catch (Exception e) { Console.WriteLine($"  Utf8JsonWriter with a lone surrogate: {e.GetType().Name}: {e.Message.Split('.')[0]}"); }

        Console.WriteLine("\n### Server: 400-row tag insert, parameter as nvarchar vs UTF-8 varbinary (median of 400 runs, ms)");
        using var connection = new SqlConnection(cs);
        connection.Open();
        Run(connection, "DROP TABLE IF EXISTS json_param_test; CREATE TABLE json_param_test (ordering_id bigint NOT NULL, tag nvarchar(64) NOT NULL, persistence_id nvarchar(255) NOT NULL, sequence_nr bigint NOT NULL, PRIMARY KEY (ordering_id, tag))");
        const string Columns = "WITH (o bigint, p nvarchar(4000), s bigint, t nvarchar(4000))";
        const string FromString = "INSERT INTO json_param_test (ordering_id, persistence_id, sequence_nr, tag) SELECT o, p, s, t FROM OPENJSON(@j) " + Columns;
        // varbinary -> varchar in a UTF-8 collation keeps the bytes and reads them as UTF-8.
        const string FromUtf8 = "INSERT INTO json_param_test (ordering_id, persistence_id, sequence_nr, tag) SELECT o, p, s, t FROM OPENJSON(CAST(CAST(@j AS varchar(max)) COLLATE Latin1_General_100_BIN2_UTF8 AS nvarchar(max))) " + Columns;
        var utf8Odd = Encoding.UTF8.GetBytes(StringBuilderManual(odd));
        Run(connection, "TRUNCATE TABLE json_param_test");
        Exec(connection, FromUtf8, new SqlParameter("@j", SqlDbType.VarBinary, -1) { Value = utf8Odd });
        using (var check = new SqlCommand("SELECT tag, persistence_id FROM json_param_test", connection))
        using (var r = check.ExecuteReader())
        {
            r.Read();
            Console.WriteLine($"  UTF-8 varbinary keeps non-ASCII text: {r.GetString(0) == odd[0].TagValue && r.GetString(1) == odd[0].PersistenceId}");
        }

        Run(connection, "TRUNCATE TABLE json_param_test");
        Exec(connection, FromString, new SqlParameter("@j", SqlDbType.NVarChar, -1) { Value = StringBuilderManual(lone) });
        using (var check = new SqlCommand("SELECT tag FROM json_param_test", connection))
            Console.WriteLine($"  StringBuilder JSON with a lone surrogate, stored by OPENJSON unchanged: {(string)check.ExecuteScalar() == lone[0].TagValue}");

        var big = Tags(100, 4);
        var asString = StringBuilderManual(big);
        var asBytes = Encoding.UTF8.GetBytes(asString);
        foreach (var round in new[] { 1, 2 })
        {
            Server(connection, $"  nvarchar(max) string, round {round}", FromString, () => new SqlParameter("@j", SqlDbType.NVarChar, -1) { Value = asString });
            Server(connection, $"  UTF-8 varbinary(max), round {round}", FromUtf8, () => new SqlParameter("@j", SqlDbType.VarBinary, -1) { Value = asBytes });
        }
        Run(connection, "DROP TABLE json_param_test");
    }

    private static bool Equal(string json, List<Tag> tags)
    {
        using var doc = JsonDocument.Parse(json);
        var e = doc.RootElement[0];
        return e.GetProperty("p").GetString() == tags[0].PersistenceId && e.GetProperty("t").GetString() == tags[0].TagValue;
    }

    private static void Time(string name, Func<object> build)
    {
        for (var i = 0; i < 20000; i++) build();
        var times = new List<double>();
        long bytes = 0;
        for (var b = 0; b < 15; b++)
        {
            const int n = 500;
            var before = GC.GetAllocatedBytesForCurrentThread();
            var sw = Stopwatch.StartNew();
            for (var i = 0; i < n; i++) build();
            sw.Stop();
            bytes = (GC.GetAllocatedBytesForCurrentThread() - before) / n;
            times.Add(sw.Elapsed.TotalMilliseconds * 1_000_000 / n);
        }
        Console.WriteLine($"{name,-40} {times.Order().ElementAt(7),9:F0} ns  {bytes,8} B");
    }

    private static void Server(SqlConnection connection, string name, string sql, Func<SqlParameter> parameter)
    {
        var times = new List<double>();
        for (var i = 0; i < 430; i++)
        {
            Run(connection, "TRUNCATE TABLE json_param_test");
            var sw = Stopwatch.StartNew();
            Exec(connection, sql, parameter());
            sw.Stop();
            if (i >= 30) times.Add(sw.Elapsed.TotalMilliseconds);
        }
        Console.WriteLine($"{name,-40} {times.Order().ElementAt(200):F3} ms");
    }

    private static void Run(SqlConnection c, string sql)
    {
        using var cmd = new SqlCommand(sql, c);
        cmd.ExecuteNonQuery();
    }

    private static void Exec(SqlConnection c, string sql, SqlParameter p)
    {
        using var cmd = new SqlCommand(sql, c);
        cmd.Parameters.Add(p);
        cmd.ExecuteNonQuery();
    }
}
