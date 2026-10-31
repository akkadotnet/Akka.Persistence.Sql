-- Composable DML limits (part 1). Run with sqlcmd against a scratch database; each GO batch is one probe.
SET NOCOUNT ON;
DROP TABLE IF EXISTS tags; DROP TABLE IF EXISTS journal;
CREATE TABLE journal (ordering bigint IDENTITY PRIMARY KEY, pid nvarchar(255) NOT NULL, seq bigint NOT NULL, msg varbinary(max), CONSTRAINT uq UNIQUE (pid, seq));
CREATE TABLE tags (ordering_id bigint NOT NULL, tag nvarchar(64) NOT NULL, pid nvarchar(255) NOT NULL, seq bigint NOT NULL, PRIMARY KEY (ordering_id, tag));
GO
PRINT '--- A: composable INSERT, plain wrapper (1 tag per row)';
INSERT INTO tags (ordering_id, tag, pid, seq)
SELECT x.ordering, N'all', x.pid, x.seq
FROM (INSERT INTO journal (pid, seq, msg) OUTPUT inserted.ordering, inserted.pid, inserted.seq
      SELECT v.pid, v.seq, 0x01 FROM (VALUES (N'p', 1), (N'p', 2)) v(pid, seq)) x;
SELECT COUNT(*) AS tag_rows FROM tags;
GO
PRINT '--- B: wrapper joined to a tag list';
INSERT INTO tags (ordering_id, tag, pid, seq)
SELECT x.ordering, t.tag, x.pid, x.seq
FROM (INSERT INTO journal (pid, seq, msg) OUTPUT inserted.ordering, inserted.pid, inserted.seq
      SELECT v.pid, v.seq, 0x01 FROM (VALUES (N'p', 3), (N'p', 4)) v(pid, seq)) x
JOIN (VALUES (N'p', 3, N'a'), (N'p', 3, N'b'), (N'p', 4, N'a')) t(pid, seq, tag) ON t.pid = x.pid AND t.seq = x.seq;
GO
PRINT '--- C: wrapper CROSS APPLY OPENJSON on a carried column (MERGE OUTPUT source column)';
INSERT INTO tags (ordering_id, tag, pid, seq)
SELECT x.ordering, j.value, x.pid, x.seq
FROM (MERGE INTO journal AS tgt USING (VALUES (N'p', 5, N'["a","b"]'), (N'p', 6, N'["a"]')) s(pid, seq, tags) ON 1 = 0
      WHEN NOT MATCHED THEN INSERT (pid, seq, msg) VALUES (s.pid, s.seq, 0x01)
      OUTPUT inserted.ordering, inserted.pid, inserted.seq, s.tags) x(ordering, pid, seq, tags)
CROSS APPLY OPENJSON(x.tags) j;
GO
PRINT '--- D: wrapper with WHERE (allowed per docs?)';
INSERT INTO tags (ordering_id, tag, pid, seq)
SELECT x.ordering, N'w', x.pid, x.seq
FROM (INSERT INTO journal (pid, seq, msg) OUTPUT inserted.ordering, inserted.pid, inserted.seq
      SELECT v.pid, v.seq, 0x01 FROM (VALUES (N'p', 7), (N'p', 8)) v(pid, seq)) x WHERE x.seq = 7;
SELECT COUNT(*) AS journal_rows FROM journal; SELECT COUNT(*) AS tag_rows FROM tags;
GO
PRINT '--- E: one batch, OUTPUT INTO table variable, then join tags from OPENJSON';
DECLARE @ins TABLE (ordering bigint, pid nvarchar(255), seq bigint);
INSERT INTO journal (pid, seq, msg) OUTPUT inserted.ordering, inserted.pid, inserted.seq INTO @ins
SELECT v.pid, v.seq, 0x01 FROM (VALUES (N'p', 9), (N'p', 10)) v(pid, seq);
INSERT INTO tags (ordering_id, tag, pid, seq)
SELECT i.ordering, t.tag, i.pid, i.seq FROM @ins i
JOIN OPENJSON(N'[{"p":"p","s":9,"t":"a"},{"p":"p","s":9,"t":"b"},{"p":"p","s":10,"t":"a"}]')
     WITH (pid nvarchar(255) '$.p', seq bigint '$.s', tag nvarchar(64) '$.t') t ON t.pid = i.pid AND t.seq = i.seq;
SELECT COUNT(*) AS tag_rows FROM tags;
GO
PRINT '--- F: composable INSERT when tags has an FK to journal';
ALTER TABLE tags ADD CONSTRAINT fk_tags FOREIGN KEY (ordering_id) REFERENCES journal(ordering);
GO
INSERT INTO tags (ordering_id, tag, pid, seq)
SELECT x.ordering, N'all', x.pid, x.seq
FROM (INSERT INTO journal (pid, seq, msg) OUTPUT inserted.ordering, inserted.pid, inserted.seq
      SELECT v.pid, v.seq, 0x01 FROM (VALUES (N'p', 11)) v(pid, seq)) x;
GO
PRINT '--- G: OUTPUT INTO table variable with FK on tags (batch approach unaffected?)';
DECLARE @ins TABLE (ordering bigint, pid nvarchar(255), seq bigint);
INSERT INTO journal (pid, seq, msg) OUTPUT inserted.ordering, inserted.pid, inserted.seq INTO @ins
SELECT v.pid, v.seq, 0x01 FROM (VALUES (N'p', 12)) v(pid, seq);
INSERT INTO tags (ordering_id, tag, pid, seq) SELECT ordering, N'all', pid, seq FROM @ins;
SELECT COUNT(*) AS tag_rows FROM tags;
GO
PRINT '--- H: OUTPUT INTO tags directly (1:1 only) with FK present';
INSERT INTO journal (pid, seq, msg) OUTPUT inserted.ordering, N'direct', inserted.pid, inserted.seq INTO tags (ordering_id, tag, pid, seq)
SELECT v.pid, v.seq, 0x01 FROM (VALUES (N'p', 13)) v(pid, seq);
GO
