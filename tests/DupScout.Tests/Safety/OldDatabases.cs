using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace DupScout.Tests.Safety;

/// <summary>
/// The database layouts earlier DupScout versions left on disk, written down independently of the production code (copied from the tags: v1.0 = Schema1, v2.0 adds the reference-search tables,
/// v3.0 adds scans.report, v3.1/4.0 add albums, v5.0 adds pair_verdicts and, lazily, the people tables). Every table gets rows so a migration that loses or rewrites one is noticed.
/// </summary>
public static class OldDatabases
{
    public const string S1 = @"
CREATE TABLE scans(
  id INTEGER PRIMARY KEY, started_utc INTEGER NOT NULL, finished_utc INTEGER, status TEXT NOT NULL,
  roots TEXT NOT NULL, options TEXT NOT NULL, files_indexed INTEGER DEFAULT 0, bytes_indexed INTEGER DEFAULT 0,
  exact_groups INTEGER DEFAULT 0, similar_groups INTEGER DEFAULT 0, reclaimable INTEGER DEFAULT 0, errors INTEGER DEFAULT 0);
CREATE TABLE files(
  id INTEGER PRIMARY KEY, path TEXT NOT NULL COLLATE NOCASE UNIQUE, size INTEGER NOT NULL, ext TEXT NOT NULL,
  ctime INTEGER, mtime INTEGER, attrs INTEGER, category INTEGER NOT NULL, vol INTEGER, fidx INTEGER,
  quick TEXT, sha256 TEXT, width INTEGER, height INTEGER, dur_ms INTEGER, format TEXT, info TEXT, last_scan INTEGER);
CREATE INDEX files_size ON files(size);
CREATE INDEX files_sha ON files(sha256);
CREATE INDEX files_last_scan ON files(last_scan);
CREATE TABLE features(
  file_id INTEGER NOT NULL REFERENCES files(id) ON DELETE CASCADE, kind TEXT NOT NULL, version INTEGER NOT NULL,
  size INTEGER NOT NULL, mtime INTEGER NOT NULL, quick TEXT, data BLOB NOT NULL, PRIMARY KEY(file_id, kind)) WITHOUT ROWID;
CREATE TABLE groups(
  id INTEGER PRIMARY KEY, scan_id INTEGER NOT NULL REFERENCES scans(id) ON DELETE CASCADE, kind INTEGER NOT NULL,
  category INTEGER NOT NULL, summary TEXT NOT NULL, needs_review INTEGER NOT NULL, reclaimable INTEGER NOT NULL,
  member_count INTEGER NOT NULL, sort_name TEXT, max_size INTEGER NOT NULL DEFAULT 0, best_score REAL);
CREATE INDEX groups_scan ON groups(scan_id, kind);
CREATE TABLE group_members(
  group_id INTEGER NOT NULL REFERENCES groups(id) ON DELETE CASCADE,
  file_id INTEGER NOT NULL REFERENCES files(id) ON DELETE CASCADE,
  score REAL, relation TEXT, method TEXT, keeper INTEGER NOT NULL DEFAULT 0, reason TEXT,
  PRIMARY KEY(group_id, file_id)) WITHOUT ROWID;
CREATE INDEX group_members_file ON group_members(file_id);
CREATE TABLE quarantine_ops(
  id INTEGER PRIMARY KEY, created_utc INTEGER NOT NULL, kind TEXT NOT NULL, label TEXT, state TEXT NOT NULL,
  root TEXT NOT NULL, manifest_path TEXT, related_op INTEGER);
CREATE TABLE quarantine_items(
  id INTEGER PRIMARY KEY, op_id INTEGER NOT NULL REFERENCES quarantine_ops(id) ON DELETE CASCADE,
  original_path TEXT NOT NULL, quarantine_path TEXT NOT NULL, sha256 TEXT, size INTEGER, mtime INTEGER,
  state TEXT NOT NULL, error TEXT, restored_path TEXT, group_kind TEXT);
CREATE INDEX quarantine_items_op ON quarantine_items(op_id);
";

