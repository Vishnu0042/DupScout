using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using DupScout.App.Shell.Logic;
using DupScout.Core.Ai;
using DupScout.Core.Analysis;
using DupScout.Core.Analysis.Images;
using DupScout.Core.Compare;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;
using DupScout.Core.Scanning;
using DupScout.Core.Storage;
using DupScout.Tests.Ai;
using DupScout.Tests.Engine;
using DupScout.Tests.Images;
using Microsoft.Data.Sqlite;

namespace DupScout.Tests.Safety;

/// <summary>Security findings in the model, picture, database, schedule and installer code (numbers are those of the 2027-01 scan report). Generated files in temp folders only.</summary>
public sealed class ServiceFindingsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "dupscout-svc-" + Guid.NewGuid().ToString("N")[..10]);
    private readonly List<string> _junctions = new();
    public ServiceFindingsTests() => Directory.CreateDirectory(_root);
    public void Dispose()
    {
        foreach (var j in _junctions) if (Directory.Exists(j)) try { Directory.Delete(j, false); } catch { }      // the link only, never its target
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, true); } catch { }
    }

    string P(params string[] parts) => Path.Combine(new[] { _root }.Concat(parts).ToArray());
    string Make(string rel, byte[] data) { var p = P(rel); Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllBytes(p, data); return p; }
    static string RepoRoot() { var d = new DirectoryInfo(AppContext.BaseDirectory); while (d != null && !File.Exists(Path.Combine(d.FullName, "DupScout.sln"))) d = d.Parent; return d!.FullName; }
    static void Mklink(string flag, string link, string target)
    {
        var psi = new ProcessStartInfo("cmd.exe", $"/c mklink {flag} \"{link}\" \"{target}\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        using var p = Process.Start(psi)!; p.StandardOutput.ReadToEnd(); p.StandardError.ReadToEnd(); p.WaitForExit();
        Assert.True(p.ExitCode == 0, "could not create the link used by the test");
    }
    void Junction(string link, string target) { Mklink("/J", link, target); _junctions.Add(link); }
    static void FileSymlink(string link, string target)
    {
        try { File.CreateSymbolicLink(link, target); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Skip.If(true, "this account may not create file symbolic links"); }
    }

    static ModelInfo Fake(string id, byte[] data, string url = "https://huggingface.co/x") => new(id, "Fake", ModelRole.Faces, "x", "x", "v1", "MIT", "", "local", 1, 0, "",
        new[] { new ModelFile("m.onnx", url, data.Length, Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant()) });

    // ---------------- F70: importing a model folder never follows a link ----------------

    [Fact]
    public void Import_refuses_a_chosen_folder_that_is_a_link()
    {
        var data = TestEnv.Bytes(1, 20_000); Make("real/m.onnx", data); Junction(P("linked"), P("real"));
        var store = new ModelStore(P("models")); var m = Fake("fake", data);
        Assert.Throws<InvalidDataException>(() => store.Import(m, P("linked")));
        Assert.Throws<InvalidDataException>(() => store.Import(m, P("linked") + "\\"));
        Assert.False(store.IsInstalled("fake"));
        store.Import(m, P("real")); Assert.True(store.State(m).Installed);      // the real folder still imports
    }

    [SkippableFact]
    public void Import_refuses_a_model_file_that_is_a_symbolic_link()
    {
        var data = TestEnv.Bytes(2, 20_000); var real = Make("elsewhere/m.onnx", data); Directory.CreateDirectory(P("src"));
        FileSymlink(P("src", "m.onnx"), real);
        var store = new ModelStore(P("models"));
        var e = Assert.Throws<InvalidDataException>(() => store.Import(Fake("fake", data), P("src")));
        Assert.Contains("link", e.Message);
    }

    [Fact]
    public void Import_compares_the_size_before_it_copies()
    {
        var data = TestEnv.Bytes(3, 20_000); var src = Make("src/m.onnx", new byte[30_000]);
        using var held = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.None);      // a copy attempt would fail with a sharing error instead
        Assert.Throws<InvalidDataException>(() => new ModelStore(P("models")).Import(Fake("fake", data), P("src")));
    }

    // ---------------- F81: links planted at the predictable download names ----------------

    static ModelDownloader Downloader(ModelStore store)
    {
        Func<Uri, bool> local = u => u.Scheme == "http" && u.Host == "127.0.0.1";
        return new ModelDownloader(store, new DownloadPolicy(local, local), new RetryPolicy(2, TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(20), TimeSpan.FromSeconds(5)), _ => long.MaxValue);
    }

    [Theory]
    [InlineData("part")]
    [InlineData("final")]
    [InlineData("receipt")]
    public async Task A_hard_link_planted_in_the_download_folder_is_not_written_through(string where)
    {
        using var srv = new LocalModelServer();
        var data = TestEnv.Bytes(4, 50_000); var m = Fake("fake", data, srv.Base + "/m"); srv.Routes["/m"] = LocalModelServer.File(data);
        var store = new ModelStore(P("models")); Directory.CreateDirectory(store.StagingOf("fake"));
        var mine = TestEnv.Bytes(5, 1_000); var victim = Make("victim.doc", mine);
        var name = where switch { "part" => "m.onnx." + m.Files[0].Sha256[..8] + ".part", "final" => "m.onnx", _ => ModelStore.ReceiptName };
        Mklink("/H", Path.Combine(store.StagingOf("fake"), name), victim);
        await Downloader(store).InstallAsync(m, null, CancellationToken.None);
        Assert.Equal(mine, File.ReadAllBytes(victim));
        Assert.True(store.Verify(m).Ok);
    }

    [Fact]
    public async Task A_download_folder_that_is_a_link_is_removed_as_a_link_and_not_written_into()
    {
        using var srv = new LocalModelServer();
        var data = TestEnv.Bytes(6, 50_000); var m = Fake("fake", data, srv.Base + "/m"); srv.Routes["/m"] = LocalModelServer.File(data);
        var store = new ModelStore(P("models")); Directory.CreateDirectory(P("models"));
        var mine = TestEnv.Bytes(7, 1_000); var victim = Make(Path.Combine("outside", "m.onnx"), mine);
        Junction(store.StagingOf("fake"), P("outside"));
        await Downloader(store).InstallAsync(m, null, CancellationToken.None);
        Assert.Equal(mine, File.ReadAllBytes(victim));
        Assert.Equal(new[] { victim }, Directory.GetFileSystemEntries(P("outside")));
        Assert.Null(new DirectoryInfo(store.DirOf("fake")).LinkTarget);
        Assert.True(store.Verify(m).Ok);
    }

    [SkippableFact]
    public async Task A_symbolic_link_planted_at_the_part_name_is_not_written_through()
    {
        using var srv = new LocalModelServer();
        var data = TestEnv.Bytes(8, 50_000); var m = Fake("fake", data, srv.Base + "/m"); srv.Routes["/m"] = LocalModelServer.File(data);
        var store = new ModelStore(P("models")); Directory.CreateDirectory(store.StagingOf("fake"));
        var mine = TestEnv.Bytes(9, 1_000); var victim = Make("victim.doc", mine);
        FileSymlink(Path.Combine(store.StagingOf("fake"), "m.onnx." + m.Files[0].Sha256[..8] + ".part"), victim);
        await Downloader(store).InstallAsync(m, null, CancellationToken.None);
        Assert.Equal(mine, File.ReadAllBytes(victim));
    }

    // ---------------- F91: removing YuNet drops the face templates it helped produce ----------------

    [Fact]
    public void Removing_the_face_detector_also_removes_the_face_templates()
    {
        using var e = new TestEnv();
        var f = new FileRecord { Path = @"C:\p\a.jpg", Size = 1, Extension = ".jpg", Category = FileCategory.Image, ModifiedUtc = DateTime.UtcNow, CreatedUtc = DateTime.UtcNow };
        e.Store.UpsertFiles(new[] { f }, 0, touchScan: false);
        foreach (var kind in new[] { AiKinds.Faces, AiKinds.People, AiKinds.Dino })
        {
            e.Store.PutFeatures(new[] { (f.Id, kind, 1, 1L, 1L, (string?)null, new byte[] { 1, 0, 0 }, (FileMeta?)null) });
            e.Store.SetModelKey(kind, "x");
        }
        using var pi = new PhotoIntelligence(e.Store, new ModelStore(P("models")), NullLog.Instance, new ToolLocator());
        pi.RemoveResultsOf(ModelRole.Faces);
        Assert.False(e.Store.HasFeatureKind(AiKinds.Faces)); Assert.False(e.Store.HasFeatureKind(AiKinds.People));
        Assert.Null(e.Store.GetModelKey(AiKinds.People));
        Assert.True(e.Store.HasFeatureKind(AiKinds.Dino));
    }

    // ---------------- F80 / F133 / F134: a thin or flat picture is not decoded at its own size ----------------

    /// <summary>An all-black 8-bit grey PNG, written by hand: Windows' own encoder refuses very long sides, which is exactly what a hostile file would have.</summary>
    string Blank(string name, int w, int h)
    {
        static uint Crc(byte[] d) { uint c = 0xFFFFFFFF; foreach (var b in d) { c ^= b; for (int i = 0; i < 8; i++) c = (c >> 1) ^ (0xEDB88320 & (uint)-(int)(c & 1)); } return ~c; }
        var png = new MemoryStream(); png.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        void Number(uint v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); png.Write(b); }
        void Chunk(string type, byte[] body) { var all = Encoding.ASCII.GetBytes(type).Concat(body).ToArray(); Number((uint)body.Length); png.Write(all); Number(Crc(all)); }
        var head = new byte[13]; BinaryPrimitives.WriteInt32BigEndian(head, w); BinaryPrimitives.WriteInt32BigEndian(head.AsSpan(4), h); head[8] = 8;
        var packed = new MemoryStream();
        using (var z = new ZLibStream(packed, CompressionLevel.Fastest, leaveOpen: true)) { var row = new byte[w + 1]; for (int y = 0; y < h; y++) z.Write(row); }
        Chunk("IHDR", head); Chunk("IDAT", packed.ToArray()); Chunk("IEND", Array.Empty<byte>());
        return Make(name, png.ToArray());
    }

    [Theory]
    [InlineData(200, 40_000, 256)]
    [InlineData(40_000, 200, 256)]
    [InlineData(1, 200_000, 64)]    // one side cannot shrink below a pixel: the other one has to give
    public void A_very_thin_picture_is_decoded_within_the_pixel_budget(int w, int h, int shortSide)
    {
        var l = Preprocess.LoadShortSide(Blank("thin.png", w, h), shortSide);
        Assert.NotNull(l);
        Assert.True((long)l.Value.W * l.Value.H <= 16L * shortSide * shortSide, $"decoded {l.Value.W} x {l.Value.H}");
    }

    [Theory]
    [InlineData(4000, 3000, 341, 256)]
    [InlineData(8000, 500, 4096, 256)]
    [InlineData(100, 80, 100, 80)]
    public void Ordinary_pictures_and_panoramas_are_decoded_as_before(int w, int h, int outW, int outH)
    {
        var l = Preprocess.LoadShortSide(Blank("normal.png", w, h), 256);
        Assert.Equal((outW, outH), (l!.Value.W, l.Value.H));
    }

    // ---------------- F90: comparing 1 px wide pictures ----------------

    [Fact]
    public void Comparing_one_pixel_wide_pictures_never_scales_them_up()
    {
        var a = Blank("a.png", 1, 20_000); var b = Blank("b.png", 1, 20_000);
        var c = ImageComparer.Compare(a, b);
        Assert.True(c.FrameScale <= 1, $"frame scale {c.FrameScale}");      // it was 8: the other picture was then decoded at 8 x its full height
        Assert.True(c.FrameHeight <= 2048 && c.FrameWidth <= 2048);
    }

    [Theory]
    [InlineData(2048, 1365)]
    [InlineData(12_000, 8_000)]
    [InlineData(8, 30_000_000)]
    [InlineData(30_000_000, 8)]
    public void The_other_picture_is_decoded_within_40_megapixels_and_keeps_its_shape(int w, int h)
    {
        var (dw, dh) = ImageComparer.BoundedDecodeSize(w, h);
        Assert.True((long)dw * dh <= 40_000_000, $"{dw} x {dh}");
        Assert.True(dw >= 8 && dh >= 8);
        if ((long)w * h <= 40_000_000) Assert.Equal((w, h), (dw, dh));
        else if (Math.Min(w, h) > 8) Assert.InRange((double)dw / dh / ((double)w / h), 0.999, 1.001);
    }

    // ---------------- F50 / F197 / F59 / F101: erase and clear remove what they say ----------------

    static readonly string[] OurCopies = { ".bak-v1", ".bak-v4", ".bak-v4.partial", ".bak-v5-people", ".bak-v5-people.partial", ".bak-v4-wal", ".corrupt-20270101120000", ".corrupt-20270101120000-wal", ".corrupt-20270101120000-shm" };
    static readonly string[] NotOurs = { ".bak-mine", ".bak-v4.txt", ".bak-v4.old", ".corrupt-notes", ".backup", ".bak-v" };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Erasing_or_clearing_removes_the_database_copies_DupScout_made_and_nothing_else(bool clear)
    {
        using var e = new TestEnv();
        var keep = NotOurs.Select(s => e.Db.Path + s).Append(Path.Combine(Path.GetDirectoryName(e.Db.Path)!, "other.db.bak-v4")).ToList();
        var copies = OurCopies.Select(s => e.Db.Path + s).ToList();
        foreach (var f in copies.Concat(keep)) File.WriteAllText(f, "rows");
        Assert.True(clear ? e.Store.ClearIndex() : e.Store.ClearPeopleData());
        Assert.Empty(copies.Where(File.Exists));
        Assert.Equal(keep, keep.Where(File.Exists));
        Assert.True(File.Exists(e.Db.Path));
    }

    [Fact]
    public void A_copy_that_cannot_be_removed_is_reported()
    {
        using var e = new TestEnv();
        var copy = e.Db.Path + ".bak-v4"; File.WriteAllText(copy, "rows");
        using (new FileStream(copy, FileMode.Open, FileAccess.Read, FileShare.None)) Assert.False(e.Store.ClearPeopleData());
        Assert.True(e.Store.ClearPeopleData());
    }

    static bool FileHolds(string path, string text)
    {
        if (!File.Exists(path)) return false;
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var ms = new MemoryStream(); fs.CopyTo(ms);
        return ms.ToArray().AsSpan().IndexOf(Encoding.UTF8.GetBytes(text)) >= 0;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Erased_names_and_paths_are_not_left_in_the_database_file_or_its_log(bool clear)
    {
        using var e = new TestEnv();
        const string secret = "Zebediah-Quillfeather";
        if (clear)
        {
            var files = Enumerable.Range(0, 200).Select(i => new FileRecord { Path = $@"C:\p\{secret}\{i}.jpg", Size = 1, Extension = ".jpg", Category = FileCategory.Image, ModifiedUtc = DateTime.UtcNow, CreatedUtc = DateTime.UtcNow }).ToList();
            e.Store.UpsertFiles(files, 0, touchScan: false);
        }
        else
        {
            for (int i = 0; i < 20; i++) e.Store.AddToCollection(e.Store.CreateCollection("person", secret + i), Enumerable.Range(0, 20).Select(j => $@"C:\p\{secret}\{j}.jpg"));
        }
        Assert.True(clear ? e.Store.ClearIndex() : e.Store.ClearPeopleData());
        Assert.False(FileHolds(e.Db.Path, secret), "still in the database file");
        Assert.False(FileHolds(e.Db.Path + "-wal", secret), "still in the write-ahead log");
    }

    [Fact]
    public void A_wipe_that_another_connection_prevents_is_reported_and_succeeds_when_repeated()
    {
        var db = new Database(P("data", "busy.db"), busyTimeoutSeconds: 1);
        using var store = new Store(db);
        store.AddToCollection(store.CreateCollection("person", "Someone"), new[] { @"C:\p\a.jpg" });
        using (var other = db.Open())
        {
            using var tx = other.BeginTransaction(deferred: true);
            Database.Scalar(other, "SELECT COUNT(*) FROM collections", tx);      // an open read keeps the log from being emptied
            Assert.False(store.ClearPeopleData());
        }
        Assert.Empty(store.ListCollections("person"));
        Assert.True(store.ClearPeopleData());
    }

    // ---------------- F88: which copies may be registered with Task Scheduler ----------------

    [Theory]
    [InlineData(@"C:\Program Files\DupScout\DupScout.exe", false, DriveType.Fixed, true)]
    [InlineData(@"D:\Apps\DupScout\DupScout.exe", false, DriveType.Fixed, true)]
    [InlineData(@"c:\tools\DupScout\DupScout.exe", true, DriveType.Fixed, true)]
    [InlineData(@"E:\DupScout\DupScout.exe", true, DriveType.Fixed, false)]        // a USB hard disk reports itself as fixed
    [InlineData(@"E:\DupScout\DupScout.exe", true, DriveType.Removable, false)]
    [InlineData(@"E:\DupScout\DupScout.exe", false, DriveType.Removable, false)]
    [InlineData(@"Z:\DupScout\DupScout.exe", false, DriveType.Network, false)]
    [InlineData(@"\\server\share\DupScout.exe", false, DriveType.Unknown, false)]
    public void Only_a_program_that_stays_on_its_drive_letter_may_be_a_recurring_task(string exe, bool portable, DriveType drive, bool allowed)
    {
        var refusal = ScheduleRules.TaskRefusal(exe, portable, drive, @"C:\");
        if (allowed) Assert.Null(refusal); else Assert.Contains("while DupScout is open", refusal);
    }

    [Fact]
    public void The_task_registration_asks_the_rule_before_it_builds_the_command()
    {
        var src = File.ReadAllText(Path.Combine(RepoRoot(), "src", "DupScout.App", "Services", "ScheduleService.cs"));
        int rule = src.IndexOf("ScheduleRules.TaskRefusal(", StringComparison.Ordinal), command = src.IndexOf("var tr = ", StringComparison.Ordinal);
        Assert.True(rule > 0 && rule < command);
    }

    // ---------------- F102: the uninstaller's PowerShell finds only Windows' own modules ----------------

    [Fact]
    public void The_uninstaller_resets_the_module_path_before_it_calls_a_cmdlet()
    {
        var line = File.ReadAllLines(Path.Combine(RepoRoot(), "installer", "DupScout.iss")).Single(l => l.Contains("Unregister-ScheduledTask") && l.StartsWith("Filename:"));
        Assert.Contains("-Command \"\"$env:PSModulePath = $PSHOME + '\\Modules'; Get-ScheduledTask", line);
    }

    // ---------------- F83: candidate pairs of look-alikes are bounded ----------------

    static List<FeatureItem> Identical(int n)
    {
        var data = new ImageFeatures { Width = 800, Height = 600 }.Serialize();
        return Enumerable.Range(1, n).Select(i => new FeatureItem(i, new FileRecord { Id = i, Path = $@"C:\nowhere\{i}.jpg", Category = FileCategory.Image, Sha256 = i.ToString() }, data)).ToList();
    }

    static IReadOnlyList<SimilarPair> Match(List<FeatureItem> items, long? focus = null) => new ImageAnalyzer().Match(items,
        new MatchContext { Settings = new SimilaritySettings { VerifyImages = false, GeometricVerification = false }, Log = NullLog.Instance, FocusFileId = focus }, CancellationToken.None);

    [Fact]
    public void Many_identical_looking_pictures_make_a_bounded_number_of_pairs_and_still_one_group()
    {
        const int n = 1500;
        var pairs = Match(Identical(n));
        Assert.True(pairs.Count <= n * 128, $"{pairs.Count} pairs");      // without a cap: every one of the 1,124,250 pairs
        var group = Assert.Single(GroupBuilder.StarClusters(pairs));
        Assert.Equal(n, group.Count);
    }

    [Fact]
    public void Look_alikes_that_each_have_more_than_the_cap_of_closer_ones_still_form_one_group()
    {
        // ten sets of 150 identical pictures, every set within the hash radius of the others: the 128 nearest of a picture are all in its own set
        var items = Enumerable.Range(0, 1500).Select(i =>
        {
            var f = new ImageFeatures { Width = 800, Height = 600 };
            for (int o = 0; o < ImageFeatures.Orientations; o++) f.P[o] = f.D[o] = 1UL << (i / 150);
            return new FeatureItem(i + 1, new FileRecord { Id = i + 1, Path = $@"C:\nowhere\{i}.jpg", Category = FileCategory.Image, Sha256 = i.ToString() }, f.Serialize());
        }).ToList();
        Assert.Equal(1500, Assert.Single(GroupBuilder.StarClusters(Match(items))).Count);
    }

    [Fact]
    public void A_search_for_one_picture_still_finds_every_look_alike_of_it()
    {
        const int n = 600;
        foreach (long focus in new long[] { 1, 300, n })
        {
            var pairs = Match(Identical(n), focus);
            Assert.Equal(n - 1, pairs.Count(p => p.A == focus || p.B == focus));
        }
    }

    [Fact]
    public void Up_to_the_cap_every_pair_of_look_alikes_is_kept()
    {
        Assert.Equal(129 * 128 / 2, Match(Identical(129)).Count);      // 128 neighbours each: nothing is cut
    }
}
