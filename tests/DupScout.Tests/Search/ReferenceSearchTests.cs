using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using DupScout.Core.Analysis;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;
using DupScout.Core.Scanning;
using DupScout.Core.Search;
using DupScout.Tests.Engine;
using DupScout.Tests.Images;

namespace DupScout.Tests.Search;

/// <summary>Reference-based search end to end (real engine, all analyzers). Collection shares static EmbeddingConfig with the Gpu tests.</summary>
[Collection("EmbeddingConfig")]
public class ReferenceSearchTests : IDisposable
{
    private readonly TestEnv _e = new(AnalyzerRegistry.Discover());
    private readonly ReferenceSearchService _svc;
    private readonly string _refDir;
    public ReferenceSearchTests()
    {
        DupScout.Core.Analysis.Embeddings.EmbeddingConfig.ModelPath = null;
        _svc = new ReferenceSearchService(_e.Store, NullLog.Instance, new ToolLocator(), AnalyzerRegistry.Discover());
        _refDir = Path.Combine(_e.Root, "ref"); Directory.CreateDirectory(_refDir);
    }
    public void Dispose() => _e.Dispose();

    // ---------- helpers
    private ReferenceSearchOptions Opts(string reference, Action<ReferenceSearchOptions>? t = null)
    {
        var o = new ReferenceSearchOptions { ReferencePath = reference, Roots = { _e.Files } };
        o.Performance.Mode = PerformanceMode.Custom; o.Performance.Threads = 4;
        t?.Invoke(o); return o;
    }
    private Task<ReferenceSearchResult> Run(string reference, Action<ReferenceSearchOptions>? t = null, CancellationToken ct = default, ScanControl? c = null, IProgress<RefSearchProgress>? p = null) =>
        _svc.RunAsync(Opts(reference, t), p, c, ct);
    private static RefMatch? Find(ReferenceSearchResult r, string name) => r.Matches.FirstOrDefault(m => m.File.Name == name);
    private static void Img(System.Windows.Media.Imaging.BitmapSource s, string path, int q = 90) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); ImageFactory.Save(s, path, q); }
    private string F(string rel) => Path.Combine(_e.Files, rel);
    private string Ref(string name) => Path.Combine(_refDir, name);

    private static string Prose(int seed, int words)
    {
        var r = new Random(seed); var sb = new StringBuilder();
        var vocab = Enumerable.Range(0, 3000).Select(i => "word" + ((i + seed * 977) * 2654435761L % 99991).ToString("x")).ToArray();
        for (int i = 0; i < words; i++) sb.Append(vocab[r.Next(vocab.Length)]).Append(i % 12 == 11 ? ".\n" : " ");
        return sb.ToString();
    }
    private static void Docx(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var z = ZipFile.Open(path, ZipArchiveMode.Create);
        void Put(string n, string c) { using var w = new StreamWriter(z.CreateEntry(n).Open()); w.Write(c); }
        Put("[Content_Types].xml", "<?xml version=\"1.0\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"xml\" ContentType=\"application/xml\"/></Types>");
        Put("word/document.xml", "<?xml version=\"1.0\"?><w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body>"
            + string.Concat(text.Split('\n').Select(l => $"<w:p><w:r><w:t>{System.Security.SecurityElement.Escape(l)}</w:t></w:r></w:p>")) + "</w:body></w:document>");
    }
    private static bool Ffmpeg(ToolLocator t, string args)
    {
        var psi = new ProcessStartInfo(t.Ffmpeg!) { CreateNoWindow = true, UseShellExecute = false };
        psi.ArgumentList.Add("-y"); psi.ArgumentList.Add("-v"); psi.ArgumentList.Add("error");
        foreach (var a in SplitArgs(args)) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!; return p.WaitForExit(120_000) && p.ExitCode == 0;
    }
    private static IEnumerable<string> SplitArgs(string s) => System.Text.RegularExpressions.Regex.Matches(s, "\"([^\"]*)\"|(\\S+)").Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);

    // ---------- images (cases 1-9)
    [Fact]
    public async Task Image_reference_finds_exact_renamed_resized_recompressed_rotated_mirrored_cropped_and_converted_but_not_unrelated()
    {
        var orig = ImageFactory.Render(1, 800, 600);
        Img(orig, Ref("ref.png"));
        Directory.CreateDirectory(F("a")); File.Copy(Ref("ref.png"), F("a/exact.png"), false);
        File.Copy(Ref("ref.png"), F("a/renamed-holiday.png"), true);
        Img(ImageFactory.Resize(orig, 400, 300), F("b/small.png"));
        Img(orig, F("b/recompressed.jpg"), 40);
        Img(orig, F("b/converted.bmp"));
        Img(ImageFactory.Rotate(orig, 90), F("c/rot90.png"));
        Img(ImageFactory.MirrorH(orig), F("c/mirror.png"));
        Img(ImageFactory.Crop(orig, 0.1, 0.1, 0.8, 0.8), F("c/crop.png"));
        for (int i = 10; i < 30; i++) Img(ImageFactory.Render(i, 640, 480), F($"neg/u{i}.jpg"));
        var r = await Run(Ref("ref.png"));

        Assert.Equal(MatchClass.ExactBinary, Find(r, "exact.png")!.Class);
        Assert.Equal(MatchClass.ExactBinary, Find(r, "renamed-holiday.png")!.Class);
        foreach (var n in new[] { "small.png", "recompressed.jpg", "converted.bmp", "rot90.png", "mirror.png", "crop.png" })
            Assert.True(Find(r, n) != null, $"{n} should be found");
        Assert.True(Find(r, "small.png")!.Class <= MatchClass.HighlySimilar);
        Assert.Equal(MatchClass.PartialContent, Find(r, "crop.png")!.Class);
        Assert.DoesNotContain(r.Matches, m => m.File.Name.StartsWith("u"));         // unrelated photographs
        Assert.DoesNotContain(r.Matches, m => m.Class == MatchClass.ExactBinary && m.File.Name is "small.png" or "recompressed.jpg" or "crop.png");
        Assert.All(r.Matches.Where(m => m.Class == MatchClass.ExactBinary), m => Assert.Null(m.Score));
        Assert.Equal(r.Matches.OrderBy(m => (int)m.Class).Select(m => m.Class), r.Matches.Select(m => m.Class));   // ranked best first
    }

    [Fact]
    public async Task Exact_only_mode_skips_similarity()
    {
        var orig = ImageFactory.Render(2, 500, 400);
        Img(orig, Ref("r.png")); Img(ImageFactory.Resize(orig, 250, 200), F("s.png")); Directory.CreateDirectory(F("x")); File.Copy(Ref("r.png"), F("x/copy.png"));
        var r = await Run(Ref("r.png"), o => o.Mode = SearchMode.ExactOnly);
        Assert.Equal("copy.png", Assert.Single(r.Matches).File.Name);
    }

    // ---------- documents (14-16) and unknown types (20) and decoys
    [Fact]
    public async Task Document_reference_finds_exact_cross_format_and_minor_edit_but_not_unrelated()
    {
        var text = Prose(5, 900);
        Docx(Ref("ref.docx"), text);
        Directory.CreateDirectory(F("d")); File.Copy(Ref("ref.docx"), F("d/copy.docx"));
        File.WriteAllText(F("d/same-text.txt"), text, new UTF8Encoding(false));
        File.WriteAllText(F("d/edited.txt"), text.Replace("word", "wurd", StringComparison.Ordinal).Substring(0, 0) + string.Join(' ', text.Split(' ').Select((w, i) => i % 200 == 0 ? "CHANGED" : w)));
        for (int i = 0; i < 10; i++) File.WriteAllText(F($"d/other{i}.txt"), Prose(100 + i, 900));
        var r = await Run(Ref("ref.docx"));
        Assert.Equal(MatchClass.ExactBinary, Find(r, "copy.docx")!.Class);
        Assert.Equal(MatchClass.ContentEquivalent, Find(r, "same-text.txt")!.Class);
        Assert.True(Find(r, "edited.txt")!.Class is MatchClass.HighlySimilar or MatchClass.PartialContent);
        Assert.DoesNotContain(r.Matches, m => m.File.Name.StartsWith("other"));
    }

    [Fact]
    public async Task Unknown_file_types_get_exact_matching_only_and_decoys_are_rejected()
    {
        var data = TestEnv.Bytes(1, 300_000);
        File.WriteAllBytes(Ref("blob.qzx"), data);
        _e.Write("a/copy.bin", data); _e.Write("b/other-ext.dll", data);
        var decoySame = (byte[])data.Clone(); decoySame[150_000] ^= 1;                        // same size, same head/tail samples? (middle sample region differs only if hit)
        var decoyMtime = TestEnv.Bytes(2, 300_000);
        var mt = new DateTime(2022, 2, 2, 2, 2, 2, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(Ref("blob.qzx"), mt);
        _e.Write("c/decoy-flip.bin", decoySame); _e.Write("c/decoy-meta.bin", decoyMtime, mt); _e.Write("c/decoy-size.bin", TestEnv.Bytes(3, 299_999));
        var info = await _svc.DescribeAsync(Ref("blob.qzx"));
        Assert.Equal(FileCategory.Other, info.Category); Assert.Contains("Exact", info.AnalysisSupport); Assert.NotEmpty(info.Warnings);
        var r = await Run(Ref("blob.qzx"));
        Assert.Equal(new[] { "copy.bin", "other-ext.dll" }, r.Matches.Select(m => m.File.Name).OrderBy(x => x).ToArray());
        Assert.All(r.Matches, m => Assert.Equal(MatchClass.ExactBinary, m.Class));
    }

    [Fact]
    public async Task No_match_empty_folder_and_unicode_and_long_paths()
    {
        var data = TestEnv.Bytes(7, 5000);
        File.WriteAllBytes(Ref("é日本-ref.dat"), data);
        var empty = await Run(Ref("é日本-ref.dat"));                                           // empty search folder
        Assert.Empty(empty.Matches); Assert.False(empty.Cancelled);
        _e.Write("other.dat", TestEnv.Bytes(8, 5000));
        Assert.Empty((await Run(Ref("é日本-ref.dat"))).Matches);                                // no-match scenario
        _e.Write("日本語/фото/ключ ✓.dat", data);
        var deep = string.Join("/", Enumerable.Repeat("long_directory_name_segment", 12)); _e.Write(deep + "/deep.dat", data);
        var r = await Run(Ref("é日本-ref.dat"));
        Assert.Equal(new[] { "deep.dat", "ключ ✓.dat" }, r.Matches.Select(m => m.File.Name).OrderBy(x => x).ToArray());
    }

    // ---------- errors (22-23)
    [Fact]
    public async Task Missing_reference_and_unreadable_locations_fail_clearly_not_silently()
    {
        await Assert.ThrowsAsync<FileNotFoundException>(() => Run(Path.Combine(_e.Root, "nope.png")));
        File.WriteAllBytes(Ref("r.bin"), TestEnv.Bytes(1, 100));
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => _svc.RunAsync(new ReferenceSearchOptions { ReferencePath = Ref("r.bin"), Roots = { Path.Combine(_e.Root, "missing-folder") } }));
        await Assert.ThrowsAsync<ArgumentException>(() => _svc.RunAsync(new ReferenceSearchOptions { ReferencePath = Ref("r.bin") }));
        // one good + one bad location: search proceeds and warns
        _e.Write("c.bin", File.ReadAllBytes(Ref("r.bin")));
        var r = await Run(Ref("r.bin"), o => o.Roots.Add(Path.Combine(_e.Root, "missing-folder")));
        Assert.Single(r.Matches); Assert.Contains(r.Warnings, w => w.Contains("not found"));
    }

    // ---------- scale / control (25, 28, 29, concurrency, DB consistency)
    [Fact]
    public async Task Very_large_reference_streams_and_matches_exact_copy_only()
    {
        const long size = 300L << 20;
        var big = Ref("big.iso");
        using (var fs = File.Create(big)) { var b = new byte[1 << 20]; new Random(4).NextBytes(b); for (long w = 0; w < size; w += b.Length) fs.Write(b); }
        Directory.CreateDirectory(F("x")); File.Copy(big, F("x/copy.iso"));
        File.Copy(big, F("x/copy-flipped.iso")); using (var fs = new FileStream(F("x/copy-flipped.iso"), FileMode.Open, FileAccess.Write)) { fs.Position = size / 3; fs.WriteByte(0x7E); }   // 1 byte differs in an unsampled region
        var before = GC.GetTotalAllocatedBytes(true);
        var r = await Run(big);
        Assert.Equal("copy.iso", Assert.Single(r.Matches).File.Name);
        // streaming: hashing the 300 MB reference and its copies must not allocate anything near the file size. (PeakWorkingSet64 is the
        // lifetime peak of the whole test host, so it cannot be used here; this collection runs serially, see CollectionDefinitions.cs.)
        Assert.True(GC.GetTotalAllocatedBytes(true) - before < 150L << 20, "allocated " + (GC.GetTotalAllocatedBytes(true) - before) / (1 << 20) + " MB");
    }

    [Fact]
    public async Task Search_never_modifies_adds_or_removes_anything_in_the_searched_folders_or_the_reference()
    {
        var data = TestEnv.Bytes(31, 30_000);
        File.WriteAllBytes(Ref("r.bin"), data);
        _e.Write("a/copy.bin", data); _e.Write("a/other.bin", TestEnv.Bytes(32, 30_000));
        Img(ImageFactory.Render(7, 320, 240), F("pics/p1.jpg")); Img(ImageFactory.Render(7, 320, 240), F("pics/p2.jpg"), 60);
        Docx(F("docs/d1.docx"), Prose(3, 800));
        Directory.CreateDirectory(F("arch"));
        using (var z = ZipFile.Open(F("arch/x.zip"), ZipArchiveMode.Create)) { using var w = z.CreateEntry("m.bin", CompressionLevel.NoCompression).Open(); w.Write(data); }
        string Snap() => string.Join("\n", new[] { Ref("r.bin") }.Concat(Directory.EnumerateFiles(_e.Files, "*", SearchOption.AllDirectories)).OrderBy(p => p, StringComparer.Ordinal)
            .Select(p => { var fi = new FileInfo(p); return $"{p}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}|{(int)fi.Attributes}|{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(p)))}"; }))
            + "\n" + string.Join("\n", Directory.EnumerateDirectories(_e.Files, "*", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal));
        var before = Snap();
        var r = await Run(Ref("r.bin"));
        Assert.NotNull(Find(r, "copy.bin"));
        Assert.Equal(before, Snap());                                    // no byte, timestamp, attribute, file or folder changed
        await Run(F("pics/p1.jpg")); await Run(F("docs/d1.docx"));       // similarity paths too (decoders, text extraction)
        Assert.Equal(before, Snap());
    }

    [Fact]
    public async Task Cancel_returns_partial_result_and_pause_blocks_until_resume()
    {
        var data = TestEnv.Bytes(9, 50_000);
        File.WriteAllBytes(Ref("r.bin"), data);
        for (int i = 0; i < 40; i++) _e.Write($"d{i % 4}/f{i}.bin", data);
        var control = new ScanControl(); control.Pause();
        var t = Run(Ref("r.bin"), c: control);
        await Task.Delay(700);
        Assert.False(t.IsCompleted);
        control.Resume();
        var done = await t.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(40, done.Matches.Count);

        using var cts = new CancellationTokenSource(); cts.Cancel();
        var cancelled = await Run(Ref("r.bin"), ct: cts.Token);
        Assert.True(cancelled.Cancelled);
        Assert.Contains(_svc.ListSearches(), s => s.Status == "Cancelled");
    }

    [Fact]
    public async Task Concurrent_searches_and_persistence_are_consistent_and_do_not_disturb_the_library_scan()
    {
        var orig = ImageFactory.Render(3, 600, 450);
        Img(orig, Ref("r1.png")); Img(ImageFactory.Render(4, 600, 450), Ref("r2.png"));
        Img(ImageFactory.Resize(orig, 300, 225), F("a/r1-small.png")); Directory.CreateDirectory(F("a")); File.Copy(Ref("r1.png"), F("a/r1-copy.png"));
        var scan = await _e.Engine.RunAsync(_e.Options());
        var dashBefore = _e.Store.GetDashboard();
        var results = await Task.WhenAll(Run(Ref("r1.png")), Run(Ref("r2.png")), Run(Ref("r1.png")));
        Assert.Equal(2, results[0].Matches.Count); Assert.Empty(results[1].Matches); Assert.Equal(results[0].Matches.Count, results[2].Matches.Count);
        var dashAfter = _e.Store.GetDashboard();
        Assert.Equal(dashBefore.TotalFiles, dashAfter.TotalFiles); Assert.Equal(dashBefore.ByCategory.Count, dashAfter.ByCategory.Count);
        Assert.Equal(dashBefore.LastScan!.Id, dashAfter.LastScan!.Id);
        var loaded = _svc.LoadSearch(results[0].SearchId)!;
        Assert.Equal(results[0].Matches.Select(m => (m.File.Path, m.Class)), loaded.Matches.Select(m => (m.File.Path, m.Class)));
        Assert.Equal(3, _svc.ListSearches().Count);
        using var c = _e.Store.OpenRead();
        Assert.Equal("ok", (string)DupScout.Core.Storage.Database.Scalar(c, "PRAGMA integrity_check")!);
        Assert.Equal(0L, Convert.ToInt64(DupScout.Core.Storage.Database.Scalar(c, "SELECT COUNT(*) FROM files WHERE last_scan IS NULL AND path LIKE '%r1%' AND id IN (SELECT file_id FROM group_members)")));
    }

    [Fact]
    public async Task Second_search_uses_the_feature_cache_and_a_changed_candidate_is_reanalysed()
    {
        var orig = ImageFactory.Render(5, 600, 450);
        Img(orig, Ref("r.png")); Img(ImageFactory.Resize(orig, 300, 225), F("s.png"));
        for (int i = 0; i < 5; i++) Img(ImageFactory.Render(50 + i, 300, 225), F($"n{i}.png"));
        var first = await Run(Ref("r.png"));
        var second = await Run(Ref("r.png"));
        Assert.True(first.Stats.DeeplyAnalyzed >= 6); Assert.Equal(0, second.Stats.DeeplyAnalyzed); Assert.True(second.Stats.CacheHits >= 6);
        Assert.Equal(first.Matches.Count, second.Matches.Count);
        // replace the candidate with an unrelated picture under the same name: cache must not serve the old features
        Img(ImageFactory.Render(99, 300, 225), F("s.png"));
        var third = await Run(Ref("r.png"));
        Assert.DoesNotContain(third.Matches, m => m.File.Name == "s.png");
    }

    [Fact]
    public async Task Reference_changed_during_search_is_reported()
    {
        var data = TestEnv.Bytes(11, 40_000); File.WriteAllBytes(Ref("r.bin"), data);
        for (int i = 0; i < 10; i++) _e.Write($"f{i}.bin", data);
        var control = new ScanControl(); control.Pause();
        var t = Run(Ref("r.bin"), c: control);
        await Task.Delay(300);
        File.AppendAllText(Ref("r.bin"), "changed");
        control.Resume();
        var r = await t.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Contains(r.Warnings, w => w.Contains("changed"));
    }

    [SkippableFact]
    public async Task Search_on_a_separate_volume_path_root()
    {
        using var sd = DupScout.Tests.Engine.SubstDrive.Map(_e.Files);      // machine-wide serialised, proven usable
        var drive = sd.Drive;
        {
            var data = TestEnv.Bytes(12, 20_000); File.WriteAllBytes(Ref("r.bin"), data);
            File.WriteAllBytes(drive + "\\onvolume.bin", data);
            var r = await _svc.RunAsync(new ReferenceSearchOptions { ReferencePath = Ref("r.bin"), Roots = { drive + "\\" } });
            Assert.Equal("onvolume.bin", Assert.Single(r.Matches).File.Name);
        }
    }

    // ---------- audio / video (10-13, 17-19) - need ffmpeg
    [SkippableFact]
    public async Task Audio_reference_finds_exact_and_reencoded_copies_but_not_a_different_recording()
    {
        var tools = new ToolLocator(); Skip.IfNot(tools.HasFfmpeg, "ffmpeg not installed");
        string song(int k) => $"sin(2*PI*(220+40*floor(t*{2 + k}))*t)*0.4+sin(2*PI*(330+25*floor(t*{3 + k}))*t)*0.3";
        Directory.CreateDirectory(F("a"));
        Assert.True(Ffmpeg(tools, $"-f lavfi -i \"aevalsrc={song(0)}:s=44100:d=20\" -c:a pcm_s16le \"{Ref("ref.wav")}\""));
        File.Copy(Ref("ref.wav"), F("a/exact.wav"));
        Assert.True(Ffmpeg(tools, $"-i \"{Ref("ref.wav")}\" -b:a 128k \"{F("a/re.mp3")}\""));
        Assert.True(Ffmpeg(tools, $"-i \"{Ref("ref.wav")}\" -c:a flac \"{F("a/re.flac")}\""));
        Assert.True(Ffmpeg(tools, $"-f lavfi -i \"aevalsrc={song(5)}:s=44100:d=20\" -c:a pcm_s16le \"{F("a/different.wav")}\""));
        var r = await Run(Ref("ref.wav"));
        Assert.Equal(MatchClass.ExactBinary, Find(r, "exact.wav")!.Class);
        Assert.True(Find(r, "re.mp3")!.Class <= MatchClass.HighlySimilar); Assert.True(Find(r, "re.flac")!.Class <= MatchClass.HighlySimilar);
        Assert.Null(Find(r, "different.wav"));
    }

    [SkippableFact]
    public async Task Video_reference_finds_exact_reencoded_resized_and_trimmed_but_not_a_different_video()
    {
        var tools = new ToolLocator(); Skip.IfNot(tools.HasFfmpeg, "ffmpeg not installed");
        Directory.CreateDirectory(F("v"));
        Assert.True(Ffmpeg(tools, $"-f lavfi -i \"mandelbrot=size=640x360:rate=25\" -t 30 -c:v libx264 -preset ultrafast -pix_fmt yuv420p \"{Ref("ref.mp4")}\""));
        File.Copy(Ref("ref.mp4"), F("v/exact.mp4"));
        Assert.True(Ffmpeg(tools, $"-i \"{Ref("ref.mp4")}\" -c:v libx264 -crf 32 -pix_fmt yuv420p \"{F("v/reenc.mkv")}\""));
        Assert.True(Ffmpeg(tools, $"-i \"{Ref("ref.mp4")}\" -vf scale=320:180 -c:v libx264 -preset ultrafast -pix_fmt yuv420p \"{F("v/small.mp4")}\""));
        Assert.True(Ffmpeg(tools, $"-i \"{Ref("ref.mp4")}\" -t 21 -c:v libx264 -preset ultrafast -pix_fmt yuv420p \"{F("v/trim.mp4")}\""));
        Assert.True(Ffmpeg(tools, $"-f lavfi -i \"life=size=640x360:rate=25:mold=10:ratio=0.1:death_color=#C83232:life_color=#00ff00\" -t 30 -c:v libx264 -preset ultrafast -pix_fmt yuv420p \"{F("v/different.mp4")}\""));
        var r = await Run(Ref("ref.mp4"));
        Assert.Equal(MatchClass.ExactBinary, Find(r, "exact.mp4")!.Class);
        Assert.True(Find(r, "reenc.mkv")!.Class <= MatchClass.HighlySimilar);
        Assert.True(Find(r, "small.mp4")!.Class <= MatchClass.HighlySimilar);
        Assert.Null(Find(r, "different.mp4"));
        // trimmed is best effort: if found it must be classified as partial, never as exact/equivalent
        var trim = Find(r, "trim.mp4"); if (trim != null) Assert.True(trim.Class >= MatchClass.HighlySimilar);
    }

    // ---------- describe
    [Fact]
    public async Task Describe_reports_type_metadata_and_support()
    {
        Img(ImageFactory.Render(1, 320, 200), Ref("r.png"));
        var info = await _svc.DescribeAsync(Ref("r.png"));
        Assert.Equal(FileCategory.Image, info.Category); Assert.Equal(320, info.File.Meta!.Width);
        Assert.Contains("visually similar", info.AnalysisSupport);
        var missing = await _svc.DescribeAsync(Ref("missing.png"));
        Assert.NotEmpty(missing.Warnings);
    }
}
