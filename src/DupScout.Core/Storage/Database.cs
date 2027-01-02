using System.Text.RegularExpressions;
using DupScout.Core.Infrastructure;
using Microsoft.Data.Sqlite;

namespace DupScout.Core.Storage;

public enum DatabaseProblem { TooNew, Busy, Unreadable, MigrationFailed }

/// <summary>The index database cannot be opened or updated. The message is written for the person who sees it (the start-up dialog shows it as it is); the database file was NOT changed, moved or deleted.</summary>
public sealed class DatabaseOpenException(DatabaseProblem problem, string message, Exception? inner = null) : IOException(message, inner)
{
    public DatabaseProblem Problem { get; } = problem;
}

/// <summary>
/// SQLite database (WAL). Holds the file index, feature cache, scan results and quarantine journal.
/// Corruption policy: a failed integrity check moves the file aside (*.corrupt-yyyyMMddHHmmss) and starts a fresh
/// database; the index is only a cache and quarantine manifests are re-imported from their JSON files on disk.
/// </summary>
public sealed class Database
{
    private const int SchemaVersion = 5;
    private static bool _providerReady;
    private static readonly object ProviderGate = new();

    public string Path { get; }
    public bool RecoveredFromCorruption { get; private set; }
    private readonly ILog _log;
    private readonly int _busyMs;

