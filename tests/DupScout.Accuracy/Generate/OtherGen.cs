using System.Formats.Tar;
using System.IO.Compression;
using System.Text;

namespace DupScout.Accuracy;

public static class Rnd
{
    /// <summary>Deterministic fast pseudo-random bytes (xorshift64*).</summary>
    public static void Fill(Span<byte> buf, ulong seed)
    {
        ulong x = seed * 0x9E3779B97F4A7C15UL + 0x1234567; if (x == 0) x = 88172645463325252UL;
        int i = 0;
        while (i + 8 <= buf.Length)
        {
            x ^= x >> 12; x ^= x << 25; x ^= x >> 27;
            BitConverter.TryWriteBytes(buf.Slice(i, 8), x * 0x2545F4914F6CDD1DUL); i += 8;
        }
        while (i < buf.Length) { x ^= x >> 12; x ^= x << 25; x ^= x >> 27; buf[i++] = (byte)((x * 0x2545F4914F6CDD1DUL) >> 56); }
    }

    public static byte[] Bytes(ulong seed, int len) { var b = new byte[len]; Fill(b, seed); return b; }

    public static void WriteRandomFile(string path, long length, ulong seed)
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        var buf = new byte[1 << 20]; long left = length; ulong s = seed;
        while (left > 0) { int n = (int)Math.Min(buf.Length, left); Fill(buf.AsSpan(0, n), s++); fs.Write(buf, 0, n); left -= n; }
    }
}

/// <summary>Decoys that look like the reference to anything but a full-content hash. All have the reference's size.</summary>
public static class Decoys
{
    static readonly Random None = new(0);

    /// <summary>Same size, different content; magic bytes and (for text) character classes are kept so the file still looks like its type.</summary>
    public static byte[] SameSize(byte[] src, int seed, bool text)
    {
        var rnd = new Random(seed); var d = (byte[])src.Clone();
        int keep = Math.Min(8, d.Length / 4);
        for (int i = keep; i < d.Length; i++)
        {
            if (text)
            {
                byte c = d[i];
                if (c >= 'a' && c <= 'z') d[i] = (byte)('a' + rnd.Next(26));
                else if (c >= 'A' && c <= 'Z') d[i] = (byte)('A' + rnd.Next(26));
                else if (c >= '0' && c <= '9') d[i] = (byte)('0' + rnd.Next(10));
            }
            else d[i] = (byte)rnd.Next(256);
        }
        if (d.AsSpan().SequenceEqual(src)) d[^1] ^= 0x5A;
        return d;
    }

    /// <summary>Same first and last <paramref name="edge"/> bytes, everything between replaced (defeats head/tail/middle sampling when the middle sample is also kept).</summary>
    public static byte[] SameHeadTail(byte[] src, int seed, int edge)
    {
        var d = (byte[])src.Clone(); var rnd = new Random(seed);
        edge = Math.Min(edge, src.Length / 4);
        int mid = src.Length / 2, sample = Math.Min(4096, src.Length / 8);       // keep a possible middle sample window too
        for (int i = edge; i < src.Length - edge; i++)
        {
            if (Math.Abs(i - mid) < sample) continue;
            d[i] = (byte)rnd.Next(256);
        }
        if (d.AsSpan().SequenceEqual(src)) d[src.Length / 3] ^= 0x01;
        return d;
    }

    /// <summary>One byte flipped at the given fraction of the file.</summary>
    public static byte[] OneByte(byte[] src, double fraction)
    {
        var d = (byte[])src.Clone(); int pos = Math.Clamp((int)(src.Length * fraction), 0, src.Length - 1); d[pos] ^= 0x01; return d;
    }
}

public static class OtherGen
{
    static readonly string[] TextExts = { ".csv", ".json", ".xml", ".cs", ".js", ".md", ".txt", ".log" };
    static readonly string[] ArchiveExts = { ".zip", ".7z", ".tar", ".gz", ".tgz", ".rar", ".iso", ".bz2", ".xz" };
    static readonly HashSet<string> OverlappingArchives = new(StringComparer.OrdinalIgnoreCase) { "poi-office-samples.tar.gz", "gutenberg-epub-html.tar.gz", "gutenberg-txt.zip", "nested-bundle.zip" };
    static readonly string[] SkipExts = { ".json", ".md", ".txt" };   // SOURCES.json style metadata never becomes a reference