    public const string S2 = @"
CREATE TABLE ref_searches(
  id INTEGER PRIMARY KEY, created_utc INTEGER NOT NULL, finished_utc INTEGER, status TEXT NOT NULL,
  ref_path TEXT NOT NULL, ref_size INTEGER, ref_sha256 TEXT, category INTEGER NOT NULL,
  roots TEXT NOT NULL, options TEXT NOT NULL, stats TEXT, warnings TEXT, match_count INTEGER NOT NULL DEFAULT 0);
CREATE TABLE ref_matches(
  search_id INTEGER NOT NULL REFERENCES ref_searches(id) ON DELETE CASCADE,
  file_id INTEGER NOT NULL REFERENCES files(id) ON DELETE CASCADE,
  class INTEGER NOT NULL, relation TEXT, method TEXT, score REAL, score_note TEXT, status TEXT,
  PRIMARY KEY(search_id, file_id)) WITHOUT ROWID;
CREATE INDEX ref_matches_file ON ref_matches(file_id);
";

    public const string S3 = "ALTER TABLE scans ADD COLUMN report TEXT;";

    public const string S4 = @"
CREATE TABLE collections(
  id INTEGER PRIMARY KEY, name TEXT NOT NULL COLLATE NOCASE, kind TEXT NOT NULL CHECK(kind IN ('album','person')), created INTEGER NOT NULL, UNIQUE(kind, name));
CREATE TABLE collection_items(
  collection_id INTEGER NOT NULL REFERENCES collections(id) ON DELETE CASCADE, path TEXT NOT NULL COLLATE NOCASE, added INTEGER NOT NULL,
  PRIMARY KEY(collection_id, path)) WITHOUT ROWID;
CREATE INDEX collection_items_path ON collection_items(path);
";

    public const string S5 = @"
CREATE TABLE pair_verdicts(
  kind TEXT NOT NULL, a INTEGER NOT NULL REFERENCES files(id) ON DELETE CASCADE, b INTEGER NOT NULL REFERENCES files(id) ON DELETE CASCADE,
  engine INTEGER NOT NULL, a_size INTEGER NOT NULL, a_mtime INTEGER NOT NULL, a_quick TEXT, b_size INTEGER NOT NULL, b_mtime INTEGER NOT NULL, b_quick TEXT,
  seen INTEGER NOT NULL, payload BLOB NOT NULL, PRIMARY KEY(a, b, kind)) WITHOUT ROWID;
CREATE INDEX pair_verdicts_b ON pair_verdicts(b);
";

    /// <summary>The people tables exactly as 5.0.0 created them (lazily, in a database already at user_version 5): no content-signature columns.</summary>
    public const string People50 = @"
CREATE TABLE people(id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT, created INTEGER NOT NULL, hidden INTEGER NOT NULL DEFAULT 0);
CREATE TABLE face_links(path TEXT NOT NULL COLLATE NOCASE, face_idx INTEGER NOT NULL, cx REAL NOT NULL, cy REAL NOT NULL, person_id INTEGER, source INTEGER NOT NULL, conf REAL, PRIMARY KEY(path, face_idx)) WITHOUT ROWID;
CREATE INDEX face_links_person ON face_links(person_id);
CREATE TABLE face_rejects(path TEXT NOT NULL COLLATE NOCASE, face_idx INTEGER NOT NULL, cx REAL NOT NULL DEFAULT 0, cy REAL NOT NULL DEFAULT 0, person_id INTEGER NOT NULL, PRIMARY KEY(path, face_idx, person_id)) WITHOUT ROWID;
";

    /// <summary>A development build of 5.0 (before release) stored rejections without the face centre.</summary>
    public const string People50Dev = @"
CREATE TABLE people(id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT, created INTEGER NOT NULL, hidden INTEGER NOT NULL DEFAULT 0);
CREATE TABLE face_links(path TEXT NOT NULL COLLATE NOCASE, face_idx INTEGER NOT NULL, cx REAL NOT NULL, cy REAL NOT NULL, person_id INTEGER, source INTEGER NOT NULL, conf REAL, PRIMARY KEY(path, face_idx)) WITHOUT ROWID;
CREATE INDEX face_links_person ON face_links(person_id);
CREATE TABLE face_rejects(path TEXT NOT NULL COLLATE NOCASE, face_idx INTEGER NOT NULL, person_id INTEGER NOT NULL, PRIMARY KEY(path, face_idx, person_id)) WITHOUT ROWID;
";

    static void X(SqliteConnection c, string sql) { using var cmd = c.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }

    public enum PeopleLayout { None, Release50, Dev50 }

