using System.Text;

namespace DupScout.Accuracy;

/// <summary>
/// Stress fixtures with their own haystacks: one large file (+ exact copy + one byte changed in the unsampled middle),
/// tens of thousands of tiny files with ~1% copies of the reference, and Unicode / over-260-character paths.
/// </summary>
public sealed class FixtureGen
{
    private readonly GenContext _ctx;
    private readonly int _largeMb, _manyCount;
    public FixtureGen(GenContext ctx, int largeMb = 512, int manyCount = 50_000) { _ctx = ctx; _largeMb = largeMb; _manyCount = manyCount; }

    string Dir => Path.Combine(_ctx.Root.Generated, "fixtures");

    public List<ReferenceManifest> LoadExisting()
    {
        var l = new List<ReferenceManifest>();
        foreach (var id in new[] { "fix-paths", "fix-many", "fix-large" })
        {
            var p = _ctx.Root.ManifestPath(id);
            if (File.Exists(p)) { try { l.Add(ReferenceManifest.Load(p)); } catch { } }
        }
        return l;
    }

    public List<ReferenceManifest> Generate()
    {
        Directory.CreateDirectory(Dir);
        var l = new List<ReferenceManifest>();
        var p = Paths(); if (p != null) l.Add(p);
        var m = Many(); if (m != null) l.Add(m);
        var g = Large(); if (g != null) l.Add(g);
        return l;
    }

    string Hay(string name) => _ctx.Root.Haystack(name);

    static void EnsureRef(string path, Action<string> make) { if (!File.Exists(path) || new FileInfo(path).Length == 0) make(path); }

    // ---------- unicode / long paths ----------
    ReferenceManifest? Paths()
    {
        string refPath = Path.Combine(Dir, "paths-ref.bin");
        EnsureRef(refPath, p => { File.WriteAllBytes(p, Rnd.Bytes(555, 120_000)); _ctx.Budget.TryReserve(120_000); });
        string hay = Hay("fixtures-paths"); Directory.CreateDirectory(hay);
        var refBytes = File.ReadAllBytes(refPath);
        var m = new ReferenceManifest { ReferenceId = "fix-paths", ReferencePath = refPath, Category = "fixtures", Haystack = "fixtures-paths" };
        string longSeg = new string('x', 50);
        var dirs = new List<(string label, string rel)>
        {
            ("japanese", "日本語フォルダ/ファイル.bin"), ("accents", "Ünïcödé dir/ñandú.bin"), ("arabic", "العربية/ملف.bin"), ("emoji", "emoji 😀/файл 🎉.bin"),
            ("spaces", "dir with  spaces/file name with  spaces.bin"), ("greek", "ελληνικά/αρχείο.bin"), ("korean", "한국어/파일.bin"),
            ("nfc", "café/café.bin"), ("nfd", "café/café copy.bin"), ("dots", "dots.in.dir/name.with.dots.bin"),
            ("long-50x6", string.Join("/", Enumerable.Repeat(longSeg, 6)) + "/long-name-file.bin"),
            ("deep-40", string.Join("/", Enumerable.Range(0, 40).Select(i => "d" + i.ToString("000000"))) + "/deep-file.bin"),
        };
        foreach (var (label, rel) in dirs)
        {
            var dest = Path.Combine(hay, rel.Replace('/', Path.DirectorySeparatorChar));
            var decoyRel = rel.Replace(".bin", "-b.bin");
            var decoy = Path.Combine(hay, decoyRel.Replace('/', Path.DirectorySeparatorChar));
            try
            {
                if (!File.Exists(dest)) { Directory.CreateDirectory(Path.GetDirectoryName(dest)!); if (!_ctx.Budget.TryReserve(refBytes.Length * 2)) continue; File.WriteAllBytes(dest, refBytes); }
                if (!File.Exists(decoy)) File.WriteAllBytes(decoy, Decoys.SameSize(refBytes, DataRoot.Seed(label), false));
                m.Expected.Add(new ExpectedItem { RelPath = DataRoot.Norm(rel), Transform = "exact-copy@" + label, ExpectedMinClass = "1", Support = Support.Fully });
                m.Negatives.Add(new NegativeItem { RelPath = DataRoot.Norm(decoyRel), Kind = NegKind.SameSize });
            }
            catch (Exception e) { _ctx.Shortfalls.Add($"fixtures/paths/{label}: {e.GetType().Name}: {e.Message}"); }
        }
        return m;
    }