    public static CategoryPlan Plan(GenContext ctx, SourceCatalog cat)
    {
        var plan = new CategoryPlan { Category = "other" };
        int n = 0;
        string NextId() => $"oth-{++n:00}";

        // ---- harmless PE fixtures: built (never run) from tiny dotnet projects ----
        if (ctx.Tools.Dotnet != null)
        {
            for (int p = 1; p <= 5; p++)
            {
                var built = BuildPe(ctx, p);
                if (built == null) continue;
                foreach (var (path, ext) in built) AddExactOnly(ctx, plan, NextId(), path, ext, null);
            }
        }
        else ctx.Shortfalls.Add("other: dotnet not found, no PE fixtures");

        // ---- generated data/text/unknown-extension files ----
        var gen = new List<(string name, string ext, byte[] data)>
        {
            ("table", ".csv", Encoding.UTF8.GetBytes(string.Join("\n", Enumerable.Range(0, 4000).Select(i => $"{i},{Convert.ToHexString(Rnd.Bytes((ulong)i + 7, 6))},{(i * 37) % 1000},item {i % 97}")))),
            ("records", ".json", Encoding.UTF8.GetBytes("[" + string.Join(",\n", Enumerable.Range(0, 1500).Select(i => $"{{\"id\":{i},\"key\":\"{Convert.ToHexString(Rnd.Bytes((ulong)i + 99, 8))}\",\"score\":{(i * 7919) % 1000 / 10.0:0.0}}}")) + "]")),
            ("records", ".xml", Encoding.UTF8.GetBytes("<?xml version=\"1.0\"?>\n<rows>\n" + string.Join("\n", Enumerable.Range(0, 1500).Select(i => $"  <row id=\"{i}\" key=\"{Convert.ToHexString(Rnd.Bytes((ulong)i + 123, 8))}\"/>")) + "\n</rows>\n")),
            ("module", ".cs", Encoding.UTF8.GetBytes("namespace Sample;\n" + string.Join("\n", Enumerable.Range(0, 300).Select(i => $"public static class C{i} {{ public static int V(int x) => x * {i + 3} + {(i * 31) % 17}; }}")))),
            ("script", ".js", Encoding.UTF8.GetBytes(string.Join("\n", Enumerable.Range(0, 400).Select(i => $"function f{i}(a,b){{return (a*{i + 1}+b)%{1000 + i};}}")))),
            ("blob", ".xyz", Rnd.Bytes(4242, 300_000)),
            ("blob", ".dat", Rnd.Bytes(777, 1_500_000)),
            ("noext", "", Rnd.Bytes(31337, 200_000)),
        };
        foreach (var (name, ext, data) in gen)
        {
            string id = NextId();
            string refPath = RefExcerpt.PathFor(ctx, "other", id + "-" + name, ext, name + ext);
            if (!RefExcerpt.Ensure(ctx, refPath, d => { File.WriteAllBytes(d, data); return true; }, $"other/{id}")) { n--; continue; }
            AddExactOnly(ctx, plan, id, refPath, ext, null, TextExts.Contains(ext));
        }

        // ---- real archives built here: zip / 7z / tar.gz with real overlapping content ----
        for (int a = 1; a <= 7; a++)
        {
            string kind = a <= 3 ? "zip" : a <= 5 ? "7z" : "tgz";
            if (kind == "7z" && ctx.Tools.SevenZip == null) { ctx.Shortfalls.Add("other: 7-Zip not found, no 7z fixtures"); continue; }
            string id = NextId();
            string ext = kind switch { "zip" => ".zip", "7z" => ".7z", _ => ".tar.gz" };
            string refPath = RefExcerpt.PathFor(ctx, "other", $"{id}-archive{a}", ext, $"archive{a}{kind}");
            var files = ArchiveFiles(a, 8, cat);
            if (!RefExcerpt.Ensure(ctx, refPath, d => BuildArchive(ctx, kind, files, d), $"other/{id}")) { n--; continue; }
            var rp = AddExactOnly(ctx, plan, id, refPath, ext, null);
            if (kind != "7z")
            {
                rp.Variants.Add(new VariantSpec { Transform = "repack-same-files", Ext = ext, Support = Support.BestEffort, MinClass = "2", Params = "same members re-compressed (different bytes)", Make = d => BuildArchive(ctx, kind, files, d, store: true) });
            }
            rp.Variants.Add(new VariantSpec { Transform = "overlap-half-members", Ext = ext, Support = Support.BestEffort, MinClass = "4", Params = "half of the members plus unrelated new ones", Make = d => BuildArchive(ctx, kind, files.Take(files.Count / 2).Concat(ArchiveFiles(100 + a, 4, cat)).ToList(), d) });
        }

        // ---- real downloaded files of the 'other' sources ----
        int realRefs = 0;
        foreach (var f in cat.Of("other").OrderBy(f => f.Rel, StringComparer.Ordinal))
        {
            if (SkipExts.Contains(f.Ext)) continue;
            // derived archives repack the same members in several containers; keeping more than one of each family would make a true
            // content match look like a false positive, so only one representative per family is used
            if (OverlappingArchives.Contains(Path.GetFileName(f.Path))) continue;
            bool iso = f.Ext == ".iso";
            if (realRefs < 14 && f.Size <= (iso ? 160_000_000 : 40_000_000))
            {
                realRefs++;
                AddExactOnly(ctx, plan, NextId(), f.Path, f.Ext, null);
            }
            else if (f.Size <= 20_000_000) plan.Extras.Add(new ExtraNeg { Key = f.Rel, Ext = f.Ext, Make = d => { File.Copy(f.Path, d, true); return true; } });
        }

        // ---- unrelated filler so the haystack is not only decoys ----
        for (int i = 0; i < 40; i++)
        {
            int k = i; string ext = new[] { ".bin", ".dll", ".exe", ".zip", ".txt", ".dat", ".csv", ".json" }[i % 8];
            plan.Extras.Add(new ExtraNeg { Key = "filler" + k, Ext = ext, Make = d => { File.WriteAllBytes(d, Rnd.Bytes((ulong)(9000 + k), 2000 + k * 3571)); return true; } });
        }
        return plan;
    }

