using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using DupScout.Core.Analysis.Archives;
using DupScout.Core.Models;
using DupScout.Tests.Documents;
using Xunit.Abstractions;

namespace DupScout.Tests.Archives;

public class ArchiveAnalyzerTests : IDisposable
{
    private const string SevenZip = @"C:\Program Files\7-Zip\7z.exe";
    // 7z created with 7-Zip: alpha.txt = 20 x "The quick brown fox jumps over the lazy dog. 1234567890\n", sub/beta.txt = 15 x "second file content, distinct: 9876543210\n"
    private const string Sample7zBase64 =
        "N3q8ryccAARnkLxf6QAAAAAAAAAhAAAAAAAAACNnHEDgBtUAa10AKhoIogMlZvFLeMWiBf8u5tnSIBqtNPjiHehBNvrcBmm7POQQNCcJ67Nm4+0ymL96vTvgwHKwDXC0excrxAT9jFQs5rrSGLO4YvhfdCrftEHqBWvmMIaNzJxGi25uBrNonV5/C+siLghLWQAAAACBMweuD9SFDsVCFfazRX1pTY/mC/5msLe947WBYtziTCbkxrZmiYgg40SAt7bKGmddW8Zmy2RfMIMchSpa2HNJhRSCka8SLSPAlSx76wHgUibO6OvMsi/p3zdR5Cz0f9PSf6A7uoQ1l0LRV8rgMMi9kPN1mhcGcwEJdgAHCwEAASMDAQEFXQAQAAAMgKoKAZG359sAAA==";

    private readonly ITestOutputHelper _out;
    private readonly TempDir _t = new();
    private readonly ArchiveAnalyzer _a = new();
    public ArchiveAnalyzerTests(ITestOutputHelper o) { _out = o; }
    public void Dispose() => _t.Dispose();

    private ArchiveFeatures Feat(string path) => ArchiveBlob.TryRead(Harness.Extract(_a, path)!.Data)!;

    [Fact]
    public void Metadata_AndSupports()
    {
        Assert.Equal("archive", _a.Kind); Assert.Equal(FileCategory.Archive, _a.Category);
        foreach (var e in new[] { ".zip", ".rar", ".7z", ".tar", ".gz", ".tgz", ".bz2", ".xz" }) Assert.True(_a.Supports(e), e);
        Assert.False(_a.Supports(".docx"));
    }

    [Fact]
    public void SameFiles_AtDifferentCompressionLevels_AndAsTarFamily_AreSameContents()
    {
        var files = ArcGen.Files(1, 12);
        string[] paths =
        {
            _t.File("opt.zip"), _t.File("fast.zip"), _t.File("store.zip"), _t.File("small.zip"), _t.File("a.tar"), _t.File("a.tar.gz"), _t.File("b.tgz"), _t.File("c.tar.bz2"),
        };
        ArcGen.Zip(paths[0], files, CompressionLevel.Optimal); ArcGen.Zip(paths[1], files, CompressionLevel.Fastest);
        ArcGen.Zip(paths[2], files, CompressionLevel.NoCompression); ArcGen.Zip(paths[3], files, CompressionLevel.SmallestSize);
        ArcGen.Tar(paths[4], files); ArcGen.TarGz(paths[5], files); ArcGen.TarGz(paths[6], files); ArcGen.TarBz2(paths[7], files);
        var metas = paths.Select(p => Harness.Extract(_a, p)!.Meta).ToList();
        Assert.Equal(new[] { "zip", "zip", "zip", "zip", "tar", "tar.gz", "tar.gz", "tar.bz2" }, metas.Select(m => m.Format!.Split(',')[0]).ToArray());
        Assert.All(metas, m => Assert.Contains("12 entries", m.Format));
        var hashes = paths.Select(p => Feat(p).ContentHash).Distinct().ToList();
        Assert.Single(hashes);
        Assert.Equal(files.Sum(f => (long)f.Data.Length), Feat(paths[0]).TotalSize);

        var pairs = Harness.MatchFiles(_a, paths);
        Assert.Equal(paths.Length - 1, pairs.Count);
        Assert.All(pairs, p => { Assert.Equal(ArchiveAnalyzer.RelSame, p.Relation); Assert.Equal(1.0, p.Score); });
        Assert.True(Harness.AllConnected(pairs, paths.Length));
        _out.WriteLine("formats: " + string.Join(" | ", metas.Select(m => m.Format + " / " + m.Info)));
    }