    /// <summary>Creates a database exactly as the given DupScout generation left it (user_version <paramref name="version"/>), with rows in every table.</summary>
    public static void Create(string path, int version, PeopleLayout people = PeopleLayout.None)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var c = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            c.Open();
            X(c, "PRAGMA journal_mode=WAL;");
            X(c, S1); if (version >= 2) X(c, S2); if (version >= 3) X(c, S3); if (version >= 4) X(c, S4); if (version >= 5) X(c, S5);
            X(c, @"INSERT INTO scans(id,started_utc,finished_utc,status,roots,options,files_indexed,bytes_indexed,exact_groups,similar_groups,reclaimable,errors) VALUES(1,100,200,'Completed','C:\lib','{""x"":1}',3,400,1,0,100,0),(2,300,NULL,'Running','C:\lib2','{}',0,0,0,0,0,0);");
            if (version >= 3) X(c, @"UPDATE scans SET report='{""skipped"":2}' WHERE id=1;");
            X(c, @"INSERT INTO files(id,path,size,ext,ctime,mtime,attrs,category,vol,fidx,quick,sha256,width,height,format,info,last_scan) VALUES
(1,'C:\lib\a.jpg',100,'.jpg',1,5,32,1,7,11,'q1',NULL,10,20,'JPEG','i',1),(2,'C:\lib\b.jpg',100,'.jpg',1,5,32,1,7,12,'q1','s2',10,20,'JPEG',NULL,1),(3,'C:\lib\c.jpg',200,'.jpg',2,6,32,1,7,13,'q3',NULL,30,40,'JPEG',NULL,1);");
            X(c, @"INSERT INTO features(file_id,kind,version,size,mtime,quick,data) VALUES(1,'image',3,100,5,'q1',x'0102030405'),(3,'photo-people',1,200,6,'q3',x'F0AABBCCDD');");
            X(c, @"INSERT INTO groups(id,scan_id,kind,category,summary,needs_review,reclaimable,member_count,sort_name,max_size,best_score) VALUES(1,1,0,1,'2 identical',0,100,2,'a.jpg',100,1.0);
INSERT INTO group_members(group_id,file_id,score,relation,method,keeper,reason) VALUES(1,1,1.0,'identical','sha256',1,'oldest'),(1,2,1.0,'identical','sha256',0,NULL);");
            X(c, @"INSERT INTO quarantine_ops(id,created_utc,kind,label,state,root,manifest_path,related_op) VALUES(1,500,'move','Exact duplicates','Completed','C:\review','C:\review\_manifests\1.json',NULL),(2,600,'restore','Restore of 1','Completed','C:\review',NULL,1);
INSERT INTO quarantine_items(id,op_id,original_path,quarantine_path,sha256,size,mtime,state,error,restored_path,group_kind) VALUES
(1,1,'C:\lib\x.jpg','C:\review\20260101-000000\ExactDuplicates\0001_x.jpg','abc',100,5,'Moved',NULL,NULL,'ExactDuplicates'),
(2,1,'C:\lib\y.jpg','C:\review\20260101-000000\ExactDuplicates\0002_y.jpg','def',100,5,'Restored',NULL,'C:\lib\y.jpg','ExactDuplicates'),
(3,1,'C:\lib\z.jpg','C:\review\20260101-000000\ExactDuplicates\0003_z.jpg',NULL,100,5,'Failed','access denied',NULL,'ExactDuplicates');");
            if (version >= 2) X(c, @"INSERT INTO ref_searches(id,created_utc,finished_utc,status,ref_path,ref_size,ref_sha256,category,roots,options,stats,warnings,match_count) VALUES(1,700,800,'Completed','C:\ref.jpg',100,'abc',1,'C:\lib','{}','{}',NULL,1);
INSERT INTO ref_matches(search_id,file_id,class,relation,method,score,score_note,status) VALUES(1,2,0,'identical','sha256',1.0,NULL,'new');");
            if (version >= 4) X(c, @"INSERT INTO collections(id,name,kind,created) VALUES(1,'Trip','album',1),(2,'Mum','person',2);
INSERT INTO collection_items(collection_id,path,added) VALUES(1,'C:\lib\a.jpg',3),(2,'C:\lib\b.jpg',4);");
            if (version >= 5) X(c, @"INSERT INTO pair_verdicts(kind,a,b,engine,a_size,a_mtime,a_quick,b_size,b_mtime,b_quick,seen,payload) VALUES('image',1,2,3,100,5,'q1',100,5,'q1',900,x'0A0B0C');");
            if (people != PeopleLayout.None)
            {
                X(c, people == PeopleLayout.Release50 ? People50 : People50Dev);
                X(c, @"INSERT INTO people(id,name,created,hidden) VALUES(1,'Anna',1,0),(2,NULL,2,1),(3,'Bob',3,0),(4,NULL,4,0);
INSERT INTO face_links(path,face_idx,cx,cy,person_id,source,conf) VALUES('C:\lib\a.jpg',0,.5,.5,1,0,.9),('C:\lib\b.jpg',0,.5,.5,3,1,NULL),('C:\lib\c.jpg',0,.2,.2,NULL,2,NULL),('C:\lib\c.jpg',1,.7,.7,4,0,.8);");
                X(c, people == PeopleLayout.Release50
                    ? @"INSERT INTO face_rejects(path,face_idx,cx,cy,person_id) VALUES('C:\lib\b.jpg',1,.2,.2,1);"
                    : @"INSERT INTO face_rejects(path,face_idx,person_id) VALUES('C:\lib\b.jpg',1,1);");
            }
            X(c, $"PRAGMA user_version={version};");
        }
        SqliteConnection.ClearAllPools();
    }

    public sealed record TableDump(string[] Columns, List<string> Rows);

    /// <summary>Every table with its rows rendered as text (sorted), so before and after can be compared exactly. <paramref name="only"/> restricts the columns to those the old layout had.</summary>
    public static Dictionary<string, TableDump> Dump(string path, Dictionary<string, TableDump>? only = null)
    {
        var result = new Dictionary<string, TableDump>(StringComparer.OrdinalIgnoreCase);
        using var c = new SqliteConnection($"Data Source={path};Pooling=False"); c.Open();
        var tables = new List<string>();
        using (var cmd = c.CreateCommand()) { cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name"; using var r = cmd.ExecuteReader(); while (r.Read()) tables.Add(r.GetString(0)); }
        foreach (var t in tables)
        {
            if (only != null && !only.ContainsKey(t)) continue;
            string[] cols;
            if (only != null) cols = only[t].Columns;
            else { var l = new List<string>(); using var cmd = c.CreateCommand(); cmd.CommandText = $"PRAGMA table_info({t})"; using var r = cmd.ExecuteReader(); while (r.Read()) l.Add(r.GetString(1)); cols = l.ToArray(); }
            var rows = new List<string>();
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = $"SELECT {string.Join(",", cols)} FROM {t}";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var sb = new StringBuilder();
                    for (int i = 0; i < r.FieldCount; i++)
                    {
                        if (i > 0) sb.Append('|');
                        object v = r.GetValue(i);
                        sb.Append(v switch { DBNull => "NULL", byte[] b => "x" + Convert.ToHexString(b), double d => d.ToString("R", System.Globalization.CultureInfo.InvariantCulture), _ => v.ToString() });
                    }
                    rows.Add(sb.ToString());
                }
            }
            rows.Sort(StringComparer.Ordinal);
            result[t] = new TableDump(cols, rows);
        }
        return result;
    }

    public static long UserVersion(string path)
    {
        using var c = new SqliteConnection($"Data Source={path};Pooling=False"); c.Open();
        using var cmd = c.CreateCommand(); cmd.CommandText = "PRAGMA user_version"; return Convert.ToInt64(cmd.ExecuteScalar());
    }

    public static string IntegrityCheck(string path)
    {
        using var c = new SqliteConnection($"Data Source={path};Pooling=False"); c.Open();
        using var cmd = c.CreateCommand(); cmd.CommandText = "PRAGMA integrity_check"; return (string)cmd.ExecuteScalar()!;
    }

    public static int ForeignKeyViolations(string path)
    {
        using var c = new SqliteConnection($"Data Source={path};Pooling=False"); c.Open();
        using var cmd = c.CreateCommand(); cmd.CommandText = "PRAGMA foreign_key_check"; using var r = cmd.ExecuteReader(); int n = 0; while (r.Read()) n++; return n;
    }

    public static string Sha(string path)
    {
        using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(s));
    }

    /// <summary>Copies a database with its -wal / -shm (read with shared access: the source may be open elsewhere). The original is never opened.</summary>
    public static string CopyFixture(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var name in new[] { "dupscout.db", "dupscout.db-wal", "dupscout.db-shm" })
        {
            var src = Path.Combine(sourceDir, name); if (!File.Exists(src)) continue;
            using var i = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var o = new FileStream(Path.Combine(destDir, name), FileMode.Create, FileAccess.Write);
            i.CopyTo(o);
        }
        return Path.Combine(destDir, "dupscout.db");
    }
}