    /// <summary>exact copy + renamed + extension-changed + the decoy family, all derived from the reference file.</summary>
    public static RefPlan AddExactOnly(GenContext ctx, CategoryPlan plan, string id, string refPath, string ext, string? subject, bool? isText = null)
    {
        var rp = new RefPlan { Id = id, Category = "other", ReferencePath = refPath, Subject = subject };
        var fi = new FileInfo(refPath);
        bool text = isText ?? TextExts.Contains(ext.ToLowerInvariant());
        long size = fi.Length;
        int seed = DataRoot.Seed(id + ctx.Seed);
        var mtime = fi.LastWriteTimeUtc; var ctime = fi.CreationTimeUtc;
        byte[] Read() => File.ReadAllBytes(refPath);
        bool small = size <= 64L * 1024 * 1024;

        void Neg(string name, string kind, Func<byte[]> make, bool sameTimes = false) =>
            rp.Variants.Add(new VariantSpec
            {
                Transform = name, Ext = ext, Expected = false, NegKind = kind, Params = kind,
                Make = d => { File.WriteAllBytes(d, make()); if (sameTimes) { File.SetLastWriteTimeUtc(d, mtime); File.SetCreationTimeUtc(d, ctime); } return true; }
            });

        rp.Variants.Add(new VariantSpec { Transform = "exact-copy", Ext = ext, MinClass = "1", Params = "byte copy (timestamps preserved)", Make = d => { File.Copy(refPath, d, true); return true; } });
        rp.Variants.Add(new VariantSpec { Transform = "renamed-copy", Ext = ext, MinClass = "1", Params = "byte copy, different name", Make = d => { File.Copy(refPath, d, true); return true; } });
        string alt = ext.ToLowerInvariant() switch { ".dll" => ".bin", ".exe" => ".bin", ".zip" => ".dat", ".7z" => ".dat", ".iso" => ".img", _ => ".bin" };
        rp.Variants.Add(new VariantSpec { Transform = "extension-changed", Ext = alt, Support = Support.BestEffort, MinClass = "1", Params = $"byte copy with extension {alt}", Make = d => { File.Copy(refPath, d, true); return true; } });
        if (small && size >= 16)
        {
            Neg("same-size-decoy", NegKind.SameSize, () => Decoys.SameSize(Read(), seed, text));
            Neg("same-metadata-decoy", NegKind.SameMetadata, () => Decoys.SameSize(Read(), seed + 1, text), sameTimes: true);
            if (size >= 64) Neg("same-head-tail-decoy", NegKind.SameHeadTail, () => Decoys.SameHeadTail(Read(), seed + 2, (int)Math.Min(65536, size / 4)));
            if (ext.ToLowerInvariant() is ".csv" or ".txt" or ".md")
                // in a text document a one-character edit is a minor edit of the same content, so it is a (near-duplicate) expected match, not a decoy
                rp.Variants.Add(new VariantSpec { Transform = "one-char-edit", Ext = ext, Support = Support.BestEffort, MinClass = "3", Params = "one byte flipped inside a text file", Make = d => { File.WriteAllBytes(d, Decoys.OneByte(Read(), 0.37)); return true; } });
            else Neg("one-byte-changed", NegKind.OneByte, () => Decoys.OneByte(Read(), 0.37));
        }
        plan.Refs.Add(rp);
        return rp;
    }

