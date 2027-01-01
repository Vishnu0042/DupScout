using System.Security.AccessControl;
using System.Security.Principal;
using DupScout.Core.Analysis;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;
using DupScout.Core.Search;
using DupScout.Core.Storage;
using Microsoft.Data.Sqlite;

namespace DupScout.Tests.Engine;

/// <summary>First launch / data location / database migration / optional tools missing / access denied.</summary>
[Collection("EmbeddingConfig")]      // process-wide PATH / static config: run alone
public class PlatformRobustnessTests : IDisposable
{
    private readonly TestEnv _e = new(AnalyzerRegistry.Discover());
    public PlatformRobustnessTests() => DupScout.Core.Analysis.Embeddings.EmbeddingConfig.ModelPath = null;
    public void Dispose() => _e.Dispose();

    // ---------- data location: installed vs portable
    [Fact]
    public void Data_folder_resolution_env_override_then_portable_marker_then_local_app_data()
    {
        string baseDir = Path.Combine(_e.Root, "app"); Directory.CreateDirectory(baseDir);
        string local = Path.Combine(_e.Root, "local");
        Assert.Equal(Path.Combine(local, "DupScout"), AppPaths.Resolve(null, baseDir, local));                 // installed app
        File.WriteAllText(Path.Combine(baseDir, AppPaths.PortableMarker), "x");
        Assert.Equal(Path.Combine(baseDir, "data"), AppPaths.Resolve("", baseDir, local));                     // portable ZIP
        Assert.Equal(@"X:\override", AppPaths.Resolve(@"X:\override", baseDir, local));                        // explicit override wins
    }

    // ---------- first launch and database migration
    [Fact]
    public void First_launch_creates_a_current_schema_database_and_reopening_keeps_it()
    {
        var path = Path.Combine(_e.Root, "fresh", "dupscout.db");
        var db = new Database(path);
        using (var c = db.Open())
        {
            Assert.Equal(5L, Convert.ToInt64(Database.Scalar(c, "PRAGMA user_version")));
            foreach (var t in new[] { "scans", "files", "features", "groups", "group_members", "quarantine_ops", "quarantine_items", "ref_searches", "ref_matches" })
                Assert.Equal(1L, Convert.ToInt64(Database.Scalar(c, $"SELECT count(*) FROM sqlite_master WHERE type='table' AND name='{t}'")));
        }
        Assert.False(db.RecoveredFromCorruption);
        SqliteConnection.ClearAllPools();
        Assert.False(new Database(path).RecoveredFromCorruption);
    }

    [Fact]
    public void Database_from_version_1_is_migrated_to_2_without_losing_data()
    {
        var path = Path.Combine(_e.Root, "v1", "dupscout.db");
        var db = new Database(path);
        using (var c = db.Open())      // turn it into what version 1.0.0 left on disk: no reference-search tables, user_version 1, some rows
        {
            Database.Exec(c, "DROP TABLE ref_matches; DROP TABLE ref_searches; PRAGMA user_version=1;");
            Database.Exec(c, "INSERT INTO files(path,size,ext,category) VALUES('C:\\old\\a.jpg',123,'.jpg',1); INSERT INTO scans(started_utc,status,roots,options) VALUES(1,'Completed','C:\\old','{}');");
        }
        SqliteConnection.ClearAllPools();
        var migrated = new Database(path);
        Assert.False(migrated.RecoveredFromCorruption);
        using var c2 = migrated.Open();
        Assert.Equal(5L, Convert.ToInt64(Database.Scalar(c2, "PRAGMA user_version")));
        Assert.Equal(1L, Convert.ToInt64(Database.Scalar(c2, "SELECT count(*) FROM files WHERE path='C:\\old\\a.jpg'")));
        Assert.Equal(1L, Convert.ToInt64(Database.Scalar(c2, "SELECT count(*) FROM scans")));
        Assert.Equal(0L, Convert.ToInt64(Database.Scalar(c2, "SELECT count(*) FROM ref_searches")));            // new table exists and is usable
    }

    // ---------- optional FFmpeg missing
    [Fact]
    public async Task Without_ffmpeg_a_media_reference_still_finds_exact_copies_and_says_that_similarity_is_unavailable()
    {
        var data = TestEnv.Bytes(77, 40_000);
        var reference = Path.Combine(_e.Root, "ref.mp3"); File.WriteAllBytes(reference, data);
        _e.Write("lib/copy-of-song.mp3", data); _e.Write("lib/other.mp3", TestEnv.Bytes(78, 40_000));
        var svc = new ReferenceSearchService(_e.Store, NullLog.Instance, new ToolLocator(Path.Combine(_e.Root, "no-tools"), usePath: false), AnalyzerRegistry.Discover());
        var opts = new ReferenceSearchOptions { ReferencePath = reference, Roots = { Path.Combine(_e.Files, "lib") } };
        var r = await svc.RunAsync(opts, null, null, default);
        var m = Assert.Single(r.Matches);
        Assert.Equal(MatchClass.ExactBinary, m.Class);
        Assert.Equal("copy-of-song.mp3", m.File.Name);
        var info = await svc.DescribeAsync(reference, default);
        Assert.False(string.IsNullOrWhiteSpace(info.AnalysisSupport));
        Assert.Contains(info.Warnings, w => w.Contains("ffmpeg", StringComparison.OrdinalIgnoreCase));    // the page tells the user what is missing
    }

    // ---------- access denied
    [Fact]
    public async Task A_folder_the_user_may_not_read_is_skipped_without_failing_the_search()
    {
        var data = TestEnv.Bytes(90, 20_000);
        var reference = Path.Combine(_e.Root, "ref.bin"); File.WriteAllBytes(reference, data);
        _e.Write("open/copy.bin", data); _e.Write("locked/hidden-copy.bin", data);
        var locked = new DirectoryInfo(Path.Combine(_e.Files, "locked"));
        var me = WindowsIdentity.GetCurrent().User!;
        var deny = new FileSystemAccessRule(me, FileSystemRights.ListDirectory | FileSystemRights.ReadData | FileSystemRights.Traverse, AccessControlType.Deny);
        var sec = locked.GetAccessControl(); sec.AddAccessRule(deny); locked.SetAccessControl(sec);
        try
        {
            var svc = new ReferenceSearchService(_e.Store, NullLog.Instance, new ToolLocator(), AnalyzerRegistry.Discover());
            var r = await svc.RunAsync(new ReferenceSearchOptions { ReferencePath = reference, Roots = { _e.Files } }, null, null, default);
            Assert.Contains(r.Matches, m => m.File.Name == "copy.bin" && m.Class == MatchClass.ExactBinary);
            Assert.DoesNotContain(r.Matches, m => m.File.Name == "hidden-copy.bin");        // could not be read: not claimed, not crashed
        }
        finally { sec = locked.GetAccessControl(); sec.RemoveAccessRule(deny); locked.SetAccessControl(sec); }   // always give access back so the temp folder can be removed
    }
}