    // ---------- many small files ----------
    ReferenceManifest? Many()
    {
        string refPath = Path.Combine(Dir, "many-ref.dat");
        EnsureRef(refPath, p => { File.WriteAllBytes(p, Rnd.Bytes(2024, 2048)); _ctx.Budget.TryReserve(2048); });
        var refBytes = File.ReadAllBytes(refPath);
        string hay = Hay("fixtures-many"); Directory.CreateDirectory(hay);
        int n = _manyCount;
        long est = (long)n * 2200;
        while (n > 2000 && !_ctx.Budget.CanAdd((long)n * 2200)) n /= 2;
        if (n != _manyCount) _ctx.Shortfalls.Add($"fixtures/many: reduced from {_manyCount} to {n} files (budget)");
        var expected = new System.Collections.Concurrent.ConcurrentBag<ExpectedItem>();
        var negatives = new System.Collections.Concurrent.ConcurrentBag<NegativeItem>();
        Parallel.For(0, n, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount / 2) }, i =>
        {
            string rel = DataRoot.HashedRelPath("many|" + i, ".dat");
            string dest = Path.Combine(hay, rel.Replace('/', Path.DirectorySeparatorChar));
            int role = i % 100 == 7 ? 1 : i % 100 == 53 ? 2 : 0;
            if (!File.Exists(dest))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                byte[] data = role == 1 ? refBytes : role == 2 ? Decoys.SameSize(refBytes, i, false) : Rnd.Bytes((ulong)i + 1_000_000UL, 100 + (int)((uint)(i * 2654435761u) % 3900));
                if (role == 0 && data.Length == refBytes.Length) data = data[..^1];
                File.WriteAllBytes(dest, data);
                _ctx.Budget.TryReserve(data.Length);
            }
            if (role == 1) expected.Add(new ExpectedItem { RelPath = rel, Transform = "exact-copy", ExpectedMinClass = "1", Support = Support.Fully });
            else negatives.Add(new NegativeItem { RelPath = rel, Kind = role == 2 ? NegKind.SameSize : NegKind.Unrelated });
        });
        var m = new ReferenceManifest { ReferenceId = "fix-many", ReferencePath = refPath, Category = "fixtures", Haystack = "fixtures-many" };
        m.Expected.AddRange(expected.OrderBy(e => e.RelPath, StringComparer.Ordinal));
        m.Negatives.AddRange(negatives.OrderBy(e => e.RelPath, StringComparer.Ordinal));
        return m;
    }

    // ---------- one large file ----------
    ReferenceManifest? Large()
    {
        string refPath = Path.Combine(Dir, "large-ref.bin");
        long size;
        if (File.Exists(refPath)) size = new FileInfo(refPath).Length;
        else
        {
            _ctx.Budget.Refresh();
            long room = _ctx.Budget.MaxOwnedBytes - _ctx.Budget.OwnedBytes - 100L * 1024 * 1024;
            room = Math.Min(room, Budget.SoftTotalBytes - _ctx.Budget.TotalBytes - 100L * 1024 * 1024);
            long mb = Math.Min(_largeMb, room / 3 / 1048576);
            if (mb < 32) { _ctx.Shortfalls.Add($"fixtures/large: skipped, only {room / 1048576} MB of budget left (needs 3x the file size)"); return null; }
            if (mb < _largeMb) _ctx.Shortfalls.Add($"fixtures/large: size reduced from {_largeMb} MB to {mb} MB to fit the budget");
            size = mb * 1048576;
            if (!_ctx.Budget.TryReserve(size)) return null;
            Rnd.WriteRandomFile(refPath, size, 0xB16F11E);
        }
        string hay = Hay("fixtures-large"); Directory.CreateDirectory(hay);
        var m = new ReferenceManifest { ReferenceId = "fix-large", ReferencePath = refPath, Category = "fixtures", Haystack = "fixtures-large" };
        string relExact = DataRoot.HashedRelPath("large|exact", ".bin"), relOne = DataRoot.HashedRelPath("large|one-byte-37", ".bin"), relSmall = DataRoot.HashedRelPath("large|small-decoy", ".bin");
        string pExact = Path.Combine(hay, relExact.Replace('/', Path.DirectorySeparatorChar)), pOne = Path.Combine(hay, relOne.Replace('/', Path.DirectorySeparatorChar)), pSmall = Path.Combine(hay, relSmall.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(pExact)!); Directory.CreateDirectory(Path.GetDirectoryName(pOne)!); Directory.CreateDirectory(Path.GetDirectoryName(pSmall)!);
        if (!File.Exists(pExact) && _ctx.Budget.TryReserve(size)) File.Copy(refPath, pExact, true);
        if (!File.Exists(pOne) && _ctx.Budget.TryReserve(size))
        {
            File.Copy(refPath, pOne, true);
            long pos = (long)(size * 0.37);
            using var fs = new FileStream(pOne, FileMode.Open, FileAccess.ReadWrite);
            fs.Position = pos; int b = fs.ReadByte(); fs.Position = pos; fs.WriteByte((byte)(b ^ 0x01));
        }
        if (!File.Exists(pSmall) && _ctx.Budget.TryReserve(4_000_000)) Rnd.WriteRandomFile(pSmall, 4_000_000, 0x5111);
        if (File.Exists(pExact)) m.Expected.Add(new ExpectedItem { RelPath = relExact, Transform = "exact-copy", ExpectedMinClass = "1", Support = Support.Fully });
        if (File.Exists(pOne)) m.Negatives.Add(new NegativeItem { RelPath = relOne, Kind = NegKind.OneByte });
        if (File.Exists(pSmall)) m.Negatives.Add(new NegativeItem { RelPath = relSmall, Kind = NegKind.Unrelated });
        return m;
    }
}