    // ---------- archives ----------
    static List<(string name, byte[] data)> ArchiveFiles(int seed, int count, SourceCatalog cat)
    {
        var l = new List<(string, byte[])>();
        var rnd = new Random(seed * 17 + 3);
        string[] words = "alpha bravo charlie delta echo foxtrot golf hotel india juliet kilo lima mike november oscar papa quebec romeo sierra tango uniform victor whiskey xray yankee zulu".Split(' ');
        for (int i = 0; i < count; i++)
        {
            if (i % 4 == 3) { l.Add(($"data/blob{seed}-{i}.bin", Rnd.Bytes((ulong)(seed * 100 + i), 20_000 + rnd.Next(80_000)))); continue; }
            var sb = new StringBuilder(); int lines = 200 + rnd.Next(800);
            for (int k = 0; k < lines; k++) { sb.Append(string.Join(' ', Enumerable.Range(0, 10).Select(_ => words[rnd.Next(words.Length)]))).Append(" #").Append(seed).Append('-').Append(i).Append('-').Append(k).Append('\n'); }
            l.Add(($"docs/file{seed}-{i}.txt", Encoding.UTF8.GetBytes(sb.ToString())));
        }
        return l;
    }

    static bool BuildArchive(GenContext ctx, string kind, List<(string name, byte[] data)> files, string dest, bool store = false)
    {
        switch (kind)
        {
            case "zip":
                {
                    using var fs = new FileStream(dest, FileMode.Create); using var z = new ZipArchive(fs, ZipArchiveMode.Create);
                    foreach (var (name, data) in files)
                    {
                        var e = z.CreateEntry(name, store ? CompressionLevel.NoCompression : CompressionLevel.Optimal); e.LastWriteTime = new DateTimeOffset(2021, 6, 1, 12, 0, 0, TimeSpan.Zero);
                        using var s = e.Open(); s.Write(data);
                    }
                    return true;
                }
            case "tgz":
                {
                    using var fs = new FileStream(dest, FileMode.Create);
                    using var gz = new GZipStream(fs, store ? CompressionLevel.Fastest : CompressionLevel.Optimal);
                    using var tar = new TarWriter(gz, TarEntryFormat.Pax, leaveOpen: true);
                    foreach (var (name, data) in files)
                    {
                        var e = new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(data), ModificationTime = new DateTimeOffset(2021, 6, 1, 12, 0, 0, TimeSpan.Zero) };
                        tar.WriteEntry(e);
                    }
                    return true;
                }
            case "7z":
                {
                    var tmpDir = Path.Combine(ctx.Root.Generated, "tmp", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(tmpDir);
                    try
                    {
                        foreach (var (name, data) in files) { var p = Path.Combine(tmpDir, name.Replace('/', Path.DirectorySeparatorChar)); Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllBytes(p, data); }
                        if (File.Exists(dest)) File.Delete(dest);
                        var (code, o) = Proc.Run(ctx.Tools.SevenZip!, new[] { "a", "-t7z", "-mx=5", dest, "." }, 300_000, tmpDir);
                        if (code != 0) throw new InvalidOperationException("7z failed: " + o);
                        return true;
                    }
                    finally { try { Directory.Delete(tmpDir, true); } catch { } }
                }
        }
        return false;
    }

