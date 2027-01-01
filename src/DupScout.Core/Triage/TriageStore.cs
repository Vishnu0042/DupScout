using System.Text.Json;
using DupScout.Core.Models;
using DupScout.Core.Quarantine;
using DupScout.Core.Storage;
using Microsoft.Data.Sqlite;

namespace DupScout.Core.Triage;

public sealed record TriageSessionRow(long Id, string Name, string Source, TriageConfig Config, long CursorItem, int Filter, bool Finished);

/// <summary>
/// SQL for File Triage. Tables are added without a schema-version change (older DupScout versions ignore them and keep opening the database).
/// Writes use synchronous=FULL: the record of a move must not be lost when the move itself survives a power cut.
/// </summary>
public sealed class TriageStore
{
    private readonly Database _db;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    public TriageStore(Database db)
    {
        _db = db;
        Exec(@"CREATE TABLE IF NOT EXISTS triage_config(key TEXT PRIMARY KEY, value TEXT NOT NULL);
               CREATE TABLE IF NOT EXISTS triage_sessions(id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL, source TEXT NOT NULL, config TEXT NOT NULL,
                   created INTEGER NOT NULL, updated INTEGER NOT NULL, finished INTEGER NOT NULL DEFAULT 0, cursor INTEGER NOT NULL DEFAULT 0, filter INTEGER NOT NULL DEFAULT -1);
               CREATE TABLE IF NOT EXISTS triage_items(id INTEGER PRIMARY KEY AUTOINCREMENT, session_id INTEGER NOT NULL, path TEXT NOT NULL, rel TEXT NOT NULL, category INTEGER NOT NULL,
                   size INTEGER NOT NULL, mtime INTEGER NOT NULL, state INTEGER NOT NULL, note TEXT, dest TEXT);
               CREATE INDEX IF NOT EXISTS triage_items_session ON triage_items(session_id);
               CREATE TABLE IF NOT EXISTS triage_moves(id INTEGER PRIMARY KEY AUTOINCREMENT, session_id INTEGER NOT NULL, item_id INTEGER NOT NULL, dest TEXT NOT NULL, folder TEXT NOT NULL,
                   source TEXT NOT NULL, target TEXT, undo_target TEXT, temp TEXT, sha TEXT, size INTEGER, mtime INTEGER, quick TEXT, volume INTEGER, fileid INTEGER,
                   state INTEGER NOT NULL, conflict INTEGER NOT NULL DEFAULT 0);
               CREATE INDEX IF NOT EXISTS triage_moves_session ON triage_moves(session_id);");
    }

    // ---------- defaults remembered between sessions ----------
    public TriageConfig LoadConfig()
    {
        using var c = _db.Open(); using var cmd = Command(c, "SELECT value FROM triage_config WHERE key='config'");
        return Parse(cmd.ExecuteScalar() as string);
    }

    public void SaveConfig(TriageConfig config) =>
        Exec("INSERT INTO triage_config(key,value) VALUES('config',@v) ON CONFLICT(key) DO UPDATE SET value=excluded.value", ("@v", JsonSerializer.Serialize(config, Json)));

    private static TriageConfig Parse(string? json)
    {
        try { return json == null ? new() : JsonSerializer.Deserialize<TriageConfig>(json) ?? new(); }
        catch (JsonException) { return new(); }
    }

    // ---------- sessions ----------
    public long CreateSession(string name, string source, TriageConfig config)
    {
        using var c = Writer();
        using var cmd = Command(c, "INSERT INTO triage_sessions(name,source,config,created,updated) VALUES(@n,@s,@c,@t,@t); SELECT last_insert_rowid();",
            ("@n", name), ("@s", source), ("@c", JsonSerializer.Serialize(config, Json)), ("@t", DateTime.UtcNow.Ticks));
        return (long)cmd.ExecuteScalar()!;
    }

    public TriageSessionRow? GetSession(long id)
    {
        using var c = _db.Open();
        using var cmd = Command(c, "SELECT id,name,source,config,cursor,filter,finished FROM triage_sessions WHERE id=@i", ("@i", id));
        using var r = cmd.ExecuteReader();
        return r.Read() ? new(r.GetInt64(0), r.GetString(1), r.GetString(2), Parse(r.GetString(3)), r.GetInt64(4), r.GetInt32(5), r.GetInt32(6) != 0) : null;
    }

    public List<TriageSessionInfo> ListSessions(int take = 30)
    {
        using var c = _db.Open();
        using var cmd = Command(c, @"SELECT s.id,s.name,s.source,s.updated,s.finished,COUNT(i.id),
                   SUM(i.state=@moved),SUM(i.state=@skipped),SUM(i.state IN (@pending,@queued,@attention))
            FROM triage_sessions s LEFT JOIN triage_items i ON i.session_id=s.id GROUP BY s.id ORDER BY s.updated DESC LIMIT @t",
            ("@moved", (int)ItemState.Moved), ("@skipped", (int)ItemState.Skipped), ("@pending", (int)ItemState.Pending), ("@queued", (int)ItemState.Queued), ("@attention", (int)ItemState.Attention), ("@t", take));
        using var r = cmd.ExecuteReader(); var list = new List<TriageSessionInfo>();
        int N(int i) => r.IsDBNull(i) ? 0 : r.GetInt32(i);
        while (r.Read()) list.Add(new(r.GetInt64(0), r.GetString(1), r.GetString(2), new DateTime(r.GetInt64(3), DateTimeKind.Utc), r.GetInt32(4) != 0, N(5), N(6), N(7), N(8)));
        return list;
    }

    public void SaveSession(long id, TriageConfig config, long cursorItem, int filter, bool finished) =>
        Exec("UPDATE triage_sessions SET config=@c,cursor=@u,filter=@f,finished=@d,updated=@t WHERE id=@i",
            ("@c", JsonSerializer.Serialize(config, Json)), ("@u", cursorItem), ("@f", filter), ("@d", finished ? 1 : 0), ("@t", DateTime.UtcNow.Ticks), ("@i", id));

    /// <summary>Forgets a session and its journal. Files are not touched.</summary>
    public void RemoveSession(long id) =>
        Exec("DELETE FROM triage_moves WHERE session_id=@i; DELETE FROM triage_items WHERE session_id=@i; DELETE FROM triage_sessions WHERE id=@i;", ("@i", id));

    // ---------- items ----------
    public List<TriageItem> LoadItems(long session)
    {
        using var c = _db.Open();
        using var cmd = Command(c, "SELECT id,path,rel,category,size,mtime,state,note,dest FROM triage_items WHERE session_id=@s ORDER BY id", ("@s", session));
        using var r = cmd.ExecuteReader(); var list = new List<TriageItem>();
        while (r.Read()) list.Add(new TriageItem
        {
            Id = r.GetInt64(0), Path = r.GetString(1), Relative = r.GetString(2), Category = (FileCategory)r.GetInt32(3), Size = r.GetInt64(4),
            ModifiedUtc = new DateTime(r.GetInt64(5), DateTimeKind.Utc), State = (ItemState)r.GetInt32(6), Note = r.IsDBNull(7) ? null : r.GetString(7), DestName = r.IsDBNull(8) ? null : r.GetString(8),
        });
        return list;
    }

    /// <summary>Inserts new items (Id 0) and updates the others, in one transaction.</summary>
    public void SaveItems(long session, IReadOnlyCollection<TriageItem> items)
    {
        if (items.Count == 0) return;
        using var c = Writer(); using var tx = c.BeginTransaction();
        using var add = Command(c, "INSERT INTO triage_items(session_id,path,rel,category,size,mtime,state,note,dest) VALUES(@s,@p,@r,@c,@z,@m,@t,@n,@d); SELECT last_insert_rowid();");
        using var set = Command(c, "UPDATE triage_items SET path=@p,rel=@r,category=@c,size=@z,mtime=@m,state=@t,note=@n,dest=@d WHERE id=@i");
        add.Transaction = set.Transaction = tx;
        foreach (var it in items)
        {
            var cmd = it.Id == 0 ? add : set;
            cmd.Parameters.Clear();
            Bind(cmd, ("@s", session), ("@i", it.Id), ("@p", it.Path), ("@r", it.Relative), ("@c", (int)it.Category), ("@z", it.Size), ("@m", it.ModifiedUtc.Ticks),
                // a queued move that never reached the journal is simply pending again after a restart
                ("@t", (int)(it.State == ItemState.Queued ? ItemState.Pending : it.State)), ("@n", it.Note), ("@d", it.DestName));
            if (it.Id == 0) it.Id = (long)cmd.ExecuteScalar()!; else cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    // ---------- journal ----------
    public List<TriageMove> LoadMoves(long session)
    {
        using var c = _db.Open();
        using var cmd = Command(c, "SELECT id,item_id,dest,folder,source,target,undo_target,temp,sha,size,mtime,quick,volume,fileid,state,conflict FROM triage_moves WHERE session_id=@s ORDER BY id", ("@s", session));
        using var r = cmd.ExecuteReader(); var list = new List<TriageMove>();
        string? S(int i) => r.IsDBNull(i) ? null : r.GetString(i);
        while (r.Read()) list.Add(new TriageMove
        {
            Id = r.GetInt64(0), ItemId = r.GetInt64(1), DestName = r.GetString(2), Folder = r.GetString(3), Source = r.GetString(4), Target = S(5), UndoTarget = S(6), Temp = S(7), Sha = S(8),
            Stamp = r.IsDBNull(9) ? null : new FileStamp(r.GetInt64(9), new DateTime(r.GetInt64(10), DateTimeKind.Utc), r.GetString(11), unchecked((ulong)r.GetInt64(12)), unchecked((ulong)r.GetInt64(13))),
            State = (MoveState)r.GetInt32(14), Conflict = (ConflictPolicy)r.GetInt32(15),
        });
        return list;
    }

    public void SaveMove(long session, TriageMove m)
    {
        using var c = Writer();
        var p = new (string, object?)[]
        {
            ("@s", session), ("@i", m.Id), ("@item", m.ItemId), ("@d", m.DestName), ("@f", m.Folder), ("@src", m.Source), ("@tg", m.Target), ("@ut", m.UndoTarget), ("@tmp", m.Temp), ("@sha", m.Sha),
            ("@z", m.Stamp?.Size), ("@m", m.Stamp?.ModifiedUtc.Ticks), ("@q", m.Stamp?.Quick), ("@v", m.Stamp == null ? null : unchecked((long)m.Stamp.Volume)), ("@fi", m.Stamp == null ? null : unchecked((long)m.Stamp.FileIndex)),
            ("@st", (int)m.State), ("@c", (int)m.Conflict),
        };
        if (m.Id == 0)
        {
            using var add = Command(c, "INSERT INTO triage_moves(session_id,item_id,dest,folder,source,target,undo_target,temp,sha,size,mtime,quick,volume,fileid,state,conflict) VALUES(@s,@item,@d,@f,@src,@tg,@ut,@tmp,@sha,@z,@m,@q,@v,@fi,@st,@c); SELECT last_insert_rowid();", p);
            m.Id = (long)add.ExecuteScalar()!;
        }
        else
        {
            using var set = Command(c, "UPDATE triage_moves SET target=@tg,undo_target=@ut,temp=@tmp,sha=@sha,size=@z,mtime=@m,quick=@q,volume=@v,fileid=@fi,state=@st WHERE id=@i", p);
            set.ExecuteNonQuery();
        }
    }

    // ---------- plumbing ----------
    private SqliteConnection Writer()
    {
        var c = _db.Open();
        Database.Exec(c, "PRAGMA synchronous=FULL;");
        return c;
    }

    private void Exec(string sql, params (string, object?)[] ps)
    {
        using var c = Writer(); using var cmd = Command(c, sql, ps);
        cmd.ExecuteNonQuery();
    }

    private static SqliteCommand Command(SqliteConnection c, string sql, params (string, object?)[] ps)
    {
        var cmd = c.CreateCommand(); cmd.CommandText = sql;
        Bind(cmd, ps);
        return cmd;
    }

    private static void Bind(SqliteCommand cmd, params (string, object?)[] ps)
    {
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
    }
}
