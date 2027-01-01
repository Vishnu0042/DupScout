using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using DupScout.Core.Ai;
using DupScout.Core.Analysis;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;
using DupScout.Core.Scanning;
using DupScout.Core.Search;
using DupScout.Core.Storage;
using DupScout.Tests.Archives;
using DupScout.Tests.Documents;
using DupScout.Tests.Engine;
using DupScout.Tests.Images;
using DupScout.Tests.Media;
using Xunit.Abstractions;

namespace DupScout.Tests.Safety;

/// <summary>
/// 5.1.3 pre-production audit: every non-destructive mode runs over a disposable dataset with EVERY content analyzer switched on (the older integrity tests ran the
/// scan engine without analyzers), and the dataset is compared before and after each run: the entry list, SHA-256 of every file, size, creation and write time,
/// attributes, owner + access control list and alternate data streams. Last-access times are compared and reported but not asserted (Windows, not DupScout,
/// decides whether reading updates them). One run is made with write, delete and attribute rights DENIED on every file and folder: it must find the same groups,
/// which shows that a scan needs no write access to the scanned data at all.
/// </summary>
public sealed class DataIntegrityAuditTests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly TestEnv _e = new(AnalyzerRegistry.Discover());
    private readonly List<(string Path, FileSystemAccessRule Rule, bool Dir)> _aclUndo = new();
    public DataIntegrityAuditTests(ITestOutputHelper o) { _out = o; }

    public void Dispose()
    {
        UndoAcls();
        _e.Dispose();
    }

    // ------------------------------------------------------------------ dataset
    private string P(string rel) => Path.Combine(_e.Files, rel);
    private string Put(string rel, byte[] data) => _e.Write(rel, data);
    private string CopyTo(string from, string rel) { var p = P(rel); Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.Copy(from, p); return p; }
    private string DeniedFile => P(@"edge\denied\secret.bin");

    private void Build(bool large)
    {
        // pictures: originals, byte copies (also under unicode names and unusual extensions), resized / rotated / re-compressed / PNG versions, EXIF-rotated, damaged
        var srcs = Enumerable.Range(0, 6).Select(k => ImageFactory.Render(100 + k, 640, 480)).ToArray();
        for (int k = 0; k < srcs.Length; k++) ImageFactory.Save(srcs[k], DirOf(P($@"img\orig_{k}.jpg")));
        CopyTo(P(@"img\orig_0.jpg"), @"img\copies\orig_0 - Copy.jpg");
        CopyTo(P(@"img\orig_0.jpg"), @"img\copies\дубль ✓ 照片 😀.jpg");
        CopyTo(P(@"img\orig_0.jpg"), @"img\copies\UPPER.JPEG");
        CopyTo(P(@"img\orig_0.jpg"), @"img\copies\no_extension");
        ImageFactory.Save(ImageFactory.Resize(srcs[1], 320, 240), DirOf(P(@"img\similar\orig_1_small.jpg")));
        ImageFactory.Save(ImageFactory.Rotate(srcs[2], 90), DirOf(P(@"img\similar\orig_2_rot90.jpg")));
        ImageFactory.Save(srcs[3], DirOf(P(@"img\similar\orig_3_q40.jpg")), 40);
        ImageFactory.Save(srcs[4], DirOf(P(@"img\similar\orig_4.png")));
        var bgra = new byte[320 * 240 * 4]; new Random(7).NextBytes(bgra);
        ImageFactory.Sta(() => { Ai.FaceRecognitionTests.WriteJpeg(DirOf(P(@"img\exif\rot6.jpg")), bgra, 320, 240, 6); return 0; });
        Put(@"img\damaged\truncated.jpg", File.ReadAllBytes(P(@"img\orig_5.jpg")).AsSpan(0, 3000).ToArray());
        Put(@"img\damaged\not_a_picture.jpg", TestEnv.Bytes(8, 5000));

        // documents and archives
        var text = Enumerable.Range(0, 60).Select(i => $"Paragraph {i}: the quarterly figures for region {i % 7} were reviewed and approved by the committee.").ToList();
        DocGen.Docx(DirOf(P(@"docs\report.docx")), text);
        CopyTo(P(@"docs\report.docx"), @"docs\copy of report.docx");
        DocGen.Docx(DirOf(P(@"docs\report_edited.docx")), text.Take(55).Append("One new closing paragraph.").ToList());
        DocGen.Pdf(DirOf(P(@"docs\report.pdf")), text);
        Put(@"docs\notes.txt", Encoding.UTF8.GetBytes(string.Join("\n", text)));
        CopyTo(P(@"docs\notes.txt"), @"docs\notes (2).txt");
        ArcGen.Zip(DirOf(P(@"arc\bundle.zip")), new[] { ("a.txt", TestEnv.Bytes(30, 4000)), ("b/c.bin", TestEnv.Bytes(31, 9000)) });
        CopyTo(P(@"arc\bundle.zip"), @"arc\bundle-copy.zip");
        ArcGen.Zip(DirOf(P(@"arc\bundle-other-order.zip")), new[] { ("b/c.bin", TestEnv.Bytes(31, 9000)), ("a.txt", TestEnv.Bytes(30, 4000)) });

        // sound and video (only when ffmpeg is installed; reported in the output)
        if (MediaEnv.ToolsPresent)
        {
            MediaEnv.Ffmpeg("-f", "lavfi", "-i", "sine=f=523:d=6", DirOf(P(@"media\tone.wav")));
            CopyTo(P(@"media\tone.wav"), @"media\tone copy.wav");
            MediaEnv.Ffmpeg("-i", P(@"media\tone.wav"), "-b:a", "96k", P(@"media\tone.mp3"));
            MediaEnv.Ffmpeg("-f", "lavfi", "-i", "testsrc2=s=320x240:r=15", "-t", "4", "-pix_fmt", "yuv420p", DirOf(P(@"media\clip.mp4")));
            MediaEnv.Ffmpeg("-i", P(@"media\clip.mp4"), "-vf", "scale=160:120", "-pix_fmt", "yuv420p", P(@"media\clip_small.mp4"));
        }

        // edge cases
        Put(@"edge\empty1.txt", Array.Empty<byte>()); Put(@"edge\empty2.txt", Array.Empty<byte>());
        var ro = Put(@"edge\readonly.bin", TestEnv.Bytes(40, 30_000)); CopyTo(ro, @"edge\readonly copy.bin");
        File.SetAttributes(ro, FileAttributes.ReadOnly); File.SetAttributes(P(@"edge\readonly copy.bin"), FileAttributes.ReadOnly | FileAttributes.Archive);
        var hid = Put(@"edge\hidden.bin", TestEnv.Bytes(41, 20_000)); CopyTo(hid, @"edge\visible twin of hidden.bin"); File.SetAttributes(hid, FileAttributes.Hidden);
        var sys = Put(@"edge\system.bin", TestEnv.Bytes(42, 20_000)); CopyTo(sys, @"edge\twin of system.bin"); File.SetAttributes(sys, FileAttributes.System);
        var deep = string.Join(@"\", Enumerable.Repeat("a_rather_long_folder_name_segment", 10));          // > 260 characters
        Put(deep + @"\deep file.dat", TestEnv.Bytes(43, 12_000)); Put(@"edge\shallow twin of deep file.dat", TestEnv.Bytes(43, 12_000));
        var nested = string.Join(@"\", Enumerable.Range(0, 30).Select(i => "n" + i));
        Put(nested + @"\bottom.dat", TestEnv.Bytes(44, 1500));
        Put(@"edge\locked.bin", TestEnv.Bytes(45, 25_000)); Put(@"edge\locked twin.bin", TestEnv.Bytes(45, 25_000));
        Put(@"edge\weird.name.with.dots.tar.gz.bak", TestEnv.Bytes(46, 2048));
        var withStream = Put(@"edge\with stream.txt", Encoding.UTF8.GetBytes("main content"));
        try { File.WriteAllText(withStream + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n"); } catch { /* ADS not supported here: the stream column stays empty */ }
        Put(@"edge\denied\secret.bin", TestEnv.Bytes(47, 10_000)); Put(@"edge\twin of secret.bin", TestEnv.Bytes(47, 10_000));
        Deny(DeniedFile, FileSystemRights.ReadData, dir: false);
        Junction(P(@"edge\loop to root"), _e.Files);                                                      // a folder link back to the top: a loop if followed blindly

        // many small files (every 10th one has a twin) and, for the full run, large files
        for (int i = 0; i < 1500; i++) { int key = i % 10 == 1 ? i - 1 : i; Put($@"small\{i / 100:D2}\f{i:D4}.dat", TestEnv.Bytes(1000 + key, 1024 + key % 3000)); }
        if (large)
        {
            var big = TestEnv.Bytes(50, 48 << 20);
            Put(@"big\big1.bin", big); Put(@"big\big2.bin", big);
            big[24 << 20] ^= 0x5A; Put(@"big\big3 same size one byte differs in the middle.bin", big);   // same size, same head/middle?/tail windows: only SHA-256 tells
        }
    }

    private static string DirOf(string p) { Directory.CreateDirectory(Path.GetDirectoryName(p)!); return p; }

    private static void Junction(string link, string target)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "/c", "mklink", "/J", link, target }) psi.ArgumentList.Add(a);
        using var p = System.Diagnostics.Process.Start(psi)!; p.WaitForExit(20_000);
        Assert.True(Directory.Exists(link), "junction could not be created");
    }

    private void Deny(string path, FileSystemRights rights, bool dir)
    {
        var rule = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, rights, AccessControlType.Deny);
        if (dir) { var di = new DirectoryInfo(path); var s = di.GetAccessControl(); s.AddAccessRule(rule); di.SetAccessControl(s); }
        else { var fi = new FileInfo(path); var s = fi.GetAccessControl(); s.AddAccessRule(rule); fi.SetAccessControl(s); }
        _aclUndo.Add((path, rule, dir));
    }

    private void UndoAcls()
    {
        for (int i = _aclUndo.Count - 1; i >= 0; i--)
        {
            var (path, rule, dir) = _aclUndo[i];
            try
            {
                if (dir) { var di = new DirectoryInfo(path); var s = di.GetAccessControl(); s.RemoveAccessRule(rule); di.SetAccessControl(s); }
                else { var fi = new FileInfo(path); var s = fi.GetAccessControl(); s.RemoveAccessRule(rule); fi.SetAccessControl(s); }
            }
            catch { }
        }
        _aclUndo.Clear();
    }

    // ------------------------------------------------------------------ snapshot
    private sealed record Entry(string Kind, long Size, long Created, long Written, FileAttributes Attr, string Sha, string Acl, string Streams);

    private sealed record Snap(SortedDictionary<string, Entry> Entries, Dictionary<string, long> Accessed);

    /// <summary>Everything the user could notice about the dataset. Folder links are recorded with their target and NOT followed.</summary>
    private Snap Snapshot()
    {
        var map = new SortedDictionary<string, Entry>(StringComparer.Ordinal); var acc = new Dictionary<string, long>(StringComparer.Ordinal);
        void Walk(DirectoryInfo d)
        {
            foreach (var fsi in d.EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, RecurseSubdirectories = false, IgnoreInaccessible = false }))
            {
                var rel = Path.GetRelativePath(_e.Files, fsi.FullName);
                fsi.Refresh();      // the times a folder listing returns are NTFS's cached copy in the parent folder, which lags behind (seen: a folder's write time "changed" between two snapshots although nothing touched it); ask the entry itself
                string acl; try { acl = (fsi is DirectoryInfo di0 ? (FileSystemSecurity)di0.GetAccessControl() : ((FileInfo)fsi).GetAccessControl()).GetSecurityDescriptorSddlForm(AccessControlSections.Access | AccessControlSections.Owner); } catch (Exception ex) { acl = "acl-unreadable:" + ex.GetType().Name; }
                acc[rel] = fsi.LastAccessTimeUtc.Ticks;
                if (fsi is DirectoryInfo di)
                {
                    bool link = (di.Attributes & FileAttributes.ReparsePoint) != 0;
                    map[rel] = new Entry(link ? "link->" + di.LinkTarget : "dir", 0, di.CreationTimeUtc.Ticks, di.LastWriteTimeUtc.Ticks, di.Attributes, "", acl, Streams(di.FullName));
                    if (!link) Walk(di);
                }
                else
                {
                    var fi = (FileInfo)fsi;
                    string sha;
                    try { using var s = new FileStream(fi.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); sha = Convert.ToHexString(SHA256.HashData(s)); }
                    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { sha = "unreadable-by-the-test:" + ex.GetType().Name; }
                    map[rel] = new Entry("file", fi.Length, fi.CreationTimeUtc.Ticks, fi.LastWriteTimeUtc.Ticks, fi.Attributes, sha, acl, Streams(fi.FullName));
                }
            }
        }
        Walk(new DirectoryInfo(_e.Files));
        return new Snap(map, acc);
    }

    private void AssertUnchanged(Snap before, string mode, Func<string, bool>? ignore = null)
    {
        var after = Snapshot();
        bool Keep(string k) => ignore == null || !ignore(k);
        var added = after.Entries.Keys.Where(Keep).Except(before.Entries.Keys).ToList();
        var removed = before.Entries.Keys.Where(Keep).Except(after.Entries.Keys).ToList();
        var changed = before.Entries.Where(kv => Keep(kv.Key) && after.Entries.TryGetValue(kv.Key, out var a) && a != kv.Value).Select(kv => $"{kv.Key}: {kv.Value} -> {after.Entries[kv.Key]}").ToList();
        int accessChanged = before.Accessed.Count(kv => Keep(kv.Key) && after.Accessed.TryGetValue(kv.Key, out var t) && t != kv.Value);
        _out.WriteLine($"[{mode}] entries {before.Entries.Count(kv => Keep(kv.Key))} checked: added {added.Count}, removed {removed.Count}, changed {changed.Count}; last-access time changed on {accessChanged} (Windows setting, not asserted)");
        Assert.True(added.Count == 0, $"[{mode}] new entries in the scanned folder: " + string.Join(", ", added));
        Assert.True(removed.Count == 0, $"[{mode}] entries disappeared: " + string.Join(", ", removed));
        Assert.True(changed.Count == 0, $"[{mode}] entries changed:\n" + string.Join("\n", changed));
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FindStreamData { public long StreamSize; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 296)] public string Name; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr FindFirstStreamW(string path, int level, out FindStreamData data, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool FindNextStreamW(IntPtr h, out FindStreamData data);
    [DllImport("kernel32.dll")] private static extern bool FindClose(IntPtr h);

    /// <summary>Named alternate data streams (name:size), read through FindFirstStreamW (metadata only).</summary>
    private static string Streams(string path)
    {
        var l = new List<string>();
        var h = FindFirstStreamW(@"\\?\" + path, 0, out var d, 0);
        if (h == new IntPtr(-1)) return "";
        try { do { if (d.Name != "::$DATA") l.Add($"{d.Name}:{d.StreamSize}"); } while (FindNextStreamW(h, out d)); }
        finally { FindClose(h); }
        return string.Join(";", l);
    }

    // ------------------------------------------------------------------ helpers
    private sealed class Sync<T>(Action<T> a) : IProgress<T> { public void Report(T v) => a(v); }

    private ScanOptions Defaults(Action<ScanOptions>? tweak = null) { var o = new ScanOptions { Roots = { _e.Files } }; tweak?.Invoke(o); return o; }   // the shipped defaults (Balanced)

    private (ScanEngine Engine, Store Store, Database Db) FreshEngine(string name)
    {
        var db = new Database(Path.Combine(_e.Root, "data-" + name, "t.db")); var st = new Store(db);
        return (new ScanEngine(st, NullLog.Instance, new ToolLocator(), AnalyzerRegistry.Discover()), st, db);
    }

    private static List<string> Signature(Store st, long scanId) =>
        st.QueryGroups(new GroupQuery { ScanId = scanId, Take = 100000 }).Select(g => st.LoadGroup(g.Id)!)
          .Select(g => g.Kind + ":" + string.Join("|", g.Members.Select(m => m.File.Path).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))).OrderBy(x => x, StringComparer.Ordinal).ToList();

    private void Report(string mode, ScanSummary s)
    {
        _out.WriteLine($"[{mode}] files {s.FilesIndexed}, exact groups {s.ExactGroups}, similar groups {s.SimilarGroups}, errors {s.Errors}, cancelled {s.Cancelled}, {s.Elapsed.TotalSeconds:0.0} s");
        foreach (var f in s.Report?.Families ?? new()) _out.WriteLine($"    {f.Kind}: eligible {f.Eligible}, analysed {f.Analyzed}, from cache {f.FromCache}, unreadable {f.Unreadable}, failed {f.Failed}");
    }

    // ------------------------------------------------------------------ the audit
    [Fact]
    public async Task Every_scan_mode_with_every_analyzer_leaves_every_byte_time_attribute_acl_and_stream_of_the_dataset_unchanged()
    {
        Build(large: true);
        _out.WriteLine($"ffmpeg present: {MediaEnv.ToolsPresent}; data folder outside the dataset: {_e.Root}\\data");
        var before = Snapshot();
        Assert.Contains(before.Entries, kv => kv.Value.Streams.Contains("Zone.Identifier"));                  // the snapshot does see alternate streams
        Assert.StartsWith("unreadable-by-the-test", before.Entries[Path.GetRelativePath(_e.Files, DeniedFile)].Sha);

        // 1. shipped defaults, while another program holds one file exclusively, one file keeps growing and one vanishes mid-scan
        Put(@"..\live\growing.log", Array.Empty<byte>());
        using (var lockHolder = new FileStream(P(@"edge\locked.bin"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var live = Path.Combine(_e.Root, "live"); // outside the snapshot, inside a second root
            var vanish = Path.Combine(live, "vanishing.bin"); File.WriteAllBytes(vanish, TestEnv.Bytes(60, 70_000)); File.WriteAllBytes(Path.Combine(live, "twin.bin"), TestEnv.Bytes(60, 70_000));
            using var stop = new CancellationTokenSource();
            var writer = Task.Run(async () => { while (!stop.IsCancellationRequested) { File.AppendAllText(Path.Combine(live, "growing.log"), new string('x', 4000)); File.WriteAllBytes(Path.Combine(live, "twin of growing.log"), File.ReadAllBytes(Path.Combine(live, "growing.log"))); await Task.Delay(5); } });
            int vanished = 0;
            var progress = new Sync<ScanProgress>(p => { if (p.Stage == ScanStage.Fingerprinting && Interlocked.Exchange(ref vanished, 1) == 0) File.Delete(vanish); });
            var s1 = await _e.Engine.RunAsync(Defaults(o => o.Roots.Add(live)), progress);
            stop.Cancel(); await writer;
            Report("defaults + locked/growing/vanishing", s1);
            Assert.False(s1.Cancelled);
            Assert.True(s1.ExactGroups >= 8, "exact groups found: " + s1.ExactGroups);
            var fam = s1.Report!.Families.ToDictionary(f => f.Kind);
            Assert.True(fam["image"].Analyzed >= 10); Assert.True(fam["document"].Analyzed >= 3); Assert.True(fam["archive"].Analyzed >= 2);
            if (MediaEnv.ToolsPresent) { Assert.True(fam["audio"].Analyzed >= 2); Assert.True(fam["video"].Analyzed >= 2); }
            var groups = Signature(_e.Store, s1.ScanId);
            Assert.DoesNotContain(groups, g => g.Contains("big3", StringComparison.Ordinal));                 // same size, one byte different: never called a copy
            Assert.DoesNotContain(groups, g => g.Contains("locked.bin", StringComparison.Ordinal) && g.StartsWith("Exact"));   // could not be read: never grouped on a guess
            Assert.Contains(groups, g => g.StartsWith("Exact") && g.Contains("big1.bin") && g.Contains("big2.bin"));
        }
        AssertUnchanged(before, "defaults");

        // 2. hard-disk friendly + hidden + system + following folder links (the loop must end)
        var s2 = await _e.Engine.RunAsync(Defaults(o => { o.Performance.HddFriendly = true; o.IncludeHidden = true; o.ExcludeSystemFolders = false; o.FollowReparsePoints = true; }));
        Report("HDD-friendly, hidden, system, links followed", s2);
        Assert.False(s2.Cancelled);
        AssertUnchanged(before, "hdd+links");

        // 3. power saver, high performance, warm rescan
        foreach (var mode in new[] { PerformanceMode.PowerSaver, PerformanceMode.HighPerformance, PerformanceMode.Balanced })
        {
            var s = await _e.Engine.RunAsync(Defaults(o => o.Performance.Mode = mode));
            Report(mode.ToString(), s);
            AssertUnchanged(before, mode.ToString());
        }

        // 4. cancelled in the middle of reading content; paused and resumed
        using (var cts = new CancellationTokenSource())
        {
            var sc = await _e.Engine.RunAsync(Defaults(o => o.AnalyzeImages = true), new Sync<ScanProgress>(p => { if (p.Stage == ScanStage.Fingerprinting) cts.Cancel(); }), null, cts.Token);
            Report("cancelled", sc);
            AssertUnchanged(before, "cancelled");
        }
        var control = new ScanControl(); int paused = 0;
        var sp = await _e.Engine.RunAsync(Defaults(), new Sync<ScanProgress>(p => { if (p.Stage == ScanStage.Fingerprinting && Interlocked.Exchange(ref paused, 1) == 0) { control.Pause(); _ = Task.Delay(700).ContinueWith(_ => control.Resume()); } }), control);
        Report("paused + resumed", sp);
        Assert.False(sp.Cancelled);
        AssertUnchanged(before, "paused");

        // 5. find-similar-to-a-file, and the photo quality pass of the Photos page (no model needed)
        var rs = await new ReferenceSearchService(_e.Store, NullLog.Instance, new ToolLocator(), AnalyzerRegistry.Discover())
            .RunAsync(new ReferenceSearchOptions { ReferencePath = P(@"img\orig_0.jpg"), Roots = { _e.Files } });
        _out.WriteLine($"[reference search] matches {rs.Matches.Count}");
        AssertUnchanged(before, "reference search");
        using (var pi = new PhotoIntelligence(_e.Store, new ModelStore(Path.Combine(_e.Root, "models")), NullLog.Instance, new ToolLocator()))
        {
            var q = await pi.IndexAsync(new[] { _e.Files }, new IndexOptions(false, false, false, false, Quality: true), new PerformanceSettings { HddFriendly = true }, null, CancellationToken.None);
            _out.WriteLine($"[photo quality] photos {q.Photos}, analysed {q.NewlyAnalysed}, failed {q.Failed}");
        }
        AssertUnchanged(before, "photo quality");

        // 6. two scans at the same moment on the same index
        var (e2, st2, _) = FreshEngine("concurrent");
        using (st2)
        {
            var both = await Task.WhenAll(Run(_e.Engine), Run(e2));
            _out.WriteLine("[concurrent] " + string.Join("; ", both));
        }
        AssertUnchanged(before, "concurrent");
        _out.WriteLine("Last-access updates on this machine are controlled by 'fsutil behavior query disablelastaccess'.");

        async Task<string> Run(ScanEngine en) { try { var s = await en.RunAsync(Defaults()); return $"ok {s.ExactGroups}/{s.SimilarGroups}"; } catch (Exception ex) { return "failed: " + ex.GetType().Name; } }
    }

    [Fact]
    public async Task A_scan_with_write_delete_and_attribute_rights_denied_on_every_file_and_folder_finds_exactly_the_same_groups()
    {
        Build(large: false);
        var (open, openStore, _) = FreshEngine("open");
        List<string> expected;
        using (openStore) expected = Signature(openStore, (await open.RunAsync(Defaults())).ScanId);
        Assert.NotEmpty(expected);

        var write = FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.WriteAttributes | FileSystemRights.WriteExtendedAttributes | FileSystemRights.Delete;
        foreach (var d in Directory.EnumerateDirectories(_e.Files, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }).Append(_e.Files))
            Deny(d, write | FileSystemRights.DeleteSubdirectoriesAndFiles, dir: true);
        foreach (var f in Directory.EnumerateFiles(_e.Files, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            Deny(f, write, dir: false);
        Assert.Throws<UnauthorizedAccessException>(() => File.AppendAllText(P(@"docs\notes.txt"), "x"));       // the protection is really in force
        Assert.Throws<UnauthorizedAccessException>(() => File.WriteAllText(P(@"docs\new file.txt"), "x"));

        var before = Snapshot();
        var (prot, protStore, _) = FreshEngine("protected");
        using (protStore)
        {
            var s = await prot.RunAsync(Defaults());
            Report("write access denied", s);
            Assert.Equal(expected, Signature(protStore, s.ScanId));
            var s2 = await prot.RunAsync(Defaults(o => o.Performance.HddFriendly = true));
            Assert.Equal(expected, Signature(protStore, s2.ScanId));
        }
        AssertUnchanged(before, "write access denied");
    }

    [Fact]
    public async Task Hard_disk_friendly_reading_finds_exactly_the_same_groups_as_the_default_on_a_fresh_index()
    {
        Build(large: false);
        var (a, sa, _) = FreshEngine("balanced"); var (b, sb, _) = FreshEngine("hdd");
        using (sa) using (sb)
        {
            var ra = await a.RunAsync(Defaults());
            var rb = await b.RunAsync(Defaults(o => o.Performance.HddFriendly = true));
            Report("balanced (fresh)", ra); Report("HDD-friendly (fresh)", rb);
            Assert.Equal(Signature(sa, ra.ScanId), Signature(sb, rb.ScanId));
            Assert.True(ra.SimilarGroups > 0, "the dataset must exercise similarity too");
        }
    }

    [Fact]
    public async Task A_database_that_fails_in_the_middle_of_a_scan_stops_the_scan_and_leaves_the_dataset_untouched()
    {
        Build(large: false);
        var before = Snapshot();
        int broken = 0;
        var progress = new Sync<ScanProgress>(p =>
        {
            if (p.Stage == ScanStage.Analyzing && Interlocked.Exchange(ref broken, 1) == 0)
                using (var c = _e.Store.OpenRead()) Database.Exec(c, "DROP TABLE features;");                  // the index loses a table while the scan writes to it
        });
        Exception? failure = null; ScanSummary? s = null;
        try { s = await _e.Engine.RunAsync(Defaults(), progress); } catch (Exception ex) { failure = ex; }
        _out.WriteLine("[database failure] " + (failure != null ? "scan stopped: " + failure.GetType().Name + ": " + failure.Message : $"scan ended: errors {s!.Errors}"));
        Assert.Equal(1, broken);
        AssertUnchanged(before, "database failure");
    }

    private sealed class Exploding : IContentAnalyzer
    {
        public string Kind => "image"; public int Version => 999; public FileCategory Category => FileCategory.Image;
        public bool Supports(string ext) => true;
        public FeatureResult? Extract(AnalysisInput input, CancellationToken ct) => throw new IOException("simulated read error on " + input.File.Path);
        public IReadOnlyList<SimilarPair> Match(IReadOnlyList<FeatureItem> items, MatchContext ctx, CancellationToken ct) => throw new InvalidOperationException("simulated matcher crash");
    }

    [Fact]
    public async Task Read_errors_and_a_crashing_analyzer_are_reported_and_never_touch_any_file()
    {
        Build(large: false);
        var before = Snapshot();
        var db = new Database(Path.Combine(_e.Root, "data-explode", "t.db"));
        using var st = new Store(db);
        var s = await new ScanEngine(st, NullLog.Instance, new ToolLocator(), new IContentAnalyzer[] { new Exploding() }).RunAsync(Defaults());
        Report("crashing analyzer", s);
        Assert.True(s.Errors > 0);
        Assert.True(s.ExactGroups > 0);                                                                           // the exact check still worked
        AssertUnchanged(before, "crashing analyzer");
    }
}