    /// <param name="busyTimeoutSeconds">How long a statement waits for another connection or window that holds the database (default 15 s). Waiting is never taken for damage.</param>
    public Database(string path, ILog? log = null, int busyTimeoutSeconds = 15)
    {
        Path = path;
        _log = log ?? NullLog.Instance; _busyMs = Math.Max(1, busyTimeoutSeconds) * 1000;
        lock (ProviderGate) { if (!_providerReady) { SQLitePCL.Batteries_V2.Init(); _providerReady = true; } }
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!);
        if (!File.Exists(path)) CreateWithPageSize();
        EnsureHealthy();
    }

    /// <summary>
    /// Page size of a NEW database. A picture's feature blob (867 bytes + 32 per ORB descriptor, 5.5 KB on average) does not fit a 4 KB page: SQLite keeps 489 bytes in the row and
    /// puts the rest in two overflow pages, the second one only 12 % full, so 5.5 KB of data took 8.5 KB on disk. With 2 KB pages the same blob takes 6.2 KB (-26 %; measured, 10,000 pictures:
    /// whole file 91.9 -> 73.7 MB). 1 KB and 512-byte pages are not smaller overall and read / write slower; 8 KB is larger. Reading all blobs took the same time (102 against 103 ms), a point lookup 0.18
    /// instead of 0.13 ms. An existing database keeps the page size it was created with (changing it needs a VACUUM of the whole file).
    /// </summary>
    public const int NewDatabasePageSize = 2048;

    private void CreateWithPageSize()
    {
        try
        {
            using var c = new SqliteConnection($"Data Source={Path};Pooling=False");
            c.Open();
            Exec(c, $"PRAGMA page_size={NewDatabasePageSize}; PRAGMA journal_mode=WAL;");   // the file is created here, with this page size; every later connection finds it in the header
        }
        catch (Exception ex) { _log.Warn("Could not create the database with a custom page size; using the default: " + ex.Message); }
    }

    public SqliteConnection Open()
    {
        var c = new SqliteConnection($"Data Source={Path};Pooling=True;Cache=Default;Default Timeout={_busyMs / 1000}");
        c.Open();
        Exec(c, $"PRAGMA busy_timeout={_busyMs}; PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA foreign_keys=ON; PRAGMA temp_store=MEMORY;");
        return c;
    }

    private void EnsureHealthy()
    {
        if (File.Exists(Path) && !QuickCheckOk())
        {
            SqliteConnection.ClearAllPools();
            var aside = Path + ".corrupt-" + DateTime.Now.ToString("yyyyMMddHHmmss");
            _log.Error("Database failed integrity check; moving aside to " + aside);
            File.Move(Path, aside);
            foreach (var ext in new[] { "-wal", "-shm" }) if (File.Exists(Path + ext)) File.Move(Path + ext, aside + ext);
            RecoveredFromCorruption = true; CreateWithPageSize();
        }
        SqliteConnection c;
        try { c = Open(); }
        catch (SqliteException ex) { throw Describe(ex, "open"); }
        using (c)
        {
            try { Migrate(c); EnsureColumns(c); }
            catch (DatabaseOpenException) { throw; }
            catch (SqliteException ex) { throw Describe(ex, "update"); }
            EnsureIndexes(c);
        }
    }

    /// <summary>SQLite result codes that mean "this file is not a usable database" (SQLITE_CORRUPT 11, SQLITE_NOTADB 26). Everything else (busy, locked, read-only, no access, disk full) says nothing about the file's content.</summary>
    internal static bool IsDamage(SqliteException ex) => (ex.SqliteErrorCode & 0xFF) is 11 or 26;

    private DatabaseOpenException Describe(SqliteException ex, string what)
    {
        int code = ex.SqliteErrorCode & 0xFF; string name = System.IO.Path.GetFileName(Path);
        if (code is 5 or 6)
            return new(DatabaseProblem.Busy, $"DupScout's index database ({name}) is in use by another program or another DupScout window and did not become free in time. Close the other window and start DupScout again. The database was not changed.", ex);
        if (code is 8 or 14 or 23)
            return new(DatabaseProblem.Unreadable, $"DupScout cannot write to its index database ({name}): it is read-only or access is denied ({ex.Message}). Check that the file and its folder are writable by your Windows account. The database was not changed.", ex);
        return new(what == "update" ? DatabaseProblem.MigrationFailed : DatabaseProblem.Unreadable,
            $"DupScout could not {what} its index database ({name}): {ex.Message}. The database was not changed" + (what == "update" ? " (the update is all-or-nothing and was rolled back); a copy from before the update, if one could be made, is kept next to it as " + name + ".bak-v<number>." : "."), ex);
    }

    /// <summary>
    /// Indexes added after schema 5, created idempotently (no schema-version change; a missing index only costs speed). features_kind: every "how many / which / all of this kind" query
    /// (FeatureCount, FeatureIds) used to scan the whole table, whose rows carry the 8 KB image signatures, at every call of the People and Photos pages (the cache key of the people snapshot is a COUNT).
    /// The bulk readers (LoadFeatureStamps, LoadFeatureData, LoadAllFeatureData) are written WHERE +kind=... on purpose (the unary plus keeps SQLite off this index; NOT INDEXED is ignored on a WITHOUT ROWID table): they read most rows of a kind, and fetching them one by one through this index measured
    /// 7x slower (211 ms against 28 ms for 9,850 blobs) than one sequential scan.
    /// </summary>
    /// <summary>
    /// Columns added after schema 5 without a version change (an older DupScout ignores them; its upsert leaves them alone or, after a size / time change, the next newer scan simply re-reads).
    /// files.chg (5.2), features.chg (5.3.2): NTFS change time of the file when its fingerprint or its analysis was taken. Another window may add it at the same moment: "duplicate column" is success.
    /// </summary>
    private static void EnsureColumns(SqliteConnection c)
    {
        AddColumn(c, "files", "chg");
        AddColumn(c, "features", "chg");        // 5.3.2: the change time the analysed content had
        // 5.3.2: what a saved result saw. The files rows are shared and a later search overwrites them; a removal must be checked against the result being acted on
        foreach (var table in new[] { "group_members", "ref_matches" }) { AddColumn(c, table, "size"); AddColumn(c, table, "mtime"); AddColumn(c, table, "sha256", "TEXT"); }
        AddColumn(c, "ref_searches", "ref_mtime");
    }

    private static void AddColumn(SqliteConnection c, string table, string column, string type = "INTEGER")
    {
        if (HasColumn(c, table, column, null)) return;
        try { Exec(c, $"ALTER TABLE {table} ADD COLUMN {column} {type}"); }
        catch (SqliteException ex) when (ex.Message.Contains("duplicate column", StringComparison.OrdinalIgnoreCase)) { }
    }

    private static void EnsureIndexes(SqliteConnection c)
    {
        try { Exec(c, "CREATE INDEX IF NOT EXISTS features_kind ON features(kind, file_id)"); }
        catch (SqliteException) { /* read-only or locked database: the index is an optimisation only */ }
    }

    private bool QuickCheckOk()
    {
        try
        {
            using var c = new SqliteConnection($"Data Source={Path};Pooling=False;Default Timeout={_busyMs / 1000}");
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "PRAGMA quick_check";
            return string.Equals(cmd.ExecuteScalar() as string, "ok", StringComparison.OrdinalIgnoreCase);
        }
        // Only a file SQLite calls malformed / not a database is moved aside. A database that is merely busy (another window, a backup program), read-only or unreachable is NOT damaged:
        // treating it as damaged used to move a healthy database away at the first lock timeout. Those cases stop the start with a clear message and leave the file where it is.
        catch (SqliteException ex) when (IsDamage(ex)) { _log.Error("quick_check found damage", ex); return false; }
        catch (SqliteException ex) { _log.Error("quick_check could not run", ex); throw Describe(ex, "open"); }
    }

    private void Migrate(SqliteConnection c)
    {
        long v = Convert.ToInt64(Scalar(c, "PRAGMA user_version") ?? 0L);
        if (v > SchemaVersion)
            throw new DatabaseOpenException(DatabaseProblem.TooNew,
                $"This index database ({System.IO.Path.GetFileName(Path)}) was made by a newer version of DupScout (database format {v}; this version understands up to {SchemaVersion}). It was not opened or changed, so nothing is lost. " +
                "Install the newer DupScout, or rename the file to start with a fresh index (your review-folder journals can be re-imported).");
        if (v >= SchemaVersion) return;
        if (v >= 1) BackupBeforeMigrate(c, "v" + v);
        // BEGIN IMMEDIATE: take the write lock first and look at the version again. Two DupScout windows started together would otherwise both see the old version and the second one
        // would fail with "table already exists" after the first one finished (or worse, half-apply).
        using var tx = c.BeginTransaction(deferred: false);
        v = Convert.ToInt64(Scalar(c, "PRAGMA user_version", tx) ?? 0L);
        if (v >= SchemaVersion) return;       // another process migrated while we waited: dispose rolls the empty transaction back
        if (v < 1) Exec(c, Schema1, tx);
        if (v < 2) Exec(c, Schema2, tx);
        if (v < 3 && !HasColumn(c, "scans", "report", tx)) Exec(c, "ALTER TABLE scans ADD COLUMN report TEXT", tx);   // v3: scan report (what was scanned / skipped / failed), JSON
        if (v < 4) Exec(c, Schema4, tx);   // v4: user-made albums and person labels (paths only, no biometric data)
        if (v < 5) Exec(c, Schema5, tx);   // v5: pair-verdict cache (purely additive; a cache, so it can always be rebuilt)
        Exec(c, $"PRAGMA user_version={SchemaVersion}", tx);
        tx.Commit();
    }

    /// <summary>Databases above this size are not copied before an update (the copy would take longer and more disk than a safety net is worth; the update itself is all-or-nothing anyway).</summary>
    public const long MaxBackupBytes = 2L * 1024 * 1024 * 1024;

    /// <summary>
    /// Safety copy before the first schema change from an older version: <c>dupscout.db.bak-v4</c> (or another <paramref name="tag"/>), made with SQLite's online backup (a consistent copy even while the
    /// database is in use, WAL included). Retention is bounded by construction: one file per old version (at most four, plus one for the 5.0 people columns), and an existing copy is kept, never replaced,
    /// because it is the oldest state. Skipped (and logged) when the database is above <see cref="MaxBackupBytes"/> or the drive lacks room; a failed copy never blocks the update. Returns the copy's path or null.
    /// </summary>
    public string? BackupBeforeMigrate(SqliteConnection c, string tag)
    {
        var bak = Path + ".bak-" + tag;
        try
        {
            if (File.Exists(bak)) return bak;
            var len = new FileInfo(Path).Length;
            if (len > MaxBackupBytes) { _log.Warn($"No safety copy before the database update: the database is {len / 1048576} MB"); return null; }
            var root = System.IO.Path.GetPathRoot(System.IO.Path.GetFullPath(Path));
            if (!string.IsNullOrEmpty(root) && new DriveInfo(root).AvailableFreeSpace < len + len / 8 + 64L * 1024 * 1024) { _log.Warn("No safety copy before the database update: not enough free disk space"); return null; }
            var tmp = bak + ".partial";
            using (var dest = new SqliteConnection($"Data Source={tmp};Pooling=False")) { dest.Open(); c.BackupDatabase(dest); }
            File.Move(tmp, bak, overwrite: true);       // a half-written copy never carries the final name
            _log.Info("Safety copy of the database before the update: " + bak);
            return bak;
        }
        catch (Exception ex) { _log.Warn("Safety copy before the database update failed: " + ex.Message); RemoveSafetyFile(bak + ".partial"); return null; }       // a half-written copy (it holds file paths) is not left behind
    }

    /// <summary>
    /// Removes the older copies of this database that DupScout itself made: the safety copies from before an update (<c>dupscout.db.bak-v1</c> to <c>bak-v5</c>, <c>bak-v5-people</c>, and half-written
    /// <c>.partial</c> ones) and the damaged databases it moved aside (<c>dupscout.db.corrupt-yyyyMMddHHmmss</c>), with their -wal / -shm / -journal files. "Erase all face and people data" and
    /// "Clear the scan index" call this, otherwise what they promise to remove would live on in a copy. Only these exact names next to the database are touched. False when one could not be removed.
    /// </summary>
    public bool DeleteOldCopies()
    {
        var full = System.IO.Path.GetFullPath(Path);
        var ours = new Regex("^" + Regex.Escape(System.IO.Path.GetFileName(full)) + @"\.(bak-v\d+(-people)?(\.partial)?|corrupt-\d{14})(-wal|-shm|-journal)?\z", RegexOptions.IgnoreCase);
        bool all = true;
        try
        {
            foreach (var f in Directory.GetFiles(System.IO.Path.GetDirectoryName(full)!))
                if (ours.IsMatch(System.IO.Path.GetFileName(f))) all &= RemoveSafetyFile(f);
        }
        catch (Exception ex) { _log.Warn("Could not list the old database copies: " + ex.Message); return false; }
        return all;
    }

    /// <summary>The only place of this class that deletes a file; callers pass a copy of this database that DupScout made (<c>.bak-*</c>, <c>.corrupt-*</c> or their side files) and nothing else.</summary>
    private bool RemoveSafetyFile(string f)
    {
        try { if (File.Exists(f)) File.Delete(f); return true; }
        catch (Exception ex) { _log.Warn("Could not remove the database copy " + System.IO.Path.GetFileName(f) + ": " + ex.Message); return false; }
    }

    private static bool HasColumn(SqliteConnection c, string table, string column, SqliteTransaction tx)
    {
        using var cmd = c.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = $"PRAGMA table_info({table})";
        using var r = cmd.ExecuteReader();
        while (r.Read()) if (string.Equals(r.GetString(1), column, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public static void Exec(SqliteConnection c, string sql, SqliteTransaction? tx = null)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    public static object? Scalar(SqliteConnection c, string sql, SqliteTransaction? tx = null)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    // v5: verdicts of verified file pairs. a < b (file ids). The row is reusable only while both files still have the stored size/mtime/quick hash and
    // `engine` equals the current verifier version. Deleting either file row cascades; the index on b keeps that cascade cheap. `seen` (UTC ticks) orders LRU pruning.
    private const string Schema5 = @"
CREATE TABLE IF NOT EXISTS pair_verdicts(
  kind TEXT NOT NULL, a INTEGER NOT NULL REFERENCES files(id) ON DELETE CASCADE, b INTEGER NOT NULL REFERENCES files(id) ON DELETE CASCADE,
  engine INTEGER NOT NULL, a_size INTEGER NOT NULL, a_mtime INTEGER NOT NULL, a_quick TEXT, b_size INTEGER NOT NULL, b_mtime INTEGER NOT NULL, b_quick TEXT,
  seen INTEGER NOT NULL, payload BLOB NOT NULL, PRIMARY KEY(a, b, kind)) WITHOUT ROWID;
CREATE INDEX IF NOT EXISTS pair_verdicts_b ON pair_verdicts(b);
";

    // v4: user-managed albums and person labels. A person label is just a name the user typed; items are file paths the user assigned.
    // Nothing here is derived from a face: no embeddings, no templates, no similarity between faces.
    private const string Schema4 = @"
CREATE TABLE IF NOT EXISTS collections(
  id INTEGER PRIMARY KEY, name TEXT NOT NULL COLLATE NOCASE, kind TEXT NOT NULL CHECK(kind IN ('album','person')), created INTEGER NOT NULL, UNIQUE(kind, name));
CREATE TABLE IF NOT EXISTS collection_items(
  collection_id INTEGER NOT NULL REFERENCES collections(id) ON DELETE CASCADE, path TEXT NOT NULL COLLATE NOCASE, added INTEGER NOT NULL,
  PRIMARY KEY(collection_id, path)) WITHOUT ROWID;
CREATE INDEX IF NOT EXISTS collection_items_path ON collection_items(path);
";

    // v2: reference-based search ("Find similar to file") history
    private const string Schema2 = @"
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

    private const string Schema1 = @"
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
}
