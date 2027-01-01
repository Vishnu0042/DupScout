using Microsoft.Data.Sqlite;

namespace DupScout.Core.Storage;

/// <summary>A person group: a name only if the user typed one. <see cref="Hidden"/> keeps a group out of the lists without losing it.</summary>
public sealed record PersonRow(long Id, string? Name, DateTime CreatedUtc, bool Hidden);
public sealed record FaceReject(string Path, int Index, float Cx, float Cy, long PersonId, string? Sig = null);
public enum LinkSource { Auto = 0, User = 1, Excluded = 2 }
/// <summary>Where one face belongs. Identified by photo path + face number; the face centre lets a decision find its face again if a newer model numbers faces differently.</summary>
/// <summary>Sig = content signature of the photo (size:quickhash) when the decision was made: it lets a decision follow its photo when the file is moved or renamed, and refuses to apply it to a different picture that now sits at the same path.</summary>
public sealed record FaceLink(string Path, int Index, float Cx, float Cy, long? PersonId, LinkSource Source, float? Confidence, string? Sig = null);

/// <summary>
/// People storage (5.0). Tables are created on first use (idempotent, no schema-version change, nothing existing is touched).
/// Holds groups, which face is in which group, and what the user decided. Face templates are NOT here: they stay (encrypted) in the feature cache, so erasing people data is one call.
/// Decisions are keyed by file path, not file id, so they survive a re-index of the same file.
/// </summary>
public sealed partial class Store
{
    private bool _peopleSchema;
    private void EnsurePeopleSchema()
    {
        if (_peopleSchema) return;
        lock (_wLock)
        {
            if (_peopleSchema) return;
            Database.Exec(_w, @"
CREATE TABLE IF NOT EXISTS people(id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT, created INTEGER NOT NULL, hidden INTEGER NOT NULL DEFAULT 0);
CREATE TABLE IF NOT EXISTS face_links(path TEXT NOT NULL COLLATE NOCASE, face_idx INTEGER NOT NULL, cx REAL NOT NULL, cy REAL NOT NULL, person_id INTEGER, source INTEGER NOT NULL, conf REAL, PRIMARY KEY(path, face_idx)) WITHOUT ROWID;
CREATE INDEX IF NOT EXISTS face_links_person ON face_links(person_id);
CREATE TABLE IF NOT EXISTS face_rejects(path TEXT NOT NULL COLLATE NOCASE, face_idx INTEGER NOT NULL, cx REAL NOT NULL DEFAULT 0, cy REAL NOT NULL DEFAULT 0, person_id INTEGER NOT NULL, PRIMARY KEY(path, face_idx, person_id)) WITHOUT ROWID;
CREATE TABLE IF NOT EXISTS people_meta(k TEXT PRIMARY KEY, v INTEGER NOT NULL);
INSERT OR IGNORE INTO people_meta(k,v) VALUES('decisions',0);");
            AddColumn("face_rejects", "cx REAL NOT NULL DEFAULT 0"); AddColumn("face_rejects", "cy REAL NOT NULL DEFAULT 0");     // a development build of 5.0 stored rejections without the face centre (rows keep 0,0 and are matched by number)
            AddColumn("face_links", "csig TEXT"); AddColumn("face_rejects", "csig TEXT");        // 5.1: content signature (databases made by 5.0.0 get the columns here; their rows keep NULL and are matched by path as before)
            _peopleSchema = true;
        }
    }

    private bool _peopleBackedUp;
    /// <summary>
    /// Generation of the people decisions and face data, kept IN THE DATABASE (not in a process), bumped inside the same transaction as every write that can change what an undo would put back
    /// (corrections, regrouping, renaming, merging, erasing, newly analysed face data). A second window or process that changed anything makes an earlier undo decline.
    /// </summary>
    public long DecisionsGeneration() { EnsurePeopleSchema(); using var c = OpenRead(); using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT v FROM people_meta WHERE k='decisions'"; return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L); }
    private long ReadGeneration(SqliteTransaction tx) { using var c = _w.CreateCommand(); c.Transaction = tx; c.CommandText = "SELECT v FROM people_meta WHERE k='decisions'"; return Convert.ToInt64(c.ExecuteScalar() ?? 0L); }
    private void BumpDecisions(SqliteTransaction tx) { EnsurePeopleSchema(); using var c = _w.CreateCommand(); c.Transaction = tx; c.CommandText = "UPDATE people_meta SET v=v+1 WHERE k='decisions'"; c.ExecuteNonQuery(); }
    /// <summary>A single write plus the generation bump, in one transaction.</summary>
    private void RunBump(string sql, params (string, object)[] ps)
    {
        EnsurePeopleSchema();
        lock (_wLock) { using var tx = _w.BeginTransaction(); using var c = _w.CreateCommand(); c.Transaction = tx; c.CommandText = sql; foreach (var (n, v) in ps) c.Parameters.AddWithValue(n, v); c.ExecuteNonQuery(); BumpDecisions(tx); tx.Commit(); }
    }

    private void AddColumn(string table, string def)
    {
        var name = def.Split(' ')[0]; bool has = false;
        using (var c = _w.CreateCommand()) { c.CommandText = $"PRAGMA table_info({table})"; using var r = c.ExecuteReader(); while (r.Read()) if (string.Equals(r.GetString(1), name, StringComparison.OrdinalIgnoreCase)) has = true; }
        if (has) return;
        // the user's corrections live in these tables: one safety copy of the database before the first change to them (online backup; skipped when the tables are empty)
        if (!_peopleBackedUp && Database.Scalar(_w, $"SELECT 1 FROM {table} LIMIT 1") != null) { _db.BackupBeforeMigrate(_w, "v5-people"); _peopleBackedUp = true; }
        // another DupScout window may add the same column between the check above and this statement: that is success, not an error
        try { Database.Exec(_w, $"ALTER TABLE {table} ADD COLUMN {def}"); }
        catch (SqliteException ex) when (ex.Message.Contains("duplicate column", StringComparison.OrdinalIgnoreCase)) { }
    }

    /// <summary>
    /// file id -> duplicate group id, for the files of CONFIRMED exact and similar-image groups of the latest completed scan (groups with no unconfirmed member). Members of such a group are one photograph
    /// (identical bytes, or a resized / re-encoded / cropped / rotated copy proven geometrically), so the face grouping counts them as a single photo.
    /// </summary>
    public Dictionary<long, long> ConfirmedSamePhotoGroups()
    {
        using var c = OpenRead(); using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT gm.file_id, gm.group_id FROM group_members gm JOIN groups g ON g.id=gm.group_id WHERE g.kind IN (0,1) AND g.needs_review=0 AND g.scan_id=(SELECT MAX(id) FROM scans WHERE status='Completed')";
        var d = new Dictionary<long, long>();
        try { using var r = cmd.ExecuteReader(); while (r.Read()) d[r.GetInt64(0)] = r.GetInt64(1); } catch (SqliteException) { }     // no scan tables yet: no evidence
        return d;
    }

    public List<PersonRow> ListPeopleRows()
    {
        EnsurePeopleSchema();
        using var c = OpenRead(); using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id,name,created,hidden FROM people ORDER BY id";
        using var r = cmd.ExecuteReader(); var l = new List<PersonRow>();
        while (r.Read()) l.Add(new PersonRow(r.GetInt64(0), r.IsDBNull(1) ? null : r.GetString(1), new DateTime(r.GetInt64(2), DateTimeKind.Utc), r.GetInt32(3) != 0));
        return l;
    }

    public long CreatePersonRow(string? name = null)
    {
        EnsurePeopleSchema();
        lock (_wLock)
        {
            using var c = _w.CreateCommand(); c.CommandText = "INSERT INTO people(name,created,hidden) VALUES(@n,@t,0) RETURNING id";
            c.Parameters.AddWithValue("@n", (object?)name ?? DBNull.Value); c.Parameters.AddWithValue("@t", DateTime.UtcNow.Ticks);
            return (long)c.ExecuteScalar()!;
        }
    }

    public void RenamePerson(long id, string? name) { EnsurePeopleSchema(); RunBump("UPDATE people SET name=@n WHERE id=@i", ("@n", string.IsNullOrWhiteSpace(name) ? DBNull.Value : name.Trim()), ("@i", id)); }
    public void HidePerson(long id, bool hidden) { EnsurePeopleSchema(); RunBump("UPDATE people SET hidden=@h WHERE id=@i", ("@h", hidden ? 1 : 0), ("@i", id)); }

    public List<FaceLink> LoadFaceLinks()
    {
        EnsurePeopleSchema();
        using var c = OpenRead(); using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT path,face_idx,cx,cy,person_id,source,conf,csig FROM face_links";
        using var r = cmd.ExecuteReader(); var l = new List<FaceLink>();
        while (r.Read()) l.Add(new FaceLink(r.GetString(0), r.GetInt32(1), (float)r.GetDouble(2), (float)r.GetDouble(3), r.IsDBNull(4) ? null : r.GetInt64(4), (LinkSource)r.GetInt32(5), r.IsDBNull(6) ? null : (float)r.GetDouble(6), r.IsDBNull(7) ? null : r.GetString(7)));
        return l;
    }

    public List<FaceReject> LoadFaceRejects()
    {
        EnsurePeopleSchema();
        using var c = OpenRead(); using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT path,face_idx,cx,cy,person_id,csig FROM face_rejects";
        using var r = cmd.ExecuteReader(); var l = new List<FaceReject>();
        while (r.Read()) l.Add(new FaceReject(r.GetString(0), r.GetInt32(1), (float)r.GetDouble(2), (float)r.GetDouble(3), r.GetInt64(4), r.IsDBNull(5) ? null : r.GetString(5)));
        return l;
    }

    /// <summary>
    /// One transaction: replaces the automatic assignments of the photos under <paramref name="roots"/> with <paramref name="auto"/>, keeps every user decision (an automatic row never replaces a user row),
    /// and removes groups that are empty, unnamed and unreferenced. A crash leaves either the old or the new state, never half of each.
    /// </summary>
    public void ReplaceAutoLinks(IReadOnlyList<FaceLink> auto, IReadOnlyList<string>? roots = null)
    {
        EnsurePeopleSchema();
        lock (_wLock)
        {
            using var tx = _w.BeginTransaction();
            using (var d = _w.CreateCommand())
            {
                d.Transaction = tx;
                if (roots == null || roots.Count == 0) d.CommandText = "DELETE FROM face_links WHERE source=0";
                else
                {
                    var parts = new List<string>();
                    for (int i = 0; i < roots.Count; i++) { parts.Add($"path LIKE @r{i} ESCAPE '\\'"); d.Parameters.AddWithValue("@r" + i, (roots[i].TrimEnd('\\') + "\\").Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%"); }
                    d.CommandText = "DELETE FROM face_links WHERE source=0 AND (" + string.Join(" OR ", parts) + ")";
                }
                d.ExecuteNonQuery();
            }
            using (var c = _w.CreateCommand())
            {
                c.Transaction = tx; c.CommandText = "INSERT OR IGNORE INTO face_links(path,face_idx,cx,cy,person_id,source,conf) VALUES(@p,@i,@x,@y,@g,0,@c)";
                foreach (var l in auto)
                {
                    c.Parameters.Clear(); c.Parameters.AddWithValue("@p", l.Path); c.Parameters.AddWithValue("@i", l.Index); c.Parameters.AddWithValue("@x", l.Cx); c.Parameters.AddWithValue("@y", l.Cy);
                    c.Parameters.AddWithValue("@g", (object?)l.PersonId ?? DBNull.Value); c.Parameters.AddWithValue("@c", (object?)l.Confidence ?? DBNull.Value); c.ExecuteNonQuery();
                }
            }
            // a group that has faces must have a row (heals ids from an interrupted run); a group with neither a name nor faces goes, with its rejections
            using (var h = _w.CreateCommand())
            {
                h.Transaction = tx; h.CommandText = "INSERT OR IGNORE INTO people(id,name,created,hidden) SELECT DISTINCT person_id,NULL,@t,0 FROM face_links WHERE person_id IS NOT NULL AND person_id NOT IN (SELECT id FROM people)";
                h.Parameters.AddWithValue("@t", DateTime.UtcNow.Ticks); h.ExecuteNonQuery();
            }
            Database.Exec(_w, "DELETE FROM people WHERE name IS NULL AND id NOT IN (SELECT person_id FROM face_links WHERE person_id IS NOT NULL); DELETE FROM face_rejects WHERE person_id NOT IN (SELECT id FROM people)", tx);
            BumpDecisions(tx); tx.Commit();
        }
    }

    /// <summary>Re-keys user decisions whose face number or position changed after a re-analysis: the old rows go and the new ones are written, in one transaction (a swap of two numbers cannot overwrite).</summary>
    public void RewriteUserLinks(IReadOnlyList<(FaceLink Old, FaceLink New)> changes)
    {
        if (changes.Count == 0) return; EnsurePeopleSchema();
        lock (_wLock)
        {
            using var tx = _w.BeginTransaction();
            using var del = _w.CreateCommand(); del.Transaction = tx; del.CommandText = "DELETE FROM face_links WHERE path=@p AND face_idx=@i";
            foreach (var (o, _) in changes) { del.Parameters.Clear(); del.Parameters.AddWithValue("@p", o.Path); del.Parameters.AddWithValue("@i", o.Index); del.ExecuteNonQuery(); }
            using var ins = _w.CreateCommand(); ins.Transaction = tx; ins.CommandText = "INSERT OR REPLACE INTO face_links(path,face_idx,cx,cy,person_id,source,conf,csig) VALUES(@p,@i,@x,@y,@g,@s,NULL,@sg)";
            foreach (var (_, n) in changes)
            {
                ins.Parameters.Clear(); ins.Parameters.AddWithValue("@p", n.Path); ins.Parameters.AddWithValue("@i", n.Index); ins.Parameters.AddWithValue("@x", n.Cx); ins.Parameters.AddWithValue("@y", n.Cy);
                ins.Parameters.AddWithValue("@g", (object?)n.PersonId ?? DBNull.Value); ins.Parameters.AddWithValue("@s", (int)n.Source); ins.Parameters.AddWithValue("@sg", (object?)n.Sig ?? DBNull.Value); ins.ExecuteNonQuery();
            }
            BumpDecisions(tx); tx.Commit();
        }
    }

    /// <summary>Records a decision of the user for one face: pinned to a person (<paramref name="personId"/>), or excluded (null).</summary>
    public void SetUserLink(string path, int index, float cx, float cy, long? personId, LinkSource source, string? sig = null)
    {
        EnsurePeopleSchema();
        lock (_wLock)
        {
            using var tx = _w.BeginTransaction();
            using var c = _w.CreateCommand(); c.Transaction = tx;
            c.CommandText = "INSERT OR REPLACE INTO face_links(path,face_idx,cx,cy,person_id,source,conf,csig) VALUES(@p,@i,@x,@y,@g,@s,NULL,@sg)";
            c.Parameters.AddWithValue("@sg", (object?)sig ?? DBNull.Value); c.Parameters.AddWithValue("@p", path); c.Parameters.AddWithValue("@i", index); c.Parameters.AddWithValue("@x", cx); c.Parameters.AddWithValue("@y", cy);
            c.Parameters.AddWithValue("@g", (object?)personId ?? DBNull.Value); c.Parameters.AddWithValue("@s", (int)source); c.ExecuteNonQuery();
            BumpDecisions(tx); tx.Commit();
        }
    }

    /// <summary>Records the same kind of decision for many faces in ONE transaction (confirming or excluding a whole person is thousands of rows; one commit each was the cost).</summary>
    public void SetUserLinks(IReadOnlyList<(string Path, int Index, float Cx, float Cy, string? Sig)> faces, long? personId, LinkSource source)
    {
        if (faces.Count == 0) return; EnsurePeopleSchema();
        lock (_wLock)
        {
            using var tx = _w.BeginTransaction();
            using var c = _w.CreateCommand(); c.Transaction = tx;
            c.CommandText = "INSERT OR REPLACE INTO face_links(path,face_idx,cx,cy,person_id,source,conf,csig) VALUES(@p,@i,@x,@y,@g,@s,NULL,@sg)";
            foreach (var f in faces)
            {
                c.Parameters.Clear();
                c.Parameters.AddWithValue("@sg", (object?)f.Sig ?? DBNull.Value); c.Parameters.AddWithValue("@p", f.Path); c.Parameters.AddWithValue("@i", f.Index); c.Parameters.AddWithValue("@x", f.Cx); c.Parameters.AddWithValue("@y", f.Cy);
                c.Parameters.AddWithValue("@g", (object?)personId ?? DBNull.Value); c.Parameters.AddWithValue("@s", (int)source); c.ExecuteNonQuery();
            }
            BumpDecisions(tx); tx.Commit();
        }
    }

    /// <summary>
    /// The stored decisions about some faces, exactly as they were (link rows with their confidence and signature, and every rejection row), plus the people rows a correction created.
    /// <see cref="RestoreFaces"/> puts them back, so an undo restores the previous state precisely (manual corrections that existed before included), not an approximation of it.
    /// </summary>
    public sealed record FaceState(IReadOnlyList<(string Path, int Index)> Keys, IReadOnlyList<FaceLink> Links, IReadOnlyList<FaceReject> Rejects, IReadOnlyList<long> CreatedPeople);

    /// <summary>
    /// Several changes to face decisions that either all happen or none does. Order inside the transaction: links of <see cref="Clears"/> are deleted, <see cref="Rejects"/> are added, then <see cref="Links"/> are written
    /// (a link written for a face that is also cleared wins). A link whose person id is <see cref="NewPerson"/> points at the person row this batch creates (<see cref="CreatePerson"/>).
    /// </summary>
    public sealed class FaceBatch
    {
        public const long NewPerson = -1;
        public List<FaceLink> Links { get; } = new();
        public List<(string Path, int Index)> Clears { get; } = new();
        public List<FaceReject> Rejects { get; } = new();
        /// <summary>Rejections to delete (a face moved back to a person it was once removed from must not stay barred from them).</summary>
        public List<(string Path, int Index, long PersonId)> RejectDeletes { get; } = new();
        public bool CreatePerson { get; set; }
        public string? NewPersonName { get; set; }
        public bool IsEmpty => Links.Count == 0 && Clears.Count == 0 && Rejects.Count == 0 && RejectDeletes.Count == 0 && !CreatePerson;
    }

    /// <summary>
    /// Applies a <see cref="FaceBatch"/> in ONE transaction and returns what the touched faces looked like before (for an undo). Fails as a whole (nothing changed) when a person the batch assigns to
    /// no longer exists, or on any database error.
    /// </summary>
    public (FaceState Before, long? NewPersonId, long Generation) ApplyFaceBatch(FaceBatch b)
    {
        EnsurePeopleSchema();
        lock (_wLock)
        {
            using var tx = _w.BeginTransaction();
            try
            {
                var keys = new List<(string Path, int Index)>(); var seen = new HashSet<(string, int)>(FaceKeyComparer.Instance);
                void Key(string p, int i) { if (seen.Add((p, i))) keys.Add((p, i)); }
                foreach (var l in b.Links) Key(l.Path, l.Index); foreach (var c in b.Clears) Key(c.Path, c.Index); foreach (var r in b.Rejects) Key(r.Path, r.Index); foreach (var d in b.RejectDeletes) Key(d.Path, d.Index);
                var before = ReadFaceState(keys, tx);
                foreach (var pid in b.Links.Where(l => l.PersonId is > 0).Select(l => l.PersonId!.Value).Distinct())
                    if (!PersonRowExists(pid, tx)) throw new InvalidOperationException("That person no longer exists (it was merged into another or removed). Nothing was changed.");
                long? created = null;
                if (b.CreatePerson)
                {
                    using var c = _w.CreateCommand(); c.Transaction = tx; c.CommandText = "INSERT INTO people(name,created,hidden) VALUES(@n,@t,0) RETURNING id";
                    c.Parameters.AddWithValue("@n", string.IsNullOrWhiteSpace(b.NewPersonName) ? DBNull.Value : b.NewPersonName.Trim()); c.Parameters.AddWithValue("@t", DateTime.UtcNow.Ticks);
                    created = (long)c.ExecuteScalar()!;
                }
                using (var del = _w.CreateCommand())
                {
                    del.Transaction = tx; del.CommandText = "DELETE FROM face_links WHERE path=@p AND face_idx=@i";
                    foreach (var (p, i) in b.Clears) { del.Parameters.Clear(); del.Parameters.AddWithValue("@p", p); del.Parameters.AddWithValue("@i", i); del.ExecuteNonQuery(); }
                }
                using (var rd = _w.CreateCommand())
                {
                    rd.Transaction = tx; rd.CommandText = "DELETE FROM face_rejects WHERE path=@p AND face_idx=@i AND person_id=@g";
                    foreach (var (p, i, g) in b.RejectDeletes) { rd.Parameters.Clear(); rd.Parameters.AddWithValue("@p", p); rd.Parameters.AddWithValue("@i", i); rd.Parameters.AddWithValue("@g", g); rd.ExecuteNonQuery(); }
                }
                using (var rej = _w.CreateCommand())
                {
                    rej.Transaction = tx; rej.CommandText = "INSERT OR REPLACE INTO face_rejects(path,face_idx,cx,cy,person_id,csig) VALUES(@p,@i,@x,@y,@g,@sg)";
                    foreach (var r in b.Rejects) { rej.Parameters.Clear(); rej.Parameters.AddWithValue("@p", r.Path); rej.Parameters.AddWithValue("@i", r.Index); rej.Parameters.AddWithValue("@x", r.Cx); rej.Parameters.AddWithValue("@y", r.Cy); rej.Parameters.AddWithValue("@g", r.PersonId); rej.Parameters.AddWithValue("@sg", (object?)r.Sig ?? DBNull.Value); rej.ExecuteNonQuery(); }
                }
                using (var ins = _w.CreateCommand())
                {
                    ins.Transaction = tx; ins.CommandText = "INSERT OR REPLACE INTO face_links(path,face_idx,cx,cy,person_id,source,conf,csig) VALUES(@p,@i,@x,@y,@g,@s,NULL,@sg)";
                    foreach (var l in b.Links)
                    {
                        long? pid = l.PersonId == FaceBatch.NewPerson ? created ?? throw new InvalidOperationException("A new person was asked for but not created.") : l.PersonId;
                        ins.Parameters.Clear(); ins.Parameters.AddWithValue("@p", l.Path); ins.Parameters.AddWithValue("@i", l.Index); ins.Parameters.AddWithValue("@x", l.Cx); ins.Parameters.AddWithValue("@y", l.Cy);
                        ins.Parameters.AddWithValue("@g", (object?)pid ?? DBNull.Value); ins.Parameters.AddWithValue("@s", (int)l.Source); ins.Parameters.AddWithValue("@sg", (object?)l.Sig ?? DBNull.Value); ins.ExecuteNonQuery();
                    }
                }
                BumpDecisions(tx); long gen = ReadGeneration(tx);
                tx.Commit();
                return (before with { CreatedPeople = created is { } cp ? new[] { cp } : Array.Empty<long>() }, created, gen);
            }
            catch { tx.Rollback(); throw; }
        }
    }

    /// <summary>Puts the faces back to the state in <paramref name="s"/> (one transaction; false and nothing changed when the decisions generation is no longer <paramref name="expectedGeneration"/>): current rows for these faces go, the recorded rows return, people rows the correction created go when nobody is in them any more.</summary>
    public bool RestoreFaces(FaceState s, long expectedGeneration)
    {
        EnsurePeopleSchema();
        lock (_wLock)
        {
            using var tx = _w.BeginTransaction();
            try
            {
                if (ReadGeneration(tx) != expectedGeneration) { tx.Rollback(); return false; }      // another window, a regrouping or new analysis changed things since: nothing is put back
                using (var d = _w.CreateCommand())
                {
                    d.Transaction = tx;
                    foreach (var (p, i) in s.Keys)
                    {
                        d.CommandText = "DELETE FROM face_links WHERE path=@p AND face_idx=@i"; d.Parameters.Clear(); d.Parameters.AddWithValue("@p", p); d.Parameters.AddWithValue("@i", i); d.ExecuteNonQuery();
                        d.CommandText = "DELETE FROM face_rejects WHERE path=@p AND face_idx=@i"; d.ExecuteNonQuery();
                    }
                }
                foreach (var pid in s.Links.Where(l => l.PersonId is > 0).Select(l => l.PersonId!.Value).Concat(s.Rejects.Select(r => r.PersonId)).Distinct())
                    if (!PersonRowExists(pid, tx)) throw new InvalidOperationException("A person in the previous state no longer exists, so this cannot be undone. Nothing was changed.");
                using (var ins = _w.CreateCommand())
                {
                    ins.Transaction = tx; ins.CommandText = "INSERT OR REPLACE INTO face_links(path,face_idx,cx,cy,person_id,source,conf,csig) VALUES(@p,@i,@x,@y,@g,@s,@c,@sg)";
                    foreach (var l in s.Links)
                    {
                        ins.Parameters.Clear(); ins.Parameters.AddWithValue("@p", l.Path); ins.Parameters.AddWithValue("@i", l.Index); ins.Parameters.AddWithValue("@x", l.Cx); ins.Parameters.AddWithValue("@y", l.Cy);
                        ins.Parameters.AddWithValue("@g", (object?)l.PersonId ?? DBNull.Value); ins.Parameters.AddWithValue("@s", (int)l.Source); ins.Parameters.AddWithValue("@c", (object?)l.Confidence ?? DBNull.Value); ins.Parameters.AddWithValue("@sg", (object?)l.Sig ?? DBNull.Value); ins.ExecuteNonQuery();
                    }
                }
                using (var rej = _w.CreateCommand())
                {
                    rej.Transaction = tx; rej.CommandText = "INSERT OR REPLACE INTO face_rejects(path,face_idx,cx,cy,person_id,csig) VALUES(@p,@i,@x,@y,@g,@sg)";
                    foreach (var r in s.Rejects) { rej.Parameters.Clear(); rej.Parameters.AddWithValue("@p", r.Path); rej.Parameters.AddWithValue("@i", r.Index); rej.Parameters.AddWithValue("@x", r.Cx); rej.Parameters.AddWithValue("@y", r.Cy); rej.Parameters.AddWithValue("@g", r.PersonId); rej.Parameters.AddWithValue("@sg", (object?)r.Sig ?? DBNull.Value); rej.ExecuteNonQuery(); }
                }
                foreach (var cp in s.CreatedPeople)
                {
                    using var c = _w.CreateCommand(); c.Transaction = tx;
                    c.CommandText = "DELETE FROM face_rejects WHERE person_id=@i AND @i NOT IN (SELECT person_id FROM face_links WHERE person_id IS NOT NULL); DELETE FROM people WHERE id=@i AND id NOT IN (SELECT person_id FROM face_links WHERE person_id IS NOT NULL)";
                    c.Parameters.AddWithValue("@i", cp); c.ExecuteNonQuery();
                }
                BumpDecisions(tx); tx.Commit(); return true;
            }
            catch { tx.Rollback(); throw; }
        }
    }

    private bool PersonRowExists(long id, Microsoft.Data.Sqlite.SqliteTransaction tx)
    {
        using var c = _w.CreateCommand(); c.Transaction = tx; c.CommandText = "SELECT 1 FROM people WHERE id=@i"; c.Parameters.AddWithValue("@i", id);
        return c.ExecuteScalar() != null;
    }

    private FaceState ReadFaceState(IReadOnlyList<(string Path, int Index)> keys, Microsoft.Data.Sqlite.SqliteTransaction tx)
    {
        var links = new List<FaceLink>(); var rejects = new List<FaceReject>();
        using var lc = _w.CreateCommand(); lc.Transaction = tx; lc.CommandText = "SELECT path,face_idx,cx,cy,person_id,source,conf,csig FROM face_links WHERE path=@p AND face_idx=@i";
        using var rc = _w.CreateCommand(); rc.Transaction = tx; rc.CommandText = "SELECT path,face_idx,cx,cy,person_id,csig FROM face_rejects WHERE path=@p AND face_idx=@i";
        foreach (var (p, i) in keys)
        {
            lc.Parameters.Clear(); lc.Parameters.AddWithValue("@p", p); lc.Parameters.AddWithValue("@i", i);
            using (var r = lc.ExecuteReader()) while (r.Read()) links.Add(new FaceLink(r.GetString(0), r.GetInt32(1), (float)r.GetDouble(2), (float)r.GetDouble(3), r.IsDBNull(4) ? null : r.GetInt64(4), (LinkSource)r.GetInt32(5), r.IsDBNull(6) ? null : (float)r.GetDouble(6), r.IsDBNull(7) ? null : r.GetString(7)));
            rc.Parameters.Clear(); rc.Parameters.AddWithValue("@p", p); rc.Parameters.AddWithValue("@i", i);
            using (var r = rc.ExecuteReader()) while (r.Read()) rejects.Add(new FaceReject(r.GetString(0), r.GetInt32(1), (float)r.GetDouble(2), (float)r.GetDouble(3), r.GetInt64(4), r.IsDBNull(5) ? null : r.GetString(5)));
        }
        return new FaceState(keys, links, rejects, Array.Empty<long>());
    }

    private sealed class FaceKeyComparer : IEqualityComparer<(string Path, int Index)>
    {
        public static readonly FaceKeyComparer Instance = new();
        public bool Equals((string Path, int Index) a, (string Path, int Index) b) => a.Index == b.Index && string.Equals(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);
        public int GetHashCode((string Path, int Index) k) => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(k.Path), k.Index);
    }

    /// <summary>Takes a face out of every group and forgets any decision about it (it becomes an ordinary, unsorted face again).</summary>
    public void ClearFaceLink(string path, int index) { EnsurePeopleSchema(); RunBump("DELETE FROM face_links WHERE path=@p AND face_idx=@i", ("@p", path), ("@i", index)); }
    public void AddFaceReject(string path, int index, float cx, float cy, long personId, string? sig = null) { EnsurePeopleSchema(); RunBump("INSERT OR REPLACE INTO face_rejects(path,face_idx,cx,cy,person_id,csig) VALUES(@p,@i,@x,@y,@g,@sg)", ("@p", path), ("@i", index), ("@x", cx), ("@y", cy), ("@g", personId), ("@sg", (object?)sig ?? DBNull.Value)); }

    /// <summary>Re-keys rejections after their photo moved or the faces were renumbered (old rows out, new rows in, one transaction).</summary>
    public void RewriteRejects(IReadOnlyList<(FaceReject Old, FaceReject New)> changes)
    {
        if (changes.Count == 0) return; EnsurePeopleSchema();
        lock (_wLock)
        {
            using var tx = _w.BeginTransaction();
            using var del = _w.CreateCommand(); del.Transaction = tx; del.CommandText = "DELETE FROM face_rejects WHERE path=@p AND face_idx=@i AND person_id=@g";
            foreach (var (o, _) in changes) { del.Parameters.Clear(); del.Parameters.AddWithValue("@p", o.Path); del.Parameters.AddWithValue("@i", o.Index); del.Parameters.AddWithValue("@g", o.PersonId); del.ExecuteNonQuery(); }
            using var ins = _w.CreateCommand(); ins.Transaction = tx; ins.CommandText = "INSERT OR REPLACE INTO face_rejects(path,face_idx,cx,cy,person_id,csig) VALUES(@p,@i,@x,@y,@g,@sg)";
            foreach (var (_, n) in changes) { ins.Parameters.Clear(); ins.Parameters.AddWithValue("@p", n.Path); ins.Parameters.AddWithValue("@i", n.Index); ins.Parameters.AddWithValue("@x", n.Cx); ins.Parameters.AddWithValue("@y", n.Cy); ins.Parameters.AddWithValue("@g", n.PersonId); ins.Parameters.AddWithValue("@sg", (object?)n.Sig ?? DBNull.Value); ins.ExecuteNonQuery(); }
            BumpDecisions(tx); tx.Commit();
        }
    }

    /// <summary>Moves every face of <paramref name="from"/> into <paramref name="into"/> as user decisions (so a later automatic run keeps them together), then deletes <paramref name="from"/>. One transaction.</summary>
    public void MergePeopleRows(long into, long from)
    {
        EnsurePeopleSchema(); if (into == from) return;
        lock (_wLock)
        {
            using var tx = _w.BeginTransaction();
            using var c = _w.CreateCommand(); c.Transaction = tx;
            c.CommandText = "UPDATE face_links SET person_id=@a, source=1 WHERE person_id=@b OR person_id=@a; UPDATE OR IGNORE face_rejects SET person_id=@a WHERE person_id=@b; DELETE FROM face_rejects WHERE person_id=@b; " +
                            "UPDATE people SET name=COALESCE(name,(SELECT name FROM people WHERE id=@b)) WHERE id=@a; DELETE FROM people WHERE id=@b;";
            c.Parameters.AddWithValue("@a", into); c.Parameters.AddWithValue("@b", from); c.ExecuteNonQuery();
            BumpDecisions(tx); tx.Commit();
        }
    }

    /// <summary>Removes every group, assignment and decision (the encrypted face templates are removed by the caller through the feature cache).</summary>
    public void ClearAllPeople()
    {
        EnsurePeopleSchema();
        lock (_wLock) { using var tx = _w.BeginTransaction(); Database.Exec(_w, "DELETE FROM face_links; DELETE FROM face_rejects; DELETE FROM people;", tx); BumpDecisions(tx); tx.Commit(); }
    }
}