    // ---------- PE fixtures ----------
    /// <summary>
    /// Builds (never runs) a tiny console project; returns the produced .exe (apphost) and .dll.
    /// Output is kept under generated\pe so later runs reuse it.
    /// </summary>
    static List<(string path, string ext)>? BuildPe(GenContext ctx, int variant)
    {
        string name = $"hello{variant}";
        string outDir = Path.Combine(ctx.Root.Generated, "pe"); Directory.CreateDirectory(outDir);
        string exe = Path.Combine(outDir, name + ".exe"), dll = Path.Combine(outDir, name + ".dll");
        if (File.Exists(exe) && File.Exists(dll)) return new() { (exe, ".exe"), (dll, ".dll") };
        string proj = Path.Combine(ctx.Root.Generated, "pe-src", name); Directory.CreateDirectory(proj);
        int payload = new[] { 0, 60_000, 400_000, 2_500_000, 9_000_000 }[variant - 1];
        File.WriteAllText(Path.Combine(proj, name + ".csproj"),
            $@"<Project Sdk=""Microsoft.NET.Sdk""><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><AssemblyName>{name}</AssemblyName><RootNamespace>{name}</RootNamespace><Nullable>disable</Nullable><ImplicitUsings>disable</ImplicitUsings><Deterministic>true</Deterministic><InvariantGlobalization>true</InvariantGlobalization><UseAppHost>true</UseAppHost></PropertyGroup>{(payload > 0 ? "<ItemGroup><EmbeddedResource Include=\"payload.bin\"/></ItemGroup>" : "")}</Project>");
        File.WriteAllText(Path.Combine(proj, "Program.cs"), $"namespace {name} {{ internal static class Program {{ private static int Main() {{ System.Console.WriteLine(\"hello fixture {variant} {Convert.ToHexString(Rnd.Bytes((ulong)variant, 8))}\"); return {variant}; }} }} }}\n");
        if (payload > 0) File.WriteAllBytes(Path.Combine(proj, "payload.bin"), Rnd.Bytes((ulong)variant * 1000, payload));
        string bin = Path.Combine(ctx.Root.Generated, "pe-build", name);
        var psi = new List<string> { "build", Path.Combine(proj, name + ".csproj"), "-c", "Release", "-o", bin, "--nologo", "-v", "q", "-p:BaseIntermediateOutputPath=" + Path.Combine(ctx.Root.Generated, "pe-obj", name) + Path.DirectorySeparatorChar };
        Environment.SetEnvironmentVariable("DOTNET_CLI_TELEMETRY_OPTOUT", "1");
        var (code, o) = Proc.Run(ctx.Tools.Dotnet!, psi, 300_000, ctx.Root.Root);
        if (code != 0 || !File.Exists(Path.Combine(bin, name + ".dll"))) { ctx.Shortfalls.Add($"other: dotnet build of {name} failed: {(o.Length > 300 ? o[^300..] : o)}"); return null; }
        long bytes = new FileInfo(Path.Combine(bin, name + ".dll")).Length + (File.Exists(Path.Combine(bin, name + ".exe")) ? new FileInfo(Path.Combine(bin, name + ".exe")).Length : 0);
        ctx.Budget.TryReserve(bytes);
        File.Copy(Path.Combine(bin, name + ".dll"), dll, true);
        try { Directory.Delete(Path.Combine(ctx.Root.Generated, "pe-obj", name), true); } catch { }
        if (File.Exists(Path.Combine(bin, name + ".exe"))) File.Copy(Path.Combine(bin, name + ".exe"), exe, true); else return new() { (dll, ".dll") };
        try { Directory.Delete(bin, true); } catch { }
        return new() { (exe, ".exe"), (dll, ".dll") };
    }
}
