using System.Security.Cryptography;
using DupScout.Core.Analysis;
using DupScout.Core.Ai;
using DupScout.Core.Ai.Faces;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;
using DupScout.Core.Storage;
using Microsoft.Data.Sqlite;
using static DupScout.Tests.Safety.OldDatabases;

namespace DupScout.Tests.Safety;

/// <summary>
/// 5.1.1 security / data-migration review: every earlier database generation opens without losing a row, the user's person corrections survive, a database that cannot be migrated
/// (newer, read-only, locked, damaged, a failing step) is left exactly as it was, and two windows starting together do not break each other.
/// </summary>
public sealed class MigrationSafetyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "dupscout-mig-" + Guid.NewGuid().ToString("N")[..10]);
    public MigrationSafetyTests() => Directory.CreateDirectory(_root);
    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal); Directory.Delete(_root, true); } catch { }
    }
    string P(params string[] parts) => Path.Combine(new[] { _root }.Concat(parts).ToArray());

    sealed class Capture : ILog
    {
        public readonly List<string> Lines = new();
        public void Info(string m) { lock (Lines) Lines.Add("INF " + m); }
        public void Warn(string m) { lock (Lines) Lines.Add("WRN " + m); }
        public void Error(string m, Exception? ex = null) { lock (Lines) Lines.Add("ERR " + m + ex); }
    }

    static readonly string[] CurrentTables = { "scans", "files", "features", "groups", "group_members", "quarantine_ops", "quarantine_items", "ref_searches", "ref_matches", "collections", "collection_items", "pair_verdicts" };

    // ---------------------------------------------------------------- every earlier layout

    [Theory]
    [InlineData(1, OldDatabases.PeopleLayout.None)]
    [InlineData(2, OldDatabases.PeopleLayout.None)]
    [InlineData(3, OldDatabases.PeopleLayout.None)]
    [InlineData(4, OldDatabases.PeopleLayout.None)]
    [InlineData(4, OldDatabases.PeopleLayout.Dev50)]       // a development build of 5.0 (people tables before schema 5)
    [InlineData(5, OldDatabases.PeopleLayout.None)]
    [InlineData(5, OldDatabases.PeopleLayout.Release50)]   // 5.0.0 as shipped
    public void Every_earlier_database_layout_migrates_without_losing_or_changing_a_row(int version, OldDatabases.PeopleLayout people)
    {
        var path = P($"v{version}-{people}", "dupscout.db"); Create(path, version, people);
        var before = Dump(path); var log = new Capture();
        var db = new Database(path, log);
        Assert.False(db.RecoveredFromCorruption);
        Store? store = null;
        if (people != OldDatabases.PeopleLayout.None) { store = new Store(db); Assert.NotEmpty(store.LoadFaceLinks()); Assert.NotEmpty(store.LoadFaceRejects()); store.Dispose(); }
        SqliteConnection.ClearAllPools();

        var after = Dump(path, before);                                   // only the columns the old layout had: nothing there may differ
        foreach (var (table, dump) in before) Assert.Equal(dump.Rows, after[table].Rows);
        Assert.Equal(5L, UserVersion(path));
        Assert.Equal("ok", IntegrityCheck(path));
        Assert.Equal(0, ForeignKeyViolations(path));
        var tables = Dump(path).Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var t in CurrentTables) Assert.Contains(t, tables);
        Assert.Equal(1L, Convert.ToInt64(Scalar(path, "SELECT count(*) FROM sqlite_master WHERE type='index' AND name='features_kind'")));

        // a safety copy of the oldest state exists for every real upgrade, holds the old rows and the old version, and is not touched by later opens
        string bak = path + ".bak-v" + version;
        if (version < 5) { Assert.True(File.Exists(bak), "no safety copy " + bak); Assert.Equal(version, UserVersion(bak)); Assert.Equal("ok", IntegrityCheck(bak)); foreach (var (table, dump) in before) if (!table.StartsWith("people") && !table.StartsWith("face_")) Assert.Equal(dump.Rows, Dump(bak, before)[table].Rows); }
        else if (people != OldDatabases.PeopleLayout.None) { var pb = path + ".bak-v5-people"; Assert.True(File.Exists(pb)); foreach (var (table, dump) in before) Assert.Equal(dump.Rows, Dump(pb, before)[table].Rows); }
        else Assert.False(File.Exists(bak));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.partial"));

        var stamp = File.Exists(bak) ? File.GetLastWriteTimeUtc(bak) : default;
        new Database(path, log); SqliteConnection.ClearAllPools();           // idempotent: opening again changes nothing
        Assert.Equal(5L, UserVersion(path));
        if (File.Exists(bak)) Assert.Equal(stamp, File.GetLastWriteTimeUtc(bak));
        Assert.True(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.bak-*").Length <= 2);   // bounded: one per old version (plus one for the people columns)
    }

    static object? Scalar(string path, string sql) { using var c = new SqliteConnection($"Data Source={path};Pooling=False"); c.Open(); using var cmd = c.CreateCommand(); cmd.CommandText = sql; return cmd.ExecuteScalar(); }

    [Fact]
    public void A_development_layout_of_rejections_without_a_face_centre_is_repaired_and_the_row_kept()
    {
        var path = P("dev", "dupscout.db"); Create(path, 5, PeopleLayout.Dev50);
        using var s = new Store(new Database(path));
        var r = Assert.Single(s.LoadFaceRejects());                        // used to throw "no such column: cx"
        Assert.Equal(@"C:\lib\b.jpg", r.Path); Assert.Equal(1, r.Index); Assert.Equal(1, r.PersonId); Assert.Equal(0f, r.Cx); Assert.Null(r.Sig);
        s.AddFaceReject(@"C:\lib\q.jpg", 0, .3f, .4f, 3, "9:abc"); Assert.Equal(2, s.LoadFaceRejects().Count);
    }

    // ---------------------------------------------------------------- real copies of the fixtures on this machine

    public static IEnumerable<object[]> DiskFixtures() => new[]
    {
        new object[] { "qa-v4-with-dev-people", @"C:\dev\dupscout-v5\qa-data" },
        new object[] { "qa2-v5.0", @"C:\dev\dupscout-v5\qa2-data" },
        new object[] { "qa3-v5.0-with-rejects", @"C:\dev\dupscout-v5\qa3-data" },
        new object[] { "qa4-v5.0", @"C:\dev\dupscout-v5\qa4-data" },
        new object[] { "mig-v5.0-2605-files", @"C:\dev\dupscout-v5\mig-data" },
        new object[] { "v4-c-data-quarantine-ops", @"C:\dev\dupscout-v4\c-data" },
        new object[] { "v4-repro", @"C:\dev\dupscout-v4\repro-data" },
        new object[] { "v4-empty", @"C:\dev\dupscout-v4\pkg-s1-data" },
    };

    [SkippableTheory]
    [MemberData(nameof(DiskFixtures))]
    public void Copies_of_real_earlier_databases_open_with_every_row_and_every_person_correction(string name, string dir)
    {
        Skip.IfNot(File.Exists(Path.Combine(dir, "dupscout.db")), "fixture not on this machine: " + dir);
        var path = CopyFixture(dir, P(name));
        long oldVersion = UserVersion(path); var before = Dump(path);
        var db = new Database(path); Assert.False(db.RecoveredFromCorruption);
        int links = 0, rejects = 0, people = 0;
        if (before.ContainsKey("face_links")) { using var s = new Store(db); links = s.LoadFaceLinks().Count; rejects = s.LoadFaceRejects().Count; people = s.ListPeopleRows().Count; }
        SqliteConnection.ClearAllPools();
        var after = Dump(path, before);
        foreach (var (table, dump) in before) Assert.True(dump.Rows.SequenceEqual(after[table].Rows), $"{name}: rows of {table} changed by the migration");
        if (before.ContainsKey("face_links")) { Assert.Equal(before["face_links"].Rows.Count, links); Assert.Equal(before["face_rejects"].Rows.Count, rejects); Assert.Equal(before["people"].Rows.Count, people); }
        Assert.Equal(5L, UserVersion(path)); Assert.Equal("ok", IntegrityCheck(path)); Assert.Equal(0, ForeignKeyViolations(path));
        if (oldVersion < 5) { Assert.True(File.Exists(path + ".bak-v" + oldVersion)); Assert.Equal(oldVersion, UserVersion(path + ".bak-v" + oldVersion)); }
        // the original fixture was only read: still the old version
        Assert.Equal(oldVersion, UserVersion(CopyFixture(dir, P(name + "-recheck"))));
    }

    [SkippableFact]
    public void A_copy_of_the_real_18_thousand_photo_4x_database_migrates_with_every_row()   // opt-in: 164 MB (set DUPSCOUT_BIGFIXTURES=1); counts only, no path is ever printed
    {
        Skip.IfNot(Environment.GetEnvironmentVariable("DUPSCOUT_BIGFIXTURES") == "1", "set DUPSCOUT_BIGFIXTURES=1");
        var dir = @"C:\dev\dupscout-v4\realscan-db"; Skip.IfNot(File.Exists(Path.Combine(dir, "dupscout.db")), "fixture missing");
        var path = CopyFixture(dir, P("real"));
        var counts = Counts(path); var v = UserVersion(path);
        var sw = System.Diagnostics.Stopwatch.StartNew(); var db = new Database(path); sw.Stop();
        SqliteConnection.ClearAllPools();
        foreach (var (t, n) in counts) Assert.Equal(n, Counts(path)[t]);
        Assert.Equal(5L, UserVersion(path)); Assert.Equal("ok", IntegrityCheck(path)); Assert.True(File.Exists(path + ".bak-v" + v));
        Assert.Equal(counts["files"], Counts(path + ".bak-v" + v)["files"]);
        Console.WriteLine($"real 4.x database: {counts["files"]} files, {new FileInfo(path).Length >> 20} MB, open+backup+migrate {sw.Elapsed.TotalSeconds:0.0} s");
    }
    static Dictionary<string, long> Counts(string path)
    {
        var d = new Dictionary<string, long>(); using var c = new SqliteConnection($"Data Source={path};Pooling=False"); c.Open();
        var names = new List<string>(); using (var q = c.CreateCommand()) { q.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%'"; using var r = q.ExecuteReader(); while (r.Read()) names.Add(r.GetString(0)); }
        foreach (var n in names) { using var q = c.CreateCommand(); q.CommandText = $"SELECT count(*) FROM {n}"; d[n] = Convert.ToInt64(q.ExecuteScalar()); }
        return d;
    }

    // ---------------------------------------------------------------- person corrections survive migration and a rebuild

    static float[] Unit(Random r) { var v = new float[FaceBlob.Dim]; for (int i = 0; i < v.Length; i++) v[i] = (float)(r.NextDouble() * 2 - 1); return Norm(v); }
    static float[] Norm(float[] v) { double s = 0; foreach (var x in v) s += (double)x * x; var k = (float)(1 / Math.Sqrt(s)); return v.Select(x => x * k).ToArray(); }
    static float[] Near(float[] c, Random r, double noise) => Norm(c.Select(x => x + (float)((r.NextDouble() * 2 - 1) * noise)).ToArray());
    static FaceRecord Face(float[] emb, float cx = .5f, float cy = .5f) => new(.95f, cx - .1f, cy - .1f, .2f, .2f, new float[] { cx - .05f, cy - .03f, cx + .05f, cy - .03f, cx, cy, cx - .04f, cy + .05f, cx + .04f, cy + .05f }, 90, 80, emb);

    [Fact]
    public void Names_confirmations_exclusions_rejections_and_hidden_groups_of_a_5_0_database_survive_the_upgrade_and_a_rebuild()
    {
        // face templates are written with the production DPAPI encryption (this test must not touch the static switch: PrivacyTests asserts it is on)
        try
        {
            var path = P("people", "dupscout.db"); var roots = new List<string> { @"C:\lib" };
            long anna, bob; List<FaceLink> linksBefore; List<FaceReject> rejectsBefore; List<PersonRow> peopleBefore;
            var db = new Database(path); using (var s = new Store(db))
            {
                var r = new Random(7); var centres = Enumerable.Range(0, 3).Select(_ => Unit(r)).ToArray();
                for (int p = 0; p < 3; p++) for (int k = 0; k < 6; k++)
                {
                    var f = new FileRecord { QuickHash = $"q{p}{k}", Path = $@"C:\lib\p{p}_{k}.jpg", Size = 100, Extension = ".jpg", Category = FileCategory.Image, ModifiedUtc = DateTime.UtcNow, CreatedUtc = DateTime.UtcNow };
                    s.UpsertFiles(new[] { f }, 0, touchScan: false); f.QuickHash = $"q{p}{k}"; s.SaveHashes(new[] { f });
                    s.PutFeatures(new[] { (f.Id, AiKinds.People, 1, 100L, f.ModifiedUtc.Ticks, (string?)"q", FaceBlob.Write(new[] { Face(Near(centres[p], r, .06)) }), (FileMeta?)null) });
                }
                var svc = new PeopleService(s, NullLog.Instance); svc.Rebuild(roots);
                PersonItem Of(string stem) => svc.People(roots).Single(x => svc.FacesOf(roots, x.Id).All(f => f.Path.Contains(stem)));
                anna = Of(@"\p0_").Id; bob = Of(@"\p1_").Id; var third = Of(@"\p2_").Id;
                svc.Rename(roots, anna, "Anna"); svc.Rename(roots, bob, "Bob"); svc.Hide(third, true);                                  // names (user links lock the groups) and a hidden group
                svc.Remove(roots, svc.FacesOf(roots, anna).First(f => f.Path.EndsWith("p0_0.jpg")), anna);                               // "not this person" (a rejection)
                svc.Exclude(svc.FacesOf(roots, bob).First(f => f.Path.EndsWith("p1_1.jpg")));                                            // "not a face"
                linksBefore = s.LoadFaceLinks(); rejectsBefore = s.LoadFaceRejects(); peopleBefore = s.ListPeopleRows();
                Assert.Contains(linksBefore, l => l.Source == LinkSource.User); Assert.Contains(linksBefore, l => l.Source == LinkSource.Excluded); Assert.NotEmpty(rejectsBefore); Assert.Contains(peopleBefore, x => x.Hidden);
            }
            SqliteConnection.ClearAllPools();
            // turn the signature columns back into what 5.0.0 had (they hold values written by 5.1 code)
            using (var c = new SqliteConnection($"Data Source={path};Pooling=False")) { c.Open(); foreach (var sql in new[] { "ALTER TABLE face_links DROP COLUMN csig", "ALTER TABLE face_rejects DROP COLUMN csig" }) { using var cmd = c.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); } }
            SqliteConnection.ClearAllPools();
            var rawBefore = Dump(path);

            var db2 = new Database(path); using (var s = new Store(db2))                       // "5.1 opens the 5.0 database"
            {
                var links = s.LoadFaceLinks(); var rejects = s.LoadFaceRejects(); var people = s.ListPeopleRows();
                Assert.Equal(linksBefore.Count, links.Count); Assert.Equal(rejectsBefore.Count, rejects.Count);
                Assert.Equal(peopleBefore.Select(x => (x.Id, x.Name, x.Hidden)), people.Select(x => (x.Id, x.Name, x.Hidden)));
                Assert.All(links, l => Assert.Null(l.Sig)); Assert.All(rejects, r => Assert.Null(r.Sig));
                foreach (var l in linksBefore) Assert.Contains(links, x => x.Path == l.Path && x.Index == l.Index && x.PersonId == l.PersonId && x.Source == l.Source);
                var svc = new PeopleService(s, NullLog.Instance); svc.Rebuild(roots);              // and a rebuild keeps every decision
                var after = svc.People(roots, includeHidden: true);
                Assert.Equal(anna, after.Single(x => x.Name == "Anna").Id); Assert.Equal(bob, after.Single(x => x.Name == "Bob").Id);
                Assert.True(after.Single(x => x.Hidden).Faces > 0);
                Assert.DoesNotContain(svc.FacesOf(roots, anna).Select(f => f.Path), p => p.EndsWith("p0_0.jpg"));       // the rejected face never rejoins
                Assert.Contains(svc.Excluded(roots), f => f.Path.EndsWith("p1_1.jpg"));
                Assert.Equal(rejectsBefore.Count, s.LoadFaceRejects().Count);
                Assert.Contains(s.LoadFaceLinks(), l => l.Source == LinkSource.User && l.Sig != null);        // decisions gained their signature
            }
            SqliteConnection.ClearAllPools();
            foreach (var (t, d) in rawBefore) if (t != "face_links" && t != "face_rejects" && t != "features" && t != "people_meta") Assert.Equal(d.Rows, Dump(path, rawBefore)[t].Rows);      // people_meta: the decisions generation counter moves with every write by design
            Assert.True(File.Exists(path + ".bak-v5-people"));
        }
        finally { }
    }

    // ---------------------------------------------------------------- pair-verdict cache across upgrades

    [Fact]
    public void Cached_verdicts_survive_the_upgrade_and_reopening_and_are_dropped_only_when_the_engine_number_changes()
    {
        var path = P("pv", "dupscout.db"); Create(path, 5);
        for (int i = 0; i < 2; i++) { new Database(path); SqliteConnection.ClearAllPools(); }          // plain reopen: no schema change, so nothing is invalidated
        using var s = new Store(new Database(path));
        var stamp = new FileStamp(100, 5, "q1");
        var wanted = new Dictionary<(long A, long B), (FileStamp A, FileStamp B)> { [(1, 2)] = (stamp, stamp) };
        Assert.Single(s.Load("image", 3, wanted));                                                       // the row written by "5.0" is reused
        Assert.Empty(s.Load("image", 4, wanted));                                                        // another engine number never reuses it
        s.Maintain("image", 3, new[] { (1L, 2L) }, 1000); Assert.Equal(1, s.CountPairVerdicts("image"));   // same engine: kept
        s.Maintain("image", 4, Array.Empty<(long, long)>(), 1000); Assert.Equal(0, s.CountPairVerdicts("image"));   // new engine: old rows removed
    }

    // ---------------------------------------------------------------- a migration that cannot happen leaves the database alone

    [Fact]
    public void A_database_from_a_newer_version_is_refused_with_a_clear_message_and_left_byte_for_byte_alone()
    {
        var path = P("newer", "dupscout.db"); Create(path, 5);
        using (var c = new SqliteConnection($"Data Source={path};Pooling=False")) { c.Open(); using var cmd = c.CreateCommand(); cmd.CommandText = "PRAGMA user_version=9"; cmd.ExecuteNonQuery(); }
        SqliteConnection.ClearAllPools();
        var sha = Sha(path);
        var ex = Assert.Throws<DatabaseOpenException>(() => new Database(path));
        Assert.Equal(DatabaseProblem.TooNew, ex.Problem);
        Assert.Contains("newer version of DupScout", ex.Message); Assert.Contains("not opened or changed", ex.Message);
        SqliteConnection.ClearAllPools();
        Assert.Equal(sha, Sha(path)); Assert.Equal(9L, UserVersion(path));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.corrupt-*")); Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.bak-*"));
    }

    [Fact]
    public void A_read_only_database_stops_start_up_with_a_clear_message_and_is_neither_moved_nor_changed()
    {
        var path = P("ro", "dupscout.db"); Create(path, 4);
        var sha = Sha(path); File.SetAttributes(path, FileAttributes.ReadOnly);
        try
        {
            var ex = Assert.Throws<DatabaseOpenException>(() => new Database(path));
            Assert.Contains("dupscout.db", ex.Message);
            Assert.True(ex.Problem is DatabaseProblem.Unreadable or DatabaseProblem.MigrationFailed, ex.Problem.ToString());
            Assert.Contains("not changed", ex.Message);
        }
        finally { SqliteConnection.ClearAllPools(); File.SetAttributes(path, FileAttributes.Normal); }
        Assert.Equal(sha, Sha(path)); Assert.Equal(4L, UserVersion(path)); Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.corrupt-*"));
        new Database(path); SqliteConnection.ClearAllPools(); Assert.Equal(5L, UserVersion(path));      // writable again: migrates, rows intact
        Assert.Equal(3L, Convert.ToInt64(Scalar(path, "SELECT count(*) FROM files")));
    }

    [Fact]
    public void A_database_held_by_another_connection_is_not_mistaken_for_damage_and_is_not_moved_away()
    {
        var path = P("busy", "dupscout.db"); Create(path, 5); new Database(path); SqliteConnection.ClearAllPools();
        var sha = Sha(path);
        using var holder = new SqliteConnection($"Data Source={path};Pooling=False"); holder.Open();
        void X(string sql) { using var c = holder.CreateCommand(); c.CommandText = sql; c.ExecuteNonQuery(); }
        X("PRAGMA locking_mode=EXCLUSIVE"); X("BEGIN EXCLUSIVE"); X("INSERT INTO scans(started_utc,status,roots,options) VALUES(1,'Running','x','{}')");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var ex = Assert.Throws<DatabaseOpenException>(() => new Database(path, null, busyTimeoutSeconds: 1));
        Assert.Equal(DatabaseProblem.Busy, ex.Problem); Assert.Contains("in use", ex.Message);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(20), "gave up after " + sw.Elapsed);
        Assert.True(File.Exists(path)); Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.corrupt-*"));      // used to be moved aside as "corrupt" after the lock timeout
        X("ROLLBACK"); holder.Close(); SqliteConnection.ClearAllPools();
        Assert.Equal(sha, Sha(path));
        var db = new Database(path); Assert.False(db.RecoveredFromCorruption);
        using (var c = db.Open()) Assert.Equal(2L, Convert.ToInt64(Database.Scalar(c, "SELECT count(*) FROM scans")));
    }

    [Fact]
    public void A_failing_step_in_the_middle_of_an_old_migration_rolls_back_keeps_the_safety_copy_and_a_retry_works()
    {
        var path = P("fail", "dupscout.db"); Create(path, 1);
        using (var c = new SqliteConnection($"Data Source={path};Pooling=False")) { c.Open(); using var cmd = c.CreateCommand(); cmd.CommandText = "CREATE INDEX ref_matches_file ON files(ext)"; cmd.ExecuteNonQuery(); }   // sabotage: the last statement of the v2 step collides with this name
        var before = Dump(path);
        var ex = Assert.Throws<DatabaseOpenException>(() => new Database(path));
        Assert.Equal(DatabaseProblem.MigrationFailed, ex.Problem); Assert.Contains("rolled back", ex.Message);
        SqliteConnection.ClearAllPools();
        Assert.Equal(1L, UserVersion(path));
        Assert.Equal(0L, Convert.ToInt64(Scalar(path, "SELECT count(*) FROM sqlite_master WHERE name IN ('ref_searches','ref_matches','collections','pair_verdicts')")));   // not even the first half of the step
        foreach (var (t, d) in before) Assert.Equal(d.Rows, Dump(path, before)[t].Rows);
        Assert.True(File.Exists(path + ".bak-v1")); Assert.Equal(1L, UserVersion(path + ".bak-v1"));
        using (var c = new SqliteConnection($"Data Source={path};Pooling=False")) { c.Open(); using var cmd = c.CreateCommand(); cmd.CommandText = "DROP INDEX ref_matches_file"; cmd.ExecuteNonQuery(); }
        new Database(path); SqliteConnection.ClearAllPools();
        Assert.Equal(5L, UserVersion(path)); foreach (var (t, d) in before) if (t != "scans") Assert.Equal(d.Rows, Dump(path, before)[t].Rows);
    }

    [Fact]
    public void A_truncated_database_is_set_aside_intact_and_a_fresh_one_takes_its_place()
    {
        var path = P("trunc", "dupscout.db"); long len;
        var db = new Database(path); using (var s = new Store(db))
        {
            var batch = Enumerable.Range(0, 800).Select(i => new FileRecord { Path = $@"C:\lib\f{i}.jpg", Size = 100 + i, Extension = ".jpg", Category = FileCategory.Image, ModifiedUtc = DateTime.UtcNow, CreatedUtc = DateTime.UtcNow }).ToList();
            s.UpsertFiles(batch, 0, touchScan: false);
            s.PutFeatures(batch.Select(f => (f.Id, "image", 1, f.Size, 1L, (string?)"q", new byte[2000], (FileMeta?)null)).ToArray());
        }
        SqliteConnection.ClearAllPools();
        using (var fs = new FileStream(path, FileMode.Open)) { len = fs.Length * 6 / 10 + 123; fs.SetLength(len); }
        var shaTruncated = Sha(path);
        var log = new Capture(); var fresh = new Database(path, log);
        Assert.True(fresh.RecoveredFromCorruption);
        var aside = Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!, "dupscout.db.corrupt-*"));
        Assert.Equal(len, new FileInfo(aside).Length); Assert.Equal(shaTruncated, Sha(aside));            // the damaged file is kept, not deleted or rewritten
        Assert.Contains(log.Lines, l => l.StartsWith("ERR Database failed integrity check"));
        using (var c = fresh.Open()) { Assert.Equal(5L, Convert.ToInt64(Database.Scalar(c, "PRAGMA user_version"))); Assert.Equal(0L, Convert.ToInt64(Database.Scalar(c, "SELECT count(*) FROM files"))); }
    }

    [Fact]
    public void A_file_that_is_not_a_database_is_set_aside_and_an_empty_file_is_just_a_new_database()
    {
        var junk = P("junk", "dupscout.db"); Directory.CreateDirectory(Path.GetDirectoryName(junk)!); File.WriteAllBytes(junk, Enumerable.Range(0, 5000).Select(i => (byte)(i * 31)).ToArray());
        var sha = Sha(junk); var db = new Database(junk);
        Assert.True(db.RecoveredFromCorruption); Assert.Equal(sha, Sha(Assert.Single(Directory.GetFiles(Path.GetDirectoryName(junk)!, "*.corrupt-*"))));
        var empty = P("empty", "dupscout.db"); Directory.CreateDirectory(Path.GetDirectoryName(empty)!); File.WriteAllBytes(empty, Array.Empty<byte>());
        Assert.False(new Database(empty).RecoveredFromCorruption); SqliteConnection.ClearAllPools(); Assert.Equal(5L, UserVersion(empty));
    }

    // ---------------------------------------------------------------- two windows at once

    [Fact]
    public void Two_windows_starting_at_the_same_moment_on_an_old_database_both_start_and_the_data_is_migrated_once()
    {
        for (int round = 0; round < 12; round++)
        {
            int version = round % 2 == 0 ? 1 : 4;
            var path = P("race" + round, "dupscout.db"); Create(path, version, version == 4 ? OldDatabases.PeopleLayout.None : OldDatabases.PeopleLayout.None);
            var before = Dump(path);
            using var gate = new Barrier(2); var errors = new List<Exception>();
            var threads = Enumerable.Range(0, 2).Select(_ => new Thread(() => { try { gate.SignalAndWait(); new Database(path); } catch (Exception e) { lock (errors) errors.Add(e); } })).ToList();
            threads.ForEach(t => t.Start()); threads.ForEach(t => t.Join());
            Assert.True(errors.Count == 0, $"round {round} (v{version}): " + string.Join(" | ", errors.Select(e => e.GetType().Name + ": " + e.Message)));
            SqliteConnection.ClearAllPools();
            Assert.Equal(5L, UserVersion(path)); Assert.Equal("ok", IntegrityCheck(path));
            foreach (var (t, d) in before) Assert.Equal(d.Rows, Dump(path, before)[t].Rows);
        }
    }

    [Fact]
    public void Two_windows_adding_the_people_columns_at_the_same_moment_do_not_fail_with_duplicate_column()
    {
        for (int round = 0; round < 12; round++)
        {
            var path = P("cols" + round, "dupscout.db"); Create(path, 5, OldDatabases.PeopleLayout.Release50);
            SqliteConnection.ClearAllPools();
            var dbs = new[] { new Database(path), new Database(path) }; var stores = dbs.Select(d => new Store(d)).ToArray();
            using var gate = new Barrier(2); var errors = new List<Exception>(); int[] counts = new int[2];
            var threads = Enumerable.Range(0, 2).Select(i => new Thread(() => { try { gate.SignalAndWait(); counts[i] = stores[i].LoadFaceLinks().Count; } catch (Exception e) { lock (errors) errors.Add(e); } })).ToList();
            threads.ForEach(t => t.Start()); threads.ForEach(t => t.Join());
            Assert.True(errors.Count == 0, $"round {round}: " + string.Join(" | ", errors.Select(e => e.Message)));
            Assert.Equal(new[] { 4, 4 }, counts);
            foreach (var s in stores) s.Dispose();
            SqliteConnection.ClearAllPools();
        }
    }

    // ---------------------------------------------------------------- WAL / SHM

    [Fact]
    public void A_database_copied_while_in_use_replays_its_wal_and_survives_a_missing_shm_and_a_damaged_wal()
    {
        var src = P("wal-src", "dupscout.db");
        var db = new Database(src); using var store = new Store(db);
        store.CreatePersonRow("Committed in the log");                                                 // committed, but probably still only in the -wal file
        Assert.True(File.Exists(src + "-wal") && new FileInfo(src + "-wal").Length > 0, "expected an unflushed WAL");

        string Copy(string name, bool shm = true, bool wal = true)
        {
            var d = P(name); Directory.CreateDirectory(d); var dst = Path.Combine(d, "dupscout.db"); CopyFixture(Path.GetDirectoryName(src)!, d);
            if (!shm && File.Exists(dst + "-shm")) File.Delete(dst + "-shm"); if (!wal && File.Exists(dst + "-wal")) File.Delete(dst + "-wal");
            return dst;
        }
        // like a crash: the copy has the main file and the log of a database whose owner never closed it
        var a = Copy("wal-a"); using (var s = new Store(new Database(a))) Assert.Contains(s.ListPeopleRows(), x => x.Name == "Committed in the log");
        var b = Copy("wal-b", shm: false); using (var s = new Store(new Database(b))) Assert.Contains(s.ListPeopleRows(), x => x.Name == "Committed in the log");     // the shared-memory index is rebuilt
        var c = Copy("wal-c", wal: false); using (var s = new Store(new Database(c))) { Assert.False(new Database(c).RecoveredFromCorruption); s.ListPeopleRows(); }   // lost log: the last changes are gone, the database is not
        var d2 = Copy("wal-d"); File.WriteAllBytes(d2 + "-wal", Enumerable.Range(0, 4096).Select(i => (byte)(i * 7)).ToArray());
        var dd = new Database(d2); Assert.False(dd.RecoveredFromCorruption); using (var s = new Store(dd)) s.ListPeopleRows();                                     // a garbage log is ignored, never replayed
        SqliteConnection.ClearAllPools();
    }
}
