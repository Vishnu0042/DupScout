using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DupScout.Core.Ai;
using DupScout.Core.Ai.Faces;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;
using DupScout.Core.Quarantine;
using DupScout.Core.Scanning;
using DupScout.Tests.Engine;

namespace DupScout.Tests.Safety;

/// <summary>5.1.1 security review: file identity signatures, model receipts and folders, protected-path spellings, log pruning, portable mode, journal entries, network and logging.</summary>
public sealed class SecurityReviewTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "dupscout-sec-" + Guid.NewGuid().ToString("N")[..10]);
    public SecurityReviewTests() => Directory.CreateDirectory(_root);
    public void Dispose()
    {
        try { foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal); } catch { }
        try { Directory.Delete(_root, true); } catch { }
    }
    string P(params string[] parts) => Path.Combine(new[] { _root }.Concat(parts).ToArray());

    static string RepoRoot() { var d = new DirectoryInfo(AppContext.BaseDirectory); while (d != null && !File.Exists(Path.Combine(d.FullName, "DupScout.sln"))) d = d.Parent; return d!.FullName; }
    static int Run(string exe, string args) { var psi = new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true }; using var p = Process.Start(psi)!; p.StandardOutput.ReadToEnd(); p.StandardError.ReadToEnd(); p.WaitForExit(); return p.ExitCode; }
    static void Junction(string link, string target) { Assert.True(Run("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") == 0 && Directory.Exists(link), "could not create the junction used by the test"); }
    static void DropJunction(string link) { if (Directory.Exists(link)) Directory.Delete(link, false); }     // test cleanup: removes only the link, never its target

    // ================================================================ file identity: size + QuickHash

    static string Quick(string path) { var fi = new FileInfo(path); return Hasher.QuickHash(path, fi.Length).Quick; }
    string Make(string name, byte[] data) { var p = P(name); Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllBytes(p, data); return p; }
    static byte[] Rnd(int n, int seed) { var b = new byte[n]; new Random(seed).NextBytes(b); return b; }

    [Fact]
    public void QuickHash_reads_a_file_of_up_to_64_KB_completely_so_any_single_byte_change_in_a_small_photo_changes_the_signature()
    {
        foreach (int size in new[] { 1, 2, 100, 4096, 65_535, 65_536 })
        {
            var a = Rnd(size, size); var pa = Make($"s{size}a", a); var q = Quick(pa);
            foreach (int pos in new[] { 0, size / 3, size / 2, size - 1 }.Distinct())
            {
                var b = (byte[])a.Clone(); b[pos] ^= 1; Assert.NotEqual(q, Quick(Make($"s{size}b{pos}", b)));
            }
        }
    }

    [Fact]
    public void QuickHash_of_a_file_between_64_and_192_KB_reads_only_its_first_64_KB_although_the_comment_said_whole_file()
    {
        // Known limit, pinned so that changing it is a deliberate act: Sample(0) is limited to SampleBytes, so for 64 KB < size <= 192 KB the signature is size + the first 64 KB.
        // Changing the value would change every stored "size:quick" signature (decisions of People, the verdict cache and the feature stamps compare it), so it was documented, not changed.
        int size = 150_000; var a = Rnd(size, 11); var q = Quick(Make("mid-a", a)); int w = Hasher.SampleBytes;
        var head = (byte[])a.Clone(); head[w - 1] ^= 1; Assert.NotEqual(q, Quick(Make("mid-h", head)));
        foreach (int pos in new[] { w, 100_000, size - 1 }) { var b = (byte[])a.Clone(); b[pos] ^= 1; Assert.Equal(q, Quick(Make($"mid-{pos}", b))); }
    }

    [Fact]
    public void QuickHash_of_zero_length_files_is_one_shared_value_and_such_files_carry_no_faces()
    {
        var e1 = Make("e1", Array.Empty<byte>()); var e2 = Make("e2", Array.Empty<byte>()); var one = Make("one", new byte[] { 7 });
        Assert.Equal(Quick(e1), Quick(e2));            // every empty file has the same signature "0:xxxx": harmless, an empty file has no content, no face and no decision to inherit
        Assert.NotEqual(Quick(e1), Quick(one));
        Assert.Empty(FaceBlob.Read(Array.Empty<byte>()) ?? new List<FaceRecord>());
    }

    [Fact]
    public void QuickHash_of_a_big_file_covers_exactly_three_64_KB_windows_and_the_size_so_two_files_that_differ_only_elsewhere_collide_by_design()
    {
        int size = 1_000_000; var a = Rnd(size, 5); var pa = Make("big-a", a); var q = Quick(pa);
        void Flip(string name, int pos, bool expectDifferent)
        {
            var b = (byte[])a.Clone(); b[pos] ^= 0xFF; var changed = Quick(Make(name, b)) != q;
            Assert.True(changed == expectDifferent, $"offset {pos}: expected {(expectDifferent ? "a different" : "the same")} signature");
        }
        int w = Hasher.SampleBytes, mid = size / 2 - w / 2;
        Flip("f0", 0, true); Flip("f1", w - 1, true);                         // head window [0, 64 KB)
        Flip("f2", mid, true); Flip("f3", mid + w - 1, true);                 // middle window
        Flip("f4", size - w, true); Flip("f5", size - 1, true);               // tail window
        Flip("g1", w, false); Flip("g2", 300_000, false); Flip("g3", mid - 1, false); Flip("g4", mid + w, false); Flip("g5", size - w - 1, false);   // everything between the windows is NOT covered
        // the same size with different bytes in the gaps is the known limit: 192 KB of 1,000,000 bytes (19.7 %) are read. A photo of 3 MB is covered by 6.3 %, 12 MB by 1.6 %.
        Assert.Equal(0.1966, 3.0 * w / size, 3);
    }

    // ================================================================ model receipts

    static byte[] Data(int size, int seed) => Rnd(size, seed);
    static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();
    static ModelInfo Fake(string id, byte[] data) => new(id, "Fake", ModelRole.Faces, "x", "x", "v1", "MIT", "", "local", 1, 0, "", new[] { new ModelFile("m.onnx", "https://huggingface.co/x", data.Length, Sha(data)) });
    (ModelStore Store, ModelInfo Model) Installed(string id)
    {
        var data = Data(50_000, id.Length); var m = Fake(id, data);
        var src = P("src-" + id); Directory.CreateDirectory(src); File.WriteAllBytes(Path.Combine(src, "m.onnx"), data);
        var store = new ModelStore(P("models")); store.Import(m, src); return (store, m);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("\"text\"")]
    [InlineData(@"{""Id"":""x"",""Fingerprint"":""y""}")]
    [InlineData(@"{""Id"":""x"",""Fingerprint"":""y"",""Files"":null}")]
    [InlineData(@"{""Id"":""x"",""Fingerprint"":""y"",""Files"":[null]}")]
    [InlineData(@"{""Id"":""x"",""Fingerprint"":""y"",""Files"":[{""Name"":""..\\..\\evil.bin"",""Bytes"":1,""Sha256"":""a"",""MTimeTicks"":1}]}")]
    [InlineData(@"{""Id"":""x"",""Fingerprint"":""y"",""Files"":[{""Name"":""C:\\Windows\\notepad.exe"",""Bytes"":1,""Sha256"":""a"",""MTimeTicks"":1}]}")]
    [InlineData(@"{""Id"":""x"",""Fingerprint"":""y"",""Files"":[{""Name"":null,""Bytes"":1,""Sha256"":""a"",""MTimeTicks"":1}]}")]
    public void A_damaged_hand_made_or_hostile_receipt_never_crashes_a_check_and_only_means_not_verified_yet(string content)
    {
        var (store, m) = Installed("fake-rc-" + Math.Abs(content.GetHashCode() % 100000));
        File.WriteAllText(store.PathOf(m.Id, ModelStore.ReceiptName), content);
        var s = store.State(m);                                   // used to throw ArgumentNullException for a receipt without a file list
        Assert.True(s.Installed); Assert.True(s.Unverified); Assert.Null(s.LastVerifiedUtc);
        Assert.Equal(m.Fingerprint, store.InstalledFingerprint(m));
        Assert.Empty(store.QuickCheckAll());
        Assert.True(store.Verify(m).Ok);                           // a real check heals it: a valid receipt is written again
        Assert.False(store.State(m).Unverified);
    }

    [Fact]
    public void A_receipt_of_a_huge_size_is_ignored_without_being_read()
    {
        var (store, m) = Installed("fake-rc-huge");
        using (var fs = new FileStream(store.PathOf(m.Id, ModelStore.ReceiptName), FileMode.Create)) { fs.SetLength(8 << 20); }
        Assert.True(store.State(m).Unverified);
    }

    [Fact]
    public void A_receipt_cannot_make_a_damaged_model_look_installed()
    {
        var (store, m) = Installed("fake-rc-forged");
        var p = store.PathOf(m.Id, "m.onnx"); using (var fs = new FileStream(p, FileMode.Open)) fs.SetLength(100);     // truncated model, receipt untouched
        Assert.False(store.State(m).Installed);                                                                       // the size check does not depend on the receipt
        Assert.False(store.Verify(m).Ok);
    }

    [Fact]
    public void A_model_folder_that_is_a_junction_is_removed_as_a_link_and_the_place_it_pointed_to_is_untouched()
    {
        var models = P("models"); Directory.CreateDirectory(models);
        var outside = P("outside"); Directory.CreateDirectory(Path.Combine(outside, "sub")); File.WriteAllText(Path.Combine(outside, "keep.txt"), "mine"); File.WriteAllText(Path.Combine(outside, "sub", "keep2.txt"), "mine too");
        var store = new ModelStore(models);
        var link = Path.Combine(models, "fake-link"); Junction(link, outside);
        try { store.Remove("fake-link"); } finally { DropJunction(link); }
        Assert.False(Directory.Exists(link)); Assert.True(File.Exists(Path.Combine(outside, "keep.txt"))); Assert.True(File.Exists(Path.Combine(outside, "sub", "keep2.txt")));
        // a junction INSIDE a model folder (and inside an abandoned download) is not followed either
        var inner = Path.Combine(models, "fake-nested"); Directory.CreateDirectory(inner); Junction(Path.Combine(inner, "escape"), outside);
        store.Remove("fake-nested"); Assert.False(Directory.Exists(inner)); Assert.True(File.Exists(Path.Combine(outside, "keep.txt")));
        var stale = Path.Combine(models, "fake-stale.download"); Directory.CreateDirectory(stale); Junction(Path.Combine(stale, "escape"), outside);
        Directory.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddDays(-40));
        store.CleanStale(TimeSpan.FromDays(14)); Assert.True(File.Exists(Path.Combine(outside, "keep.txt")), "the target of a link inside a stale download must survive");
        Assert.True(File.Exists(Path.Combine(outside, "sub", "keep2.txt")));
    }

    [Fact]
    public void Verify_of_a_model_folder_that_is_a_junction_reads_through_it_and_writes_only_its_receipt()
    {
        var data = Data(50_000, 9); var m = Fake("fake-vj", data);
        var real = P("realmodel"); Directory.CreateDirectory(real); File.WriteAllBytes(Path.Combine(real, "m.onnx"), data); File.WriteAllText(Path.Combine(real, "other.txt"), "x");
        var models = P("models2"); Directory.CreateDirectory(models); var link = Path.Combine(models, m.Id); Junction(link, real);
        try
        {
            var store = new ModelStore(models); Assert.True(store.Verify(m).Ok);
            Assert.Equal(new[] { ".dupscout-model.json", "m.onnx", "other.txt" }.OrderBy(x => x), Directory.GetFiles(real).Select(Path.GetFileName).OrderBy(x => x));
            Assert.Equal(data, File.ReadAllBytes(Path.Combine(real, "m.onnx")));
        }
        finally { DropJunction(link); }
    }

    [Fact]
    public void Catalogue_ids_and_file_names_are_plain_names_so_no_path_can_be_built_from_them()
    {
        var bad = Path.GetInvalidFileNameChars();
        foreach (var m in ModelCatalog.All)
        {
            Assert.Matches("^[a-z0-9][a-z0-9.-]*$", m.Id);
            foreach (var f in m.Files)
            {
                Assert.Equal(Path.GetFileName(f.Name), f.Name); Assert.True(f.Name.IndexOfAny(bad) < 0 && !f.Name.StartsWith('.') && !f.Name.Contains(".."), f.Name);
                Assert.Matches("^[0-9a-f]{64}$", f.Sha256); Assert.True(f.Bytes > 0);
                Assert.Equal(Path.Combine(P("m"), m.Id, f.Name), new ModelStore(P("m")).PathOf(m.Id, f.Name));
            }
        }
        // importing from a folder uses the catalogue name only: a user-chosen folder cannot add a path of its own
        Assert.Throws<ArgumentException>(() => new ModelStore(P("m")).Import("../evil", P("m")));
    }

    [Fact]
    public void ModelStore_refuses_every_spelling_of_a_path_outside_its_folder()
    {
        var models = P("mroot"); Directory.CreateDirectory(models); var victim = P("victim"); Directory.CreateDirectory(victim); File.WriteAllText(Path.Combine(victim, "v.txt"), "x");
        var store = new ModelStore(models);
        foreach (var p in new[] { victim, models, models + @"\..\victim", models + @"\.", models + "-evil", Path.Combine(models, "..", "victim"), @"\\?\" + victim, models + @"\sub\..\..\victim" })
            Assert.ThrowsAny<InvalidOperationException>(() => store.DeleteDir(p));
        Assert.True(File.Exists(Path.Combine(victim, "v.txt")));
        Assert.Throws<InvalidOperationException>(() => store.Remove(@"..\victim")); Assert.True(File.Exists(Path.Combine(victim, "v.txt")));
    }

    // ================================================================ protected places, every spelling

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern uint GetShortPathNameW(string longPath, StringBuilder shortPath, uint len);
    static string Short(string p) { var sb = new StringBuilder(260); return GetShortPathNameW(p, sb, 260) is > 0 and < 260 ? sb.ToString() : p; }

    [Fact]
    public void Windows_and_program_folders_are_recognised_whatever_way_the_path_is_spelled()
    {
        string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows), pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var spellings = new List<string>
        {
            win + @"\System32\x.dll", win.ToUpperInvariant() + @"\system32\X.DLL", win.ToLowerInvariant() + @"\System32\x.dll",
            @"\\?\" + win + @"\System32\x.dll", @"\\.\" + win + @"\System32\x.dll", @"\\?\" + win.ToLowerInvariant() + @"\System32\x.dll",
            @"\\?\" + win + @"\Temp\..\System32\x.dll", win + @"\Temp\..\System32\x.dll",
            win + @"\\System32\\x.dll", win.Replace('\\', '/') + "/System32/x.dll",
            win + @"\System32\x.dll:stream", win + @"\System32\x.dll::$DATA",
            win + @".\System32\x.dll", win + @"\System32.\x.dll", win + @"\System32 \x.dll",
            Short(pf) + @"\Common Files\x.dll", Short(win) + @"\System32\x.dll", @"\\?\" + Short(pf) + @"\x.dll", pf + @"\Common Files\..\x.dll",
        };
        var failures = new List<string>();
        foreach (var s in spellings)
        {
            bool prot; try { prot = ProtectedPaths.IsProtected(s); } catch { prot = true; }
            string? why = null; try { why = ProtectedPaths.RemovalBlockReason(s); } catch { why = "invalid"; }
            if (!prot || why == null) failures.Add($"{s} -> IsProtected={prot}, RemovalBlockReason={(why == null ? "null" : "set")}");
        }
        Assert.True(failures.Count == 0, "not recognised:\n" + string.Join("\n", failures));
    }

    [Fact]
    public void An_ordinary_photo_folder_is_not_protected_in_any_spelling()
    {
        var pics = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Pictures", "Trip", "a.jpg");
        foreach (var s in new[] { pics, @"\\?\" + pics, pics.ToUpperInvariant(), @"D:\Photos\a.jpg", @"\\?\D:\Photos\a.jpg", @"\\server\share\photos\a.jpg", @"\\?\UNC\server\share\photos\a.jpg" })
            Assert.False(ProtectedPaths.IsProtected(s), s);
        Assert.Equal(@"\\server\share\x", ProtectedPaths.Full(@"\\?\UNC\server\share\x")); Assert.Equal(@"D:\x", ProtectedPaths.Full(@"\\?\D:\x"));
    }

    [Fact]
    public void The_service_refuses_device_prefixed_and_short_name_spellings_of_system_files_even_if_the_caller_normalised_them()
    {
        using var e = new TestEnv();
        string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        foreach (var s in new[] { @"\\?\" + win + @"\System32\notepad.exe", @"\\.\" + win + @"\notepad.exe", Short(win) + @"\notepad.exe", @"\\?\" + Short(win) + @"\System32\x.dll" })
        {
            var r = e.Quarantine.Refusal(Path.GetFullPath(s));
            Assert.True(r is { Kind: RefusalKind.Protected }, s);
            var plan = e.Quarantine.Plan("t", new[] { (s, GroupKind.Exact) }); Assert.Empty(plan.Moves);
        }
    }

    [SkippableFact]
    public void A_subst_drive_onto_a_protected_or_review_folder_is_seen_through()
    {
        using var e = new TestEnv();
        var letter = "ZYXWVUTSRQP".Select(c => c.ToString()).FirstOrDefault(l => !Directory.Exists(l + @":\") && !DriveInfo.GetDrives().Any(d => d.Name.StartsWith(l)));
        Skip.If(letter == null, "no free drive letter");
        string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        Skip.If(Run("subst.exe", $"{letter}: \"{win}\"") != 0, "subst is not available");
        try
        {
            var viaDrive = $@"{letter}:\notepad.exe"; Assert.True(File.Exists(viaDrive) || File.Exists(Path.Combine(win, "notepad.exe")));
            if (File.Exists(viaDrive))
            {
                Assert.False(ProtectedPaths.IsProtected(viaDrive), "lexically it is a harmless-looking drive; only the real location tells");
                var r = e.Quarantine.Refusal(viaDrive); Assert.True(r is { Kind: RefusalKind.Protected }, "a Windows file reached through a subst drive was not refused");
                Assert.Equal(Path.GetFullPath(Path.Combine(win, "notepad.exe")), ProtectedPaths.RealPath(viaDrive), ignoreCase: true);
            }
        }
        finally { Run("subst.exe", $"{letter}: /D"); }
        // and a subst drive onto the review folder: a file in it is "already inside the review folder"
        var letter2 = "ZYXWVUTSRQP".Select(c => c.ToString()).FirstOrDefault(l => !Directory.Exists(l + @":\") && !DriveInfo.GetDrives().Any(d => d.Name.StartsWith(l)));
        if (letter2 != null && Run("subst.exe", $"{letter2}: \"{e.Review}\"") == 0)
        {
            try
            {
                File.WriteAllText(Path.Combine(e.Review, "inside.jpg"), "x");
                var r = e.Quarantine.Refusal($@"{letter2}:\inside.jpg"); Assert.True(r is { Kind: RefusalKind.InReviewFolder }, r?.Kind.ToString());
            }
            finally { Run("subst.exe", $"{letter2}: /D"); }
        }
    }

    [Fact]
    public void A_junction_onto_program_files_and_onto_the_review_folder_itself_is_refused()
    {
        using var e = new TestEnv();
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var scan = Path.Combine(e.Files, "links"); Directory.CreateDirectory(scan);
        var toPf = Path.Combine(scan, "pf"); var toReview = Path.Combine(scan, "rev");
        Junction(toPf, pf); Junction(toReview, e.Review);
        try
        {
            File.WriteAllText(Path.Combine(e.Review, "held.jpg"), "x");
            var anyPf = Directory.EnumerateFiles(pf, "*", SearchOption.AllDirectories).FirstOrDefault(f => f.Length < 240);
            if (anyPf != null) Assert.True(e.Quarantine.Refusal(Path.Combine(toPf, Path.GetRelativePath(pf, anyPf))) is { Kind: RefusalKind.Protected });
            Assert.True(e.Quarantine.Refusal(Path.Combine(toReview, "held.jpg")) is { Kind: RefusalKind.InReviewFolder });
            Assert.Empty(e.Quarantine.Plan("t", new[] { (Path.Combine(toReview, "held.jpg"), GroupKind.Exact) }).Moves);
        }
        finally { DropJunction(toPf); DropJunction(toReview); }
    }

    // ================================================================ journal entries

    [Fact]
    public void A_journal_entry_that_points_outside_the_review_folder_is_never_restored_or_deleted()
    {
        using var e = new TestEnv();
        var victim = e.Write("docs/precious.docx", TestEnv.Bytes(3, 5000)); var sha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(victim)));
        var a = e.Write("photos/a.jpg", TestEnv.Bytes(4, 6000)); var b = e.Write("photos/b.jpg", TestEnv.Bytes(4, 6000));
        var plan = e.Quarantine.Plan("t", new[] { (b, GroupKind.Exact) }); var res = e.Quarantine.Execute(plan);
        Assert.Equal(1, res.Succeeded);
        var item = Assert.Single(e.Quarantine.GetItems(res.OpId));
        using (var c = e.Db.Open()) Database_Exec(c, $"UPDATE quarantine_items SET quarantine_path='{victim.Replace("'", "''")}', original_path='{Path.Combine(e.Files, "docs", "moved-away.docx").Replace("'", "''")}' WHERE id={item.Id}");
        var r = e.Quarantine.Restore(res.OpId);
        Assert.Equal(0, r.Succeeded); Assert.Equal(1, r.Failed); Assert.Contains("outside the review folder", e.Quarantine.GetItems(res.OpId).Single().Error ?? "");
        Assert.True(File.Exists(victim)); Assert.Equal(sha, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(victim)))); Assert.False(File.Exists(Path.Combine(e.Files, "docs", "moved-away.docx")));
    }
    static void Database_Exec(Microsoft.Data.Sqlite.SqliteConnection c, string sql) => DupScout.Core.Storage.Database.Exec(c, sql);

    [Fact]
    public void Re_imported_manifests_skip_entries_that_do_not_belong_to_the_review_folder_and_keep_the_others()
    {
        using var e = new TestEnv();
        var man = Path.Combine(e.Review, "_manifests"); Directory.CreateDirectory(man);
        var good = Path.Combine(e.Review, "20260101-000000", "ExactDuplicates", "0001_a.jpg"); Directory.CreateDirectory(Path.GetDirectoryName(good)!); File.WriteAllText(good, "x");
        var outside = e.Write("docs/precious.docx", TestEnv.Bytes(3, 5000));
        string Item(string orig, string q) => $@"{{""OriginalPath"":{JsonSerializer.Serialize(orig)},""QuarantinePath"":{JsonSerializer.Serialize(q)},""Size"":1,""State"":""Moved""}}";
        File.WriteAllText(Path.Combine(man, "op-1.json"), $@"{{""Label"":""x"",""CreatedUtc"":""2026-01-01T00:00:00Z"",""State"":""Completed"",""Items"":[{Item(Path.Combine(e.Files, "a.jpg"), good)},{Item(Path.Combine(e.Files, "z.jpg"), outside)}]}}");
        Assert.Equal(1, e.Quarantine.ReimportManifests());
        var op = Assert.Single(e.Quarantine.ListOps()); var items = e.Quarantine.GetItems(op.Id);
        Assert.Single(items); Assert.Equal(good, items[0].QuarantinePath, ignoreCase: true);
    }

    // ================================================================ face templates of another Windows account

    static float[] Unit(Random r) { var v = new float[FaceBlob.Dim]; for (int i = 0; i < v.Length; i++) v[i] = (float)(r.NextDouble() * 2 - 1); return Norm(v); }
    static float[] Norm(float[] v) { double s = 0; foreach (var x in v) s += (double)x * x; var k = (float)(1 / Math.Sqrt(s)); return v.Select(x => x * k).ToArray(); }
    static float[] Near(float[] c, Random r, double noise) => Norm(c.Select(x => x + (float)((r.NextDouble() * 2 - 1) * noise)).ToArray());
    static FaceRecord Face(float[] emb) => new(.95f, .4f, .4f, .2f, .2f, new float[] { .45f, .47f, .55f, .47f, .5f, .5f, .46f, .55f, .54f, .55f }, 90, 80, emb);

    [Fact]
    public void Face_data_made_under_another_windows_account_is_reported_never_guessed_and_can_be_dropped_without_losing_a_single_correction()
    {
        using var e = new TestEnv(); var roots = new List<string> { @"C:\lib" }; var r = new Random(3); var centre = Unit(r);
        var files = new List<FileRecord>(); var faces = new Dictionary<long, FaceRecord>();
        for (int k = 0; k < 6; k++)
        {
            var f = new FileRecord { QuickHash = "q" + k, Path = $@"C:\lib\p_{k}.jpg", Size = 100, Extension = ".jpg", Category = FileCategory.Image, ModifiedUtc = DateTime.UtcNow, CreatedUtc = DateTime.UtcNow };
            e.Store.UpsertFiles(new[] { f }, 0, touchScan: false); f.QuickHash = "q" + k; e.Store.SaveHashes(new[] { f }); files.Add(f); faces[f.Id] = Face(Near(centre, r, .05));
            e.Store.PutFeatures(new[] { (f.Id, AiKinds.People, 1, 100L, f.ModifiedUtc.Ticks, (string?)"q", FaceBlob.Write(new[] { faces[f.Id] }), (FileMeta?)null) });
        }
        Assert.True(FaceBlob.Encrypt);                                                     // the stored blobs are the production, DPAPI-protected form
        var svc = new PeopleService(e.Store, NullLog.Instance); svc.Rebuild(roots);
        var anna = Assert.Single(svc.People(roots)); svc.Rename(roots, anna.Id, "Anna");
        var linksBefore = e.Store.LoadFaceLinks(); Assert.Equal(6, linksBefore.Count);

        // what a profile change does: the protected body no longer decrypts (here: damaged, which fails the same way as a foreign account)
        foreach (var f in files.Take(2))
        {
            var blob = e.Store.LoadFeatureData(AiKinds.People, new HashSet<long> { f.Id })[f.Id]; Assert.Equal(0xF1, blob[0]); blob[^3] ^= 0xFF;
            e.Store.PutFeatures(new[] { (f.Id, AiKinds.People, 1, 100L, f.ModifiedUtc.Ticks, (string?)"q", blob, (FileMeta?)null) });
        }
        svc.Invalidate();
        Assert.Equal(2, svc.UnreadablePhotos(roots));
        Assert.DoesNotContain(svc.FacesOf(roots, anna.Id), x => x.Path.EndsWith("p_0.jpg") || x.Path.EndsWith("p_1.jpg"));     // not guessed, not shown under anyone

        Assert.Equal(2, TemplateRepair.DiscardUnreadable(e.Store, roots)); svc.Invalidate();
        Assert.Equal(0, svc.UnreadablePhotos(roots));
        Assert.Equal(4, e.Store.FeatureCount(AiKinds.People)); Assert.Equal(linksBefore.Count, e.Store.LoadFaceLinks().Count);
        Assert.Equal("Anna", Assert.Single(e.Store.ListPeopleRows()).Name);
        Assert.Equal(0, TemplateRepair.DiscardUnreadable(e.Store, roots));                  // nothing readable is ever dropped

        foreach (var f in files.Take(2)) e.Store.PutFeatures(new[] { (f.Id, AiKinds.People, 1, 100L, f.ModifiedUtc.Ticks, (string?)"q", FaceBlob.Write(new[] { faces[f.Id] }), (FileMeta?)null) });   // the next analysis
        svc.Invalidate(); svc.Rebuild(roots);
        var again = Assert.Single(svc.People(roots)); Assert.Equal(anna.Id, again.Id); Assert.Equal("Anna", again.Name); Assert.Equal(6, svc.FacesOf(roots, again.Id).Count);
    }

    // ================================================================ logs, temp files, portable mode

    [Fact]
    public void Log_pruning_only_empties_old_dupscout_logs_in_its_own_folder_and_survives_locked_read_only_and_linked_files()
    {
        var logs = P("logs"); Directory.CreateDirectory(logs); var outside = P("outside"); Directory.CreateDirectory(outside);
        string Old(string dir, string name, string text = "paths here") { var p = Path.Combine(dir, name); File.WriteAllText(p, text); File.SetLastWriteTimeUtc(p, DateTime.UtcNow.AddDays(-90)); return p; }
        var old1 = Old(logs, "dupscout-20200101.log"); var old2 = Old(logs, "dupscout-20200102.log"); var ro = Old(logs, "dupscout-2019-ro.log"); var locked = Old(logs, "dupscout-2019-locked.log");   // sorted first: a failure on them must not stop the others
        var fresh = Path.Combine(logs, "dupscout-today.log"); File.WriteAllText(fresh, "today");
        var foreign = Old(logs, "notes.log"); var wrongExt = Old(logs, "dupscout-20200105.log.bak"); var lookalike = Old(logs, "dupscout-20200106.logs");
        var other = Old(outside, "dupscout-20200101.log", "not ours"); var sub = Path.Combine(logs, "dupscout-2020.log.d"); Directory.CreateDirectory(sub);
        var linkDir = Path.Combine(logs, "dupscout-linked.log"); bool link = Run("cmd.exe", $"/c mklink /J \"{linkDir}\" \"{outside}\"") == 0;
        File.SetAttributes(ro, FileAttributes.ReadOnly);
        try
        {
            using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                int n = FileLog.PruneOld(logs, 30);
                Assert.Equal(2, n);                                                                 // the two plain old logs; the read-only and the exclusively locked one are skipped without stopping the run
            }
        }
        finally { File.SetAttributes(ro, FileAttributes.Normal); if (link) DropJunction(linkDir); }
        Assert.Equal(0, new FileInfo(old1).Length); Assert.Equal(0, new FileInfo(old2).Length); Assert.True(new FileInfo(ro).Length > 0); Assert.True(new FileInfo(locked).Length > 0);
        Assert.Equal("today", File.ReadAllText(fresh)); Assert.Equal("paths here", File.ReadAllText(foreign)); Assert.Equal("paths here", File.ReadAllText(wrongExt)); Assert.Equal("paths here", File.ReadAllText(lookalike));
        Assert.Equal("not ours", File.ReadAllText(other)); Assert.True(Directory.Exists(sub));
        Assert.All(Directory.GetFiles(logs), f => Assert.True(File.Exists(f)));                    // nothing deleted
    }

    [Fact]
    public void Portable_mode_is_decided_by_the_existence_of_portable_txt_only_its_content_can_not_redirect_the_data_folder()
    {
        string baseDir = P("app"); Directory.CreateDirectory(baseDir); string local = P("local");
        foreach (var content in new[] { @"..\..\Windows\System32", @"C:\Windows", @"\\server\share\data", "data=C:\\evil", "", "../../evil" })
        {
            File.WriteAllText(Path.Combine(baseDir, AppPaths.PortableMarker), content);
            Assert.Equal(Path.Combine(baseDir, "data"), AppPaths.Resolve(null, baseDir, local));
        }
        File.Delete(Path.Combine(baseDir, AppPaths.PortableMarker)); Directory.CreateDirectory(Path.Combine(baseDir, AppPaths.PortableMarker));     // a folder called portable.txt is not a marker
        Assert.Equal(Path.Combine(local, "DupScout"), AppPaths.Resolve(null, baseDir, local));
    }

    [Fact]
    public void Source_scan_no_app_code_other_than_the_model_downloader_uses_network_apis_or_starts_a_program_with_a_url()
    {
        var net = new Regex(@"HttpClient|WebClient|WebRequest|TcpClient|UdpClient|TcpListener|Socket\b|System\.Net\.|WebSocket|NetworkInformation|Dns\.|WebBrowser|WebView|InternetOpen|URLDownload|WinHttp|FtpWebRequest");
        var startsUrl = new Regex(@"Process\.Start\(.*""https?:|ProcessStartInfo\(\s*""https?:|NavigateUri|Hyperlink");
        var offenders = new List<string>();
        foreach (var f in Directory.EnumerateFiles(Path.Combine(RepoRoot(), "src"), "*.*", SearchOption.AllDirectories).Where(f => f.EndsWith(".cs") || f.EndsWith(".xaml")))
        {
            if (f.Contains(@"\obj\") || f.Contains(@"\bin\") || Path.GetFileName(f) == "ModelDownloader.cs") continue;
            var lines = File.ReadAllLines(f);
            for (int i = 0; i < lines.Length; i++) { var l = lines[i].TrimStart(); if (l.StartsWith("//") || l.StartsWith("///")) continue; if (l.StartsWith("<!--")) continue; if (net.IsMatch(lines[i]) || startsUrl.IsMatch(lines[i])) offenders.Add($"{Path.GetFileName(f)}:{i + 1}: {l[..Math.Min(100, l.Length)]}"); }
        }
        Assert.True(offenders.Count == 0, string.Join("\n", offenders));
    }

    [Fact]
    public void Programs_are_started_only_from_the_audited_places_and_a_shell_open_of_a_scanned_file_is_guarded_against_programs_and_scripts()
    {
        var expected = new[] { "Imaging.cs", "ShellActions.cs", "RefSearchPage.xaml.cs", "ResultsActions.cs", "Dialogs.cs", "ScheduleService.cs", "FfmpegRunner.cs", "GpuDiagnostics.cs" };
        var found = new SortedSet<string>();
        foreach (var f in Directory.EnumerateFiles(Path.Combine(RepoRoot(), "src"), "*.cs", SearchOption.AllDirectories))
        {
            if (f.Contains(@"\obj\") || f.Contains(@"\bin\")) continue;
            var text = File.ReadAllText(f);
            if (!Regex.IsMatch(text, @"Process\.Start\(|new ProcessStartInfo\(|new System\.Diagnostics\.ProcessStartInfo\(")) continue;
            found.Add(Path.GetFileName(f));
            // a file that hands a scanned file to the shell (UseShellExecute = true with a path of the user's files) must refuse programs and scripts first
            if (Regex.IsMatch(text, @"ProcessStartInfo\((path|r\.FullPath)\)\s*\{\s*UseShellExecute\s*=\s*true")) Assert.Contains("IsSafeToOpen", text);
            // a bare program name is looked for next to DupScout and in the working folder before Windows: every program is started by its full path
            Assert.DoesNotMatch(@"ProcessStartInfo\(""[^""\\]+\.exe""", text);
        }
        Assert.Equal(expected.OrderBy(x => x), found);
        Assert.Contains("IsSafeToOpen", File.ReadAllText(Path.Combine(RepoRoot(), "src", "DupScout.App", "Results", "ResultsActions.cs")));
        var sched = File.ReadAllText(Path.Combine(RepoRoot(), "src", "DupScout.App", "Services", "ScheduleService.cs"));
        Assert.True(sched.IndexOf("IndexOfAny(new[] { '\"'", StringComparison.Ordinal) is var i && i > 0 && i < sched.IndexOf("var tr = ", StringComparison.Ordinal), "the schedule name must be checked before it is put into a command line");
    }

    [Fact]
    public void No_logging_call_in_the_people_or_face_code_can_carry_a_template_a_landmark_a_name_or_a_path()
    {
        var banned = new Regex(@"(Log|log|_log)\.(Info|Warn|Error)\([^;]*(Embedding|Landmarks|\.Name\b|Path\b|Rec\b|FaceBlob|Cx|Cy)");
        var offenders = new List<string>();
        foreach (var f in Directory.EnumerateFiles(Path.Combine(RepoRoot(), "src", "DupScout.Core", "Ai", "Faces"), "*.cs"))
        {
            var lines = File.ReadAllLines(f);
            for (int i = 0; i < lines.Length; i++) if (banned.IsMatch(lines[i])) offenders.Add($"{Path.GetFileName(f)}:{i + 1}");
        }
        foreach (var f in new[] { "Storage/Store.People.cs", "Ai/ModelProvenance.cs" })
            foreach (var l in File.ReadAllLines(Path.Combine(RepoRoot(), "src", "DupScout.Core", f.Replace('/', Path.DirectorySeparatorChar)))) if (Regex.IsMatch(l, @"(_log|log)\.(Info|Warn|Error)")) offenders.Add(f + ": " + l.Trim());
        Assert.True(offenders.Count == 0, string.Join("\n", offenders));
    }

    [Fact]
    public void ONNX_Runtime_telemetry_is_switched_off_before_every_session_is_made()
    {
        var core = Path.Combine(RepoRoot(), "src", "DupScout.Core");
        foreach (var f in Directory.EnumerateFiles(core, "*.cs", SearchOption.AllDirectories).Where(f => !f.Contains(@"\obj\") && !f.Contains(@"\bin\")))
        {
            var text = File.ReadAllText(f);
            if (!Regex.IsMatch(text, @"new (SessionOptions|InferenceSession)\(|OrtEnv\.Instance\(\)")) continue;
            Assert.True(text.Contains("DisableOrtTelemetry()") , Path.GetFileName(f) + " creates ONNX Runtime objects without switching telemetry off");
        }
    }
}