    [Fact]
    public void Renamed_Entries_StillSameContents_ButNameHashDiffers()
    {
        var files = ArcGen.Files(2, 8);
        var renamed = files.Select(f => ("other/" + f.Name.ToUpperInvariant(), f.Data)).ToList();
        ArcGen.Zip(_t.File("a.zip"), files); ArcGen.Zip(_t.File("b.zip"), renamed);
        var fa = Feat(_t.File("a.zip")); var fb = Feat(_t.File("b.zip"));
        Assert.Equal(fa.ContentHash, fb.ContentHash); Assert.NotEqual(fa.NameContentHash, fb.NameContentHash);
        Assert.Equal("archive-content-hash", Harness.MatchFiles(_a, _t.File("a.zip"), _t.File("b.zip")).Single().Method);
        ArcGen.Tar(_t.File("a.tar"), files);
        Assert.Equal(fa.NameContentHash, Feat(_t.File("a.tar")).NameContentHash);          // same relative names => same name+content hash across containers
    }

    [Fact]
    public void TarFormats_GnuLongNames_PaxAndUstarPrefix_AreAllParsed()
    {
        var longName = "very/" + string.Join('/', Enumerable.Repeat("long-directory-name", 7)) + "/file.bin";     // > 100 chars
        var files = ArcGen.Files(3, 4); files.Add((longName, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9 }));
        var fmts = new[] { TarEntryFormat.Pax, TarEntryFormat.Gnu, TarEntryFormat.Ustar };
        var feats = new List<ArchiveFeatures>();
        foreach (var fmt in fmts) { var p = _t.File(fmt + ".tar"); ArcGen.Tar(p, files, fmt); feats.Add(Feat(p)); Assert.Equal(5, feats[^1].Files); }
        Assert.Single(feats.Select(f => f.NameContentHash).Distinct());
        ArcGen.Zip(_t.File("z.zip"), files);
        Assert.Equal(feats[0].NameContentHash, Feat(_t.File("z.zip")).NameContentHash);
    }

    [Fact]
    public void SingleFileGz_MatchesZipOfTheSameFile()
    {
        var data = ArcGen.Files(4, 1)[0].Data;
        ArcGen.SingleGz(_t.File("doc.bin.gz"), data); ArcGen.Zip(_t.File("z.zip"), new[] { ("anything/else.bin", data) });
        var m = Harness.Extract(_a, _t.File("doc.bin.gz"))!.Meta;
        Assert.StartsWith("gz, 1 entries", m.Format);
        var pair = Assert.Single(Harness.MatchFiles(_a, _t.File("doc.bin.gz"), _t.File("z.zip")));
        Assert.Equal(ArchiveAnalyzer.RelSame, pair.Relation);
    }

    [Fact]
    public void OneFileAdded_IsOverlappingContents()
    {
        var files = ArcGen.Files(5, 10); var more = files.Concat(ArcGen.Files(55, 1, "extra/")).ToList();
        ArcGen.Zip(_t.File("v1.zip"), files); ArcGen.Zip(_t.File("v2.zip"), more); ArcGen.TarGz(_t.File("v2.tar.gz"), more);
        var pairs = Harness.MatchFiles(_a, _t.File("v1.zip"), _t.File("v2.zip"), _t.File("v2.tar.gz"));
        Assert.Equal(2, pairs.Count);                                       // v2.zip~v2.tar.gz (same) + v1~representative of v2 (overlap)
        var overlap = pairs.Where(p => p.Relation == ArchiveAnalyzer.RelOverlap).ToList();
        Assert.Equal(1, overlap.Count);                                     // v1 vs (v2 representative)
        Assert.InRange(overlap[0].Score!.Value, 0.8, 1.0);
        Assert.Contains(pairs, p => p.Relation == ArchiveAnalyzer.RelSame && p.A != 1 && p.B != 1);
        Assert.True(Harness.AllConnected(pairs, 3));
        // removing most files is not an overlap
        ArcGen.Zip(_t.File("few.zip"), files.Take(4));
        Assert.Empty(Harness.MatchFiles(_a, _t.File("v1.zip"), _t.File("few.zip")));
    }

    [Fact]
    public void UnrelatedArchives_ProduceNoPairs()
    {
        var paths = new List<string>();
        for (int i = 0; i < 20; i++)
        {
            var p = _t.File($"u{i}" + (i % 2 == 0 ? ".zip" : ".tar.gz"));
            if (i % 2 == 0) ArcGen.Zip(p, ArcGen.Files(1000 + i, 6)); else ArcGen.TarGz(p, ArcGen.Files(1000 + i, 6));
            paths.Add(p);
        }
        Assert.Empty(Harness.MatchFiles(_a, paths.ToArray()));
    }

    [Fact]
    public void EmptyFilesAndDirectoriesOnly_ReturnNull_AndEmptyFilesDoNotInflateSimilarity()
    {
        using (var fs = File.Create(_t.File("empty.zip"))) using (var z = new ZipArchive(fs, ZipArchiveMode.Create)) { z.CreateEntry("a.txt"); z.CreateEntry("b/"); }
        Assert.Null(Harness.Extract(_a, _t.File("empty.zip")));
        using (var fs = File.Create(_t.File("blank.zip"))) using (var z = new ZipArchive(fs, ZipArchiveMode.Create)) { }
        Assert.Null(Harness.Extract(_a, _t.File("blank.zip")));
        var one = ArcGen.Files(9, 1);
        var a = one.Concat(Enumerable.Range(0, 30).Select(i => ($"e{i}", Array.Empty<byte>()))).ToList();
        ArcGen.Zip(_t.File("a.zip"), a); ArcGen.Zip(_t.File("b.zip"), one.Concat(ArcGen.Files(77, 5, "z/")));
        Assert.Empty(Harness.MatchFiles(_a, _t.File("a.zip"), _t.File("b.zip")));
    }

    [Fact]
    public void Sample7z_ListsHeaders_AndMatchesEquivalentZip()
    {
        var p = _t.File("sample.7z"); File.WriteAllBytes(p, Convert.FromBase64String(Sample7zBase64));
        var r = Harness.Extract(_a, p);
        Assert.NotNull(r);
        Assert.StartsWith("7z, 2 entries", r!.Meta.Format);
        var alpha = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("The quick brown fox jumps over the lazy dog. 1234567890\n", 20)));
        var beta = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("second file content, distinct: 9876543210\n", 15)));
        ArcGen.Zip(_t.File("eq.zip"), new[] { ("alpha.txt", alpha), ("sub/beta.txt", beta) });
        var pair = Assert.Single(Harness.MatchFiles(_a, p, _t.File("eq.zip")));
        Assert.Equal(ArchiveAnalyzer.RelSame, pair.Relation);
        Assert.Equal(Feat(p).NameContentHash, Feat(_t.File("eq.zip")).NameContentHash);
        // truncated / damaged 7z => null
        var bytes = File.ReadAllBytes(p);
        File.WriteAllBytes(_t.File("t1.7z"), bytes[..(bytes.Length - 40)]); File.WriteAllBytes(_t.File("t2.7z"), bytes[..20]);
        var bad = (byte[])bytes.Clone(); bad[^5] ^= 0xFF; File.WriteAllBytes(_t.File("t3.7z"), bad);
        foreach (var n in new[] { "t1.7z", "t2.7z", "t3.7z" }) Assert.Null(Record.Exception(() => Harness.Extract(_a, _t.File(n))));
        Assert.Null(Harness.Extract(_a, _t.File("t2.7z")));
    }

    [SkippableFact]
    public void SevenZipExe_Created7zXzBz2_AreListed()
    {
        Skip.IfNot(File.Exists(SevenZip), "7-Zip not installed");
        var files = ArcGen.Files(6, 5);
        var src = Path.Combine(_t.Path, "src"); Directory.CreateDirectory(Path.Combine(src, "src"));
        foreach (var (n, d) in files) File.WriteAllBytes(Path.Combine(src, n.Replace('/', Path.DirectorySeparatorChar)), d);
        ArcGen.Zip(_t.File("ref.zip"), files); ArcGen.Tar(Path.Combine(_t.Path, "ref.tar"), files);
        void Run(string args) { var pi = Process.Start(new ProcessStartInfo(SevenZip, args) { WorkingDirectory = src, CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!; pi.StandardOutput.ReadToEnd(); pi.WaitForExit(); Assert.Equal(0, pi.ExitCode); }
        Run($"a -t7z -mx=5 \"{_t.File("made.7z")}\" src"); Run($"a -t7z -mx=1 -ms=on \"{_t.File("solid.7z")}\" src");
        Run($"a -txz \"{_t.File("made.tar.xz")}\" \"{_t.File("ref.tar")}\""); Run($"a -tbzip2 \"{_t.File("made.tar.bz2")}\" \"{_t.File("ref.tar")}\"");
        Run($"a -tgzip \"{_t.File("made.tar.gz")}\" \"{_t.File("ref.tar")}\"");
        var single = _t.File("one.dat"); File.WriteAllBytes(single, files[0].Data); Run($"a -txz \"{_t.File("one.dat.xz")}\" \"{single}\""); Run($"a -tbzip2 \"{_t.File("one.dat.bz2")}\" \"{single}\"");
        var all = new[] { "ref.zip", "made.7z", "solid.7z", "made.tar.xz", "made.tar.bz2", "made.tar.gz" }.Select(_t.File).ToArray();
        foreach (var p in all) Assert.NotNull(Harness.Extract(_a, p));
        Assert.StartsWith("7z", Harness.Extract(_a, all[1])!.Meta.Format); Assert.StartsWith("tar.xz", Harness.Extract(_a, all[3])!.Meta.Format);
        Assert.Single(all.Select(p => Feat(p).ContentHash).Distinct());
        Assert.True(Harness.AllConnected(Harness.MatchFiles(_a, all), all.Length));
        Assert.StartsWith("xz, 1", Harness.Extract(_a, _t.File("one.dat.xz"))!.Meta.Format); Assert.StartsWith("bz2, 1", Harness.Extract(_a, _t.File("one.dat.bz2"))!.Meta.Format);
        Assert.Equal(Feat(_t.File("one.dat.xz")).ContentHash, Feat(_t.File("one.dat.bz2")).ContentHash);
        foreach (var n in new[] { "one.dat.xz", "one.dat.bz2", "made.tar.xz", "made.7z" })
        {
            var b = File.ReadAllBytes(_t.File(n)); var p = _t.File("cut-" + n); File.WriteAllBytes(p, b[..(b.Length * 3 / 4)]);
            Assert.Null(Record.Exception(() => Harness.Extract(_a, p))); Assert.Null(Harness.Extract(_a, p));
        }
    }

    [Fact]
    public void HandBuiltStoredRar5_IsListed()
    {
        var data = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("rar payload line\n", 30)));
        File.WriteAllBytes(_t.File("h.rar"), ArcGen.StoredRar5("docs/readme.txt", data));
        var r = Harness.Extract(_a, _t.File("h.rar"));
        Assert.NotNull(r);
        Assert.StartsWith("rar, 1 entries", r!.Meta.Format);
        ArcGen.Zip(_t.File("h.zip"), new[] { ("docs/readme.txt", data) });
        Assert.Equal(Feat(_t.File("h.zip")).NameContentHash, Feat(_t.File("h.rar")).NameContentHash);
        var bytes = File.ReadAllBytes(_t.File("h.rar"));
        File.WriteAllBytes(_t.File("t.rar"), bytes[..(bytes.Length / 2)]);
        Assert.Null(Record.Exception(() => Harness.Extract(_a, _t.File("t.rar"))));
    }

    [Fact]
    public void CorruptTruncatedEncryptedAndEmpty_ReturnNull_WithoutThrowing()
    {
        var files = ArcGen.Files(8, 6); var rnd = new Random(5);
        ArcGen.Zip(_t.File("g.zip"), files); ArcGen.TarGz(_t.File("g.tar.gz"), files); ArcGen.Tar(_t.File("g.tar"), files); ArcGen.TarBz2(_t.File("g.tar.bz2"), files);
        ArcGen.SingleGz(_t.File("g.bin.gz"), files[0].Data);
        foreach (var g in new[] { "g.zip", "g.tar.gz", "g.tar", "g.tar.bz2", "g.bin.gz" })
        {
            var b = File.ReadAllBytes(_t.File(g)); Assert.NotNull(Harness.Extract(_a, _t.File(g)));
            var ext = g[g.IndexOf('.')..];
            foreach (var (tag, data) in new[] { ("empty", Array.Empty<byte>()), ("t90", b[..(b.Length * 9 / 10)]), ("t50", b[..(b.Length / 2)]), ("t20b", b[..20]) })
            {
                var p = _t.File(tag + ext); File.WriteAllBytes(p, data);
                Assert.Null(Record.Exception(() => Harness.Extract(_a, p)));
                Assert.Null(Harness.Extract(_a, p));
            }
        }
        foreach (var ext in new[] { ".zip", ".7z", ".rar", ".gz", ".bz2", ".xz", ".tar", ".tgz" })
        {
            var noise = new byte[3000]; rnd.NextBytes(noise); var p = _t.File("noise" + ext); File.WriteAllBytes(p, noise);
            Assert.Null(Harness.Extract(_a, p));
        }
        Assert.Null(Harness.Extract(_a, _t.File("missing.zip")));
        // magic bytes with garbage behind them
        foreach (var (ext, magic) in new[] { (".gz", new byte[] { 0x1F, 0x8B, 8, 0 }), (".bz2", "BZh9"u8.ToArray()), (".xz", new byte[] { 0xFD, 0x37, 0x7A, 0x58, 0x5A, 0 }), (".7z", new byte[] { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C }), (".rar", new byte[] { 0x52, 0x61, 0x72, 0x21, 0x1A, 7, 1, 0 }), (".zip", new byte[] { 0x50, 0x4B, 3, 4 }) })
        {
            var d = new byte[2000]; rnd.NextBytes(d); magic.CopyTo(d, 0); var p = _t.File("magic" + ext); File.WriteAllBytes(p, d);
            Assert.Null(Record.Exception(() => Harness.Extract(_a, p)));
            Assert.Null(Harness.Extract(_a, p));
        }
        // corrupt tar header (checksum mismatch) after a valid first entry
        var tar = File.ReadAllBytes(_t.File("g.tar"));
        // pax tar: first entry = extended header + file; flip a byte in some later header block instead
        var bad = (byte[])tar.Clone(); bad[Math.Min(bad.Length - 1024, 512 * 4 + 3)] ^= 0x55; File.WriteAllBytes(_t.File("badhdr.tar"), bad);
        Assert.Null(Record.Exception(() => Harness.Extract(_a, _t.File("badhdr.tar"))));
        // encrypted zip entry (general purpose flag bit 0 in the central directory)
        var zip = File.ReadAllBytes(_t.File("g.zip")); int cd = FindSig(zip, 0x02014b50); zip[cd + 8] |= 1; File.WriteAllBytes(_t.File("enc.zip"), zip);
        Assert.Null(Harness.Extract(_a, _t.File("enc.zip")));
        // central directory pointing outside the file
        var zz = File.ReadAllBytes(_t.File("g.zip")); int eocd = zz.Length - 22; BitConverter.GetBytes(0x7FFFFFF0).CopyTo(zz, eocd + 16); File.WriteAllBytes(_t.File("offset.zip"), zz);
        Assert.Null(Harness.Extract(_a, _t.File("offset.zip")));
    }

    private static int FindSig(byte[] b, uint sig)
    {
        for (int i = 0; i + 4 <= b.Length; i++) if (BitConverter.ToUInt32(b, i) == sig) return i;     // first central directory record
        return -1;
    }

    [Fact]
    public void EntryNames_AreNeverUsedAsPaths_NothingIsWritten()
    {
        var parent = Directory.GetParent(_t.Path)!.FullName;
        var evil = new[] { "../../dupscout-evil-1.txt", "..\\..\\dupscout-evil-2.txt", "/abs/dupscout-evil-3.txt", "C:\\Windows\\Temp\\dupscout-evil-4.txt", "a/../../dupscout-evil-5.txt", "con", "nul.txt" };
        var files = evil.Select((n, i) => (n, Enumerable.Range(0, 500 + i).Select(x => (byte)(x * 7 + i)).ToArray())).ToList();
        ArcGen.Zip(_t.File("evil.zip"), files);
        var r = Harness.Extract(_a, _t.File("evil.zip"));
        Assert.NotNull(r); Assert.Contains($"{evil.Length} entries", r!.Meta.Format);
        ArcGen.TarGz(_t.File("evil.tar.gz"), files);
        Assert.NotNull(Harness.Extract(_a, _t.File("evil.tar.gz")));
        Assert.Empty(Directory.GetFiles(parent, "dupscout-evil-*", SearchOption.TopDirectoryOnly));
        Assert.Empty(Directory.GetFiles(_t.Path, "dupscout-evil-*", SearchOption.AllDirectories));
        Assert.Equal(new[] { "evil.tar.gz", "evil.zip" }, Directory.GetFileSystemEntries(_t.Path).Select(Path.GetFileName).OrderBy(x => x).ToArray());
    }

    [Fact]
    public void IdenticalNonNullSha_IsSkipped()
    {
        var files = ArcGen.Files(12, 5); ArcGen.Zip(_t.File("a.zip"), files); File.Copy(_t.File("a.zip"), _t.File("b.zip")); ArcGen.TarGz(_t.File("c.tar.gz"), files);
        var items = new[] { ("a.zip", "H1"), ("b.zip", "H1"), ("c.tar.gz", "H2") }.Select((x, i) => new FeatureItem(i + 1, Harness.Rec(_t.File(x.Item1), i + 1, x.Item2), Harness.Extract(_a, _t.File(x.Item1))!.Data)).ToList();
        var pairs = Harness.MatchBlobs(_a, items);
        Assert.DoesNotContain(pairs, p => p.A == 1 && p.B == 2);
        Assert.Equal(2, pairs.Count); Assert.True(Harness.AllConnected(pairs, 3));
    }

    [Fact]
    public void EntryCountCap_200k_IsEnforced_AndLargeListingsAreFast()
    {
        ArcGen.CentralDirectoryOnlyZip(_t.File("ok.zip"), 150_000); ArcGen.CentralDirectoryOnlyZip(_t.File("huge.zip"), 250_000);
        var sw = Stopwatch.StartNew(); var ok = Harness.Extract(_a, _t.File("ok.zip")); sw.Stop();
        Assert.NotNull(ok); Assert.Contains("150,000 entries", ok!.Meta.Format);
        _out.WriteLine($"[perf] zip central directory only, 150,000 entries ({new FileInfo(_t.File("ok.zip")).Length >> 10} KB): Extract = {sw.ElapsedMilliseconds} ms");
        sw.Restart(); Assert.Null(Harness.Extract(_a, _t.File("huge.zip"))); sw.Stop();
        _out.WriteLine($"[perf] 250,000 entries (over cap) rejected in {sw.ElapsedMilliseconds} ms");
        Assert.True(sw.ElapsedMilliseconds < 2000);
    }

    [Fact]
    public void Timing_ZipWith10kEntries_AndLargeTarGz()
    {
        var files = Enumerable.Range(0, 10_000).Select(i => ($"pkg{i % 50}/file{i}.txt", Encoding.ASCII.GetBytes($"file number {i} " + new string((char)('a' + i % 26), 200)))).ToList();
        var z = _t.File("10k.zip"); ArcGen.Zip(z, files);
        var sw = Stopwatch.StartNew(); var r = Harness.Extract(_a, z); sw.Stop();
        Assert.NotNull(r); Assert.Contains("10,000 entries", r!.Meta.Format);
        _out.WriteLine($"[perf] zip with 10,000 entries ({new FileInfo(z).Length >> 10} KB): Extract = {sw.ElapsedMilliseconds} ms");
        Assert.True(sw.ElapsedMilliseconds < 3000);

        var big = new byte[64 << 20]; var rnd = new Random(1); for (int i = 0; i < big.Length; i += 4096) rnd.NextBytes(big.AsSpan(i, 512));   // compressible 64 MB
        var tgz = _t.File("big.tar.gz"); ArcGen.TarGz(tgz, new[] { ("big/blob.bin", big) });
        sw.Restart(); var rt = Harness.Extract(_a, tgz); sw.Stop();
        Assert.NotNull(rt);
        _out.WriteLine($"[perf] tar.gz with one 64 MB entry ({new FileInfo(tgz).Length >> 10} KB on disk): Extract = {sw.ElapsedMilliseconds} ms (decompress + CRC32, byte cap 1 GiB)");
    }

    [Fact]
    public void Extract_HonoursCancellation()
    {
        ArcGen.Zip(_t.File("c.zip"), ArcGen.Files(1, 3));
        using var cts = new CancellationTokenSource(); cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => Harness.Extract(_a, _t.File("c.zip"), cts.Token));
    }
}
