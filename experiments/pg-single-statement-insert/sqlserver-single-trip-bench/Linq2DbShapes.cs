using System.Text;
using LinqToDB;
using LinqToDB.Async;
using LinqToDB.Data;
using LinqToDB.DataProvider.SqlServer;
using LinqToDB.Mapping;

// The same insert shapes through linq2db: LINQ where it can express them, DataConnection.ExecuteAsync for one batch.
static class Linq2DbShapes
{
    [Table]
    public sealed class Journal
    {
        [Column("ordering"), PrimaryKey, Identity] public long Ordering { get; set; }
        [Column("created")] public long Created { get; set; }
        [Column("persistence_id", Length = 255), NotNull] public string PersistenceId { get; set; }
        [Column("sequence_number")] public long SequenceNumber { get; set; }
        [Column("deleted")] public bool Deleted { get; set; }
        [Column("message"), NotNull] public byte[] Message { get; set; }
        [Column("manifest", Length = 500), NotNull] public string Manifest { get; set; }
        [Column("identifier")] public int? Identifier { get; set; }
        [Column("writer_uuid", Length = 128)] public string WriterUuid { get; set; }
    }

    [Table]
    public sealed class Tag
    {
        [Column("ordering_id")] public long OrderingId { get; set; }
        [Column("tag", Length = 64), NotNull] public string TagValue { get; set; }
        [Column("persistence_id", Length = 255), NotNull] public string PersistenceId { get; set; }
        [Column("sequence_nr")] public long SequenceNumber { get; set; }
    }

    public sealed class JournalIns
    {
        public long Created { get; set; }
        public string PersistenceId { get; set; }
        public long SequenceNumber { get; set; }
        public byte[] Message { get; set; }
        public string Manifest { get; set; }
        public int? Identifier { get; set; }
        public string WriterUuid { get; set; }
    }

    public sealed class TagJson
    {
        public long O { get; set; }
        public string P { get; set; }
        public long S { get; set; }
        public string T { get; set; }
    }

    public static DataOptions Options(string cs)
        => new DataOptions().UseSqlServer(cs, SqlServerVersion.v2022, SqlServerProvider.MicrosoftDataSqlClient);

    private static List<JournalIns> Rows(string pid, long first, int count)
        => Enumerable.Range(0, count).Select(i => new JournalIns
        {
            Created = DateTime.UtcNow.Ticks, PersistenceId = pid, SequenceNumber = first + i,
            Message = new byte[100], Manifest = "", Identifier = 1, WriterUuid = "writer",
        }).ToList();

    private static readonly System.Linq.Expressions.Expression<Func<JournalIns, Journal>> Setter = r => new Journal
    {
        Created = r.Created, PersistenceId = r.PersistenceId, SequenceNumber = r.SequenceNumber, Deleted = false,
        Message = r.Message, Manifest = r.Manifest, Identifier = r.Identifier, WriterUuid = r.WriterUuid,
    };

