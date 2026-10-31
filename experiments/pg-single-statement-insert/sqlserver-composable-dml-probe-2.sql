-- Composable DML limits (part 2).
SET NOCOUNT ON;
DROP TABLE IF EXISTS tags; DROP TABLE IF EXISTS journal;
CREATE TABLE journal (ordering bigint IDENTITY PRIMARY KEY, pid nvarchar(255) NOT NULL, seq bigint NOT NULL, msg varbinary(max), CONSTRAINT uq UNIQUE (pid, seq));
CREATE TABLE tags (ordering_id bigint NOT NULL, tag nvarchar(64) NOT NULL, pid nvarchar(255) NOT NULL, seq bigint NOT NULL, PRIMARY KEY (ordering_id, tag));
GO
PRINT '--- I: SELECT (not INSERT) over nested DML';
GO
SELECT x.ordering FROM (INSERT INTO journal (pid, seq, msg) OUTPUT inserted.ordering SELECT N'p', 1, 0x01) x;
GO
PRINT '--- J: scalar subquery in wrapper select list';
GO
INSERT INTO tags (ordering_id, tag, pid, seq)
SELECT x.ordering, (SELECT N'a'), x.pid, x.seq
FROM (INSERT INTO journal (pid, seq, msg) OUTPUT inserted.ordering, inserted.pid, inserted.seq SELECT N'p', 2, 0x01) x;
GO
PRINT '--- K: TOP in wrapper';
GO
INSERT INTO tags (ordering_id, tag, pid, seq)
SELECT TOP (1) x.ordering, N'a', x.pid, x.seq
FROM (INSERT INTO journal (pid, seq, msg) OUTPUT inserted.ordering, inserted.pid, inserted.seq SELECT N'p', 3, 0x01) x;
GO
PRINT '--- L: GROUP BY in wrapper';
GO
INSERT INTO tags (ordering_id, tag, pid, seq)
SELECT MIN(x.ordering), N'g', x.pid, MIN(x.seq)
FROM (INSERT INTO journal (pid, seq, msg) OUTPUT inserted.ordering, inserted.pid, inserted.seq SELECT N'p', 4, 0x01) x GROUP BY x.pid;
GO
PRINT '--- M: nested composable DML two levels';
GO
INSERT INTO tags (ordering_id, tag, pid, seq)
SELECT y.ordering_id, N'n', y.pid, y.seq FROM (
  INSERT INTO tags (ordering_id, tag, pid, seq) OUTPUT inserted.ordering_id, inserted.pid, inserted.seq
  SELECT x.ordering, N'm', x.pid, x.seq
  FROM (INSERT INTO journal (pid, seq, msg) OUTPUT inserted.ordering, inserted.pid, inserted.seq SELECT N'p', 5, 0x01) x) y;
GO
PRINT '--- N: UNION ALL of the nested output (one row per tag)';
GO
INSERT INTO tags (ordering_id, tag, pid, seq)
SELECT x.ordering, N'a', x.pid, x.seq FROM (INSERT INTO journal (pid, seq, msg) OUTPUT inserted.ordering, inserted.pid, inserted.seq SELECT N'p', 6, 0x01) x
UNION ALL SELECT 0, N'b', N'p', 6;
GO
PRINT '--- O: trigger on outer target';
GO
CREATE TRIGGER trg_tags ON tags AFTER INSERT AS BEGIN SET NOCOUNT ON; END;
GO
INSERT INTO tags (ordering_id, tag, pid, seq)
SELECT x.ordering, N'a', x.pid, x.seq
FROM (INSERT INTO journal (pid, seq, msg) OUTPUT inserted.ordering, inserted.pid, inserted.seq SELECT N'p', 7, 0x01) x;
GO
PRINT '--- P: trigger on outer target, table-variable batch';
GO
DECLARE @ins TABLE (ordering bigint, pid nvarchar(255), seq bigint);
INSERT INTO journal (pid, seq, msg) OUTPUT inserted.ordering, inserted.pid, inserted.seq INTO @ins SELECT N'p', 8, 0x01;
INSERT INTO tags (ordering_id, tag, pid, seq) SELECT ordering, N'a', pid, seq FROM @ins;
SELECT COUNT(*) AS tag_rows FROM tags;
GO
DROP TRIGGER trg_tags;
GO
PRINT '--- Q: trigger on journal (inner DML target), composable';
GO
CREATE TRIGGER trg_j ON journal AFTER INSERT AS BEGIN SET NOCOUNT ON; END;
GO
INSERT INTO tags (ordering_id, tag, pid, seq)
SELECT x.ordering, N'q', x.pid, x.seq
FROM (INSERT INTO journal (pid, seq, msg) OUTPUT inserted.ordering, inserted.pid, inserted.seq SELECT N'p', 9, 0x01) x;
SELECT COUNT(*) AS tag_rows FROM tags;
GO