    public static async Task Write(DataConnection db, string v, string t, string pid, long first, int count, string[] tags)
    {
        await using var tx = await db.BeginTransactionAsync();
        Shared.Mark("transaction begun");
        var rows = Rows(pid, first, count);
        var journal = db.GetTable<Journal>().TableName(t);
        var tagTable = db.GetTable<Tag>().TableName(t + "_tags");
        switch (v)
        {
            case "l2-output-json":
            {
                var inserted = new List<(long, string, long)>(count);
                await foreach (var j in rows.AsQueryable(db, static b => b.Parameterize())
                                   .InsertWithOutputAsync(journal, Setter, j => new { j.Ordering, j.PersistenceId, j.SequenceNumber }))
                {
                    if (inserted.Count == 0) Shared.Mark("first OUTPUT row read");
                    inserted.Add((j.Ordering, j.PersistenceId, j.SequenceNumber));
                }
                Shared.Mark("journal insert done");
                var p = new DataParameter("tags", Shared.TagsJson(inserted, tags), DataType.NVarChar);
                await db.FromSql<TagJson>($"SELECT * FROM OPENJSON({p}) WITH (O bigint '$.o', P nvarchar(4000) '$.p', S bigint '$.s', T nvarchar(4000) '$.t')")
                    .InsertAsync(tagTable, x => new Tag { OrderingId = x.O, PersistenceId = x.P, SequenceNumber = x.S, TagValue = x.T });
                break;
            }
            case "l2-join-back":
            {
                await rows.AsQueryable(db, static b => b.Parameterize()).InsertAsync(journal, Setter);
                var p = new DataParameter("tags", Shared.TagsJson(rows.Select(r => (0L, r.PersistenceId, r.SequenceNumber)), tags), DataType.NVarChar);
                await (from g in db.FromSql<TagJson>($"SELECT * FROM OPENJSON({p}) WITH (P nvarchar(255) '$.p', S bigint '$.s', T nvarchar(4000) '$.t')")
                       join j in journal on new { g.P, g.S } equals new { P = j.PersistenceId, S = j.SequenceNumber }
                       select new { j.Ordering, g.P, g.S, g.T })
                    .InsertAsync(tagTable, x => new Tag { OrderingId = x.Ordering, PersistenceId = x.P, SequenceNumber = x.S, TagValue = x.T });
                break;
            }
            case "l2-execute-join-back":
            {
                var sql = new StringBuilder("SET NOCOUNT ON;\nINSERT INTO ").Append(t)
                    .Append(" (created, persistence_id, sequence_number, deleted, message, manifest, identifier, writer_uuid) VALUES ");
                var parameters = new List<DataParameter>(count * 7 + 1);
                for (var i = 0; i < count; i++)
                {
                    var r = rows[i];
                    if (i > 0) sql.Append(',');
                    sql.Append($"(@c{i}, @p{i}, @s{i}, 0, @m{i}, @f{i}, @d{i}, @w{i})");
                    parameters.Add(new DataParameter($"c{i}", r.Created, DataType.Int64));
                    parameters.Add(new DataParameter($"p{i}", r.PersistenceId, DataType.NVarChar) { Size = 255 });
                    parameters.Add(new DataParameter($"s{i}", r.SequenceNumber, DataType.Int64));
                    parameters.Add(new DataParameter($"m{i}", r.Message, DataType.VarBinary) { Size = -1 });
                    parameters.Add(new DataParameter($"f{i}", r.Manifest, DataType.NVarChar) { Size = 500 });
                    parameters.Add(new DataParameter($"d{i}", r.Identifier, DataType.Int32));
                    parameters.Add(new DataParameter($"w{i}", r.WriterUuid, DataType.NVarChar) { Size = 128 });
                }
                sql.Append(";\nINSERT INTO ").Append(t).Append("_tags (ordering_id, persistence_id, sequence_nr, tag)\n")
                    .Append("SELECT j.ordering, g.p, g.s, g.t FROM OPENJSON(@tags) WITH (p nvarchar(255), s bigint, t nvarchar(4000)) g\n")
                    .Append("JOIN ").Append(t).Append(" j ON j.persistence_id = g.p AND j.sequence_number = g.s;");
                parameters.Add(new DataParameter("tags", Shared.TagsJson(rows.Select(r => (0L, r.PersistenceId, r.SequenceNumber)), tags), DataType.NVarChar) { Size = -1 });
                await db.ExecuteAsync(sql.ToString(), parameters.ToArray());
                break;
            }
            case "l2-execute-join-back-json":
            {
                var sql = $"""
                    SET NOCOUNT ON;
                    INSERT INTO {t} ({Shared.RowColumns}) SELECT {Shared.RowValues} FROM {Shared.RowSource};
                    INSERT INTO {t}_tags (ordering_id, persistence_id, sequence_nr, tag)
                    SELECT j.ordering, r.p, r.s, g.value FROM {Shared.RowSource} r
                    JOIN {t} j ON j.persistence_id = r.p AND j.sequence_number = r.s
                    CROSS APPLY OPENJSON(r.t) g;
                    """;
                await db.ExecuteAsync(sql, new DataParameter("rows", Shared.RowsJson(pid, first, count, tags, true), DataType.NVarChar) { Size = -1 });
                break;
            }
            default:
                throw new ArgumentException(v);
        }

        await tx.CommitAsync();
    }
}
