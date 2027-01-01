namespace DupScout.Accuracy;

public static class ImageGen
{
    public const int DefaultRefs = 60;

    /// <summary>
    /// Picks references round-robin over same-subject sets (so most references have hard same-subject negatives), then singles;
    /// every other source photo becomes an extra negative.
    /// </summary>
    public static (List<SourceFile> refs, List<SourceFile> others) Select(IEnumerable<SourceFile> imgs, int count, int seed)
    {
        var all = imgs.OrderBy(f => f.Rel, StringComparer.Ordinal).ToList();
        var rnd = new Random(seed);
        var groups = all.Where(f => f.Set != null).GroupBy(f => f.Set!).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => g.OrderBy(_ => rnd.Next()).ToList()).ToList();
        var singles = all.Where(f => f.Set == null).OrderBy(_ => rnd.Next()).ToList();
        var picked = new List<SourceFile>();
        // aim: ~2/3 of the references from sets (two per set, then one more per set), rest singles
        int fromSets = Math.Min(all.Count(f => f.Set != null), count * 2 / 3);
        for (int round = 0; picked.Count < fromSets; round++)
        {
            bool any = false;
            foreach (var g in groups)
            {
                if (picked.Count >= fromSets) break;
                if (round < g.Count - 1 || (round == 0 && g.Count > 0)) { if (round < g.Count) { picked.Add(g[round]); any = true; } }
            }
            if (!any) break;
        }
        foreach (var s in singles) { if (picked.Count >= count) break; picked.Add(s); }
        foreach (var g in groups) foreach (var f in g) { if (picked.Count >= count) break; if (!picked.Contains(f)) picked.Add(f); }
        var set = picked.ToHashSet();
        return (picked.OrderBy(f => f.Rel, StringComparer.Ordinal).ToList(), all.Where(f => !set.Contains(f)).ToList());
    }

    public static CategoryPlan Plan(GenContext ctx, SourceCatalog cat, int refCount = DefaultRefs)
    {
        var plan = new CategoryPlan { Category = "images" };
        var imgs = DropNearDuplicates(ctx, cat.Of("images").Where(f => IsDecodable(f.Ext)).OrderBy(f => f.Rel, StringComparer.Ordinal).ToList());
        var (refs, others) = Select(imgs, refCount, ctx.Seed);
        int n = 0;
        foreach (var src in refs)
        {
            n++;
            var rp = new RefPlan { Id = $"img-{n:000}", Category = "images", ReferencePath = src.Path, Subject = src.Set };
            AddVariants(ctx, rp, src);
            plan.Refs.Add(rp);
        }
        foreach (var o in others)
            plan.Extras.Add(new ExtraNeg { Key = o.Rel, Ext = o.Ext, Subject = o.Set, Kind = o.Set == null ? NegKind.Unrelated : o.Set.StartsWith("lookalike:") ? NegKind.Lookalike : NegKind.SameSubject, Make = d => { File.Copy(o.Path, d, true); return true; } });
        return plan;
    }

    /// <summary>64-bit difference hash (9x8 grey) used only to clean the sources of near-identical photos (re-saved / lightly edited copies).</summary>
    public static ulong DHash(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var dec = System.Windows.Media.Imaging.BitmapDecoder.Create(fs, System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat | System.Windows.Media.Imaging.BitmapCreateOptions.IgnoreColorProfile, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
        var f = dec.Frames[0];
        double s = Math.Min(1.0, 160.0 / f.PixelWidth);
        System.Windows.Media.Imaging.BitmapSource small = s < 1 ? new System.Windows.Media.Imaging.TransformedBitmap(f, new System.Windows.Media.ScaleTransform(s, s)) : f;
        var r = Raster.FromSource(small).Resize(9, 8);
        double G(int x, int y) { int o = (y * 9 + x) * 4; return 0.114 * r.Px[o] + 0.587 * r.Px[o + 1] + 0.299 * r.Px[o + 2]; }
        ulong h = 0; int bit = 0;
        for (int y = 0; y < 8; y++) for (int x = 0; x < 8; x++) { if (G(x, y) > G(x + 1, y)) h |= 1UL << bit; bit++; }
        return h;
    }

    /// <summary>Photos whose difference hash is within 2 bits of an earlier one are the same picture saved twice; keeping both would make a true match look like a false positive.</summary>
    public static List<SourceFile> DropNearDuplicates(GenContext ctx, List<SourceFile> files)
    {
        var hashes = new ulong?[files.Count];
        Parallel.For(0, files.Count, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount / 2) }, i => { try { hashes[i] = DHash(files[i].Path); } catch { } });
        var keep = new List<SourceFile>(); var keptHash = new List<ulong>(); var keptFiles = new List<SourceFile>();
        for (int i = 0; i < files.Count; i++)
        {
            if (hashes[i] is not ulong h) { keep.Add(files[i]); continue; }
            int j = -1;
            for (int k = 0; k < keptHash.Count; k++)
            {
                if (System.Numerics.BitOperations.PopCount(keptHash[k] ^ h) > 2) continue;
                // members of one "visually similar, different subjects" group are deliberate look-alikes: they stay as hard negatives
                if (files[i].Set != null && files[i].Set!.StartsWith("lookalike:") && keptFiles[k].Set == files[i].Set) continue;
                j = k; break;
            }
            if (j >= 0) { ctx.Shortfalls.Add($"images: {files[i].Rel} left out, near-identical (dHash distance {System.Numerics.BitOperations.PopCount(keptHash[j] ^ h)}) to {keptFiles[j].Rel}"); continue; }
            keep.Add(files[i]); keptHash.Add(h); keptFiles.Add(files[i]);
        }
        return keep;
    }

    public static long Pixels(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var dec = System.Windows.Media.Imaging.BitmapDecoder.Create(fs, System.Windows.Media.Imaging.BitmapCreateOptions.DelayCreation | System.Windows.Media.Imaging.BitmapCreateOptions.IgnoreColorProfile, System.Windows.Media.Imaging.BitmapCacheOption.None);
            var f = dec.Frames[0]; return (long)f.PixelWidth * f.PixelHeight;
        }
        catch { return 0; }
    }

    static bool IsDecodable(string ext) => ext is ".jpg" or ".jpeg" or ".png" or ".bmp" or ".tif" or ".tiff" or ".gif";

    public static void AddVariants(GenContext ctx, RefPlan rp, SourceFile src)
    {
        var lazy = new Lazy<Raster>(() => Raster.Load(src.Path), LazyThreadSafetyMode.ExecutionAndPublication);
        int seed = DataRoot.Seed(rp.Id + ctx.Seed);
        string srcExt = src.Ext;
        long px = Pixels(src.Path);       // header-only read; large photos skip the formats that explode in size
        bool big = px > 1_500_000, huge = px > 3_000_000;   // big: skip BMP/TIFF/GIF/PNG/2x (they balloon); huge: also skip 1.5x
        bool heavy = src.Size > 1_500_000;     // big photos: skip the +-20% steps and the redundant edge strips to respect the disk budget

        void Copy(string name, string ext, string support, string min, string prm, Func<string, bool>? mk = null) =>
            rp.Variants.Add(new VariantSpec { Transform = name, Ext = ext, Support = support, MinClass = min, Params = prm, Make = mk ?? (d => { File.Copy(src.Path, d, true); return true; }) });
        void Img(string name, string ext, string support, string min, string prm, Func<Raster, Raster> tf, Raster.Format fmt, int q = 72) =>
            rp.Variants.Add(new VariantSpec { Transform = name, Ext = ext, Support = support, MinClass = min, Params = prm, Make = d => { tf(lazy.Value).Save(d, fmt, q); return true; } });
        // lossless-ish carrier for transforms: PNG when the source is lossless, JPEG q92 otherwise
        bool lossless = srcExt is ".png" or ".bmp" or ".tif" or ".tiff" or ".gif";
        var carrier = lossless ? Raster.Format.Png : Raster.Format.Jpeg;
        string cext = lossless ? ".png" : ".jpg";
        const string F = Support.Fully, B = Support.BestEffort, X = Support.ExpectedMiss;

        // --- byte-identical group ---
        Copy("exact-copy", srcExt, F, "1", "byte copy");
        Copy("renamed-copy", srcExt, F, "1", "byte copy, different file name");
        string altExt = srcExt switch { ".jpg" => ".jpeg", ".jpeg" => ".jpg", ".tif" => ".tiff", ".tiff" => ".tif", _ => ".jpg" };
        if (src.Size <= 1_000_000) Copy("extension-changed", altExt, srcExt is ".jpg" or ".jpeg" or ".tif" or ".tiff" ? F : B, "1", $"byte copy with extension {altExt}" + (altExt == ".jpg" && srcExt != ".jpg" ? " (misleading but still an image extension)" : ""));
        if (src.Size <= 1_000_000) Copy("extension-hidden", ".bin", X, "1", "byte copy with a non-image extension (.bin)");

        // --- re-encoding ---
        Img("jpeg-q90", ".jpg", F, "2", "JPEG quality 90", r => r, Raster.Format.Jpeg, 90);
        Img("jpeg-q60", ".jpg", F, "2", "JPEG quality 60", r => r, Raster.Format.Jpeg, 60);
        Img("jpeg-q30", ".jpg", B, "3", "JPEG quality 30", r => r, Raster.Format.Jpeg, 30);
        if (srcExt != ".png" && !big) Img("png-convert", ".png", F, "2", "lossless PNG conversion", r => r, Raster.Format.Png);
        else Img("jpeg-q95-from-png", ".jpg", F, "2", "JPEG quality 95 conversion of the PNG source", r => r, Raster.Format.Jpeg, 95);
        if (!big) Img("tiff-lzw", ".tif", F, "2", "TIFF with LZW compression", r => r, Raster.Format.Tiff);
        if (!big) Img("bmp", ".bmp", F, "2", "BMP conversion", r => r, Raster.Format.Bmp);
        if (!big) Img("gif-256", ".gif", B, "3", "GIF (256-colour halftone palette)", r => r, Raster.Format.Gif);
        rp.Variants.Add(new VariantSpec
        {
            Transform = "webp-q90", Ext = ".webp", Support = B, MinClass = "2", Params = "ffmpeg libwebp quality 90",
            Make = d => { ctx.Tools.RunFfmpeg("-i", src.Path, "-c:v", "libwebp", "-quality", "90", "-frames:v", "1", d); return true; }
        });

        // --- resizing ---
        Img("downscale-75", cext, F, "2", "scale 0.75, antialiased", r => r.Scale(0.75), carrier);
        Img("downscale-50", cext, F, "2", "scale 0.50", r => r.Scale(0.5), carrier);
        Img("downscale-25", cext, B, "3", "scale 0.25", r => r.Scale(0.25), carrier);
        if (!huge) Img("upscale-150", cext, F, "2", "scale 1.5", r => r.Scale(1.5), carrier);
        if (!big) Img("upscale-200", cext, F, "2", "scale 2.0", r => r.Scale(2.0), carrier);

        // --- crops (class 4 = PartialContent is acceptable) ---
        foreach (var pct in new[] { 90, 80, 70, 50 })
            Img($"crop-center-{pct}", cext, pct >= 80 ? F : pct == 70 ? B : X, "4", $"centre crop, {pct}% of each axis", r => r.CropFraction(pct / 100.0, pct / 100.0, 0.5, 0.5), carrier);
        foreach (var pct in new[] { 80, 60 })
        {
            Img($"crop-corner-{pct}", cext, pct == 80 ? B : X, "4", $"bottom-right corner crop, {pct}% of each axis", r => r.CropFraction(pct / 100.0, pct / 100.0, 1, 1), carrier);
            if (!heavy) Img($"crop-edge-{pct}", cext, X, "4", $"left-aligned strip, {pct}% of the width, full height (aspect ratio changes)", r => r.CropFraction(pct / 100.0, 1, 0, 0.5), carrier);
        }

        // --- orientation ---
        Img("rotate-90", cext, F, "3", "rotate 90 deg clockwise", r => r.Rotate(1), carrier);
        Img("rotate-180", cext, F, "3", "rotate 180 deg", r => r.Rotate(2), carrier);
        Img("rotate-270", cext, F, "3", "rotate 270 deg clockwise", r => r.Rotate(3), carrier);
        Img("rotate-5deg", cext, X, "any", "rotate 5 deg about the centre, black corners (not supported by design)", r => r.RotateAngle(5), carrier);
        Img("mirror-h", cext, F, "3", "horizontal mirror", r => r.MirrorH(), carrier);
        Img("mirror-v", cext, F, "3", "vertical mirror", r => r.MirrorV(), carrier);

        // --- photometric ---
        foreach (var d in heavy ? new[] { 0.10, -0.10 } : new[] { 0.10, -0.10, 0.20, -0.20 })
        {
            Img($"brightness{(d > 0 ? "+" : "-")}{Math.Abs(d) * 100:0}", cext, F, "3", $"brightness {d:+0.00;-0.00}", r => r.Brightness(d), carrier);
            Img($"contrast{(d > 0 ? "+" : "-")}{Math.Abs(d) * 100:0}", cext, F, "3", $"contrast {d:+0.00;-0.00}", r => r.Contrast(d), carrier);
        }
        Img("hue-shift-10", cext, B, "3", "hue rotated by 10 degrees", r => r.HueShift(10), carrier);
        Img("minor-edit", cext, B, "3", "3% caption box + 3x3 blur", r => r.MinorEdit(seed), carrier);

        // --- combos ---
        Img("resize50-jpeg60", ".jpg", F, "2", "scale 0.5 then JPEG q60", r => r.Scale(0.5), Raster.Format.Jpeg, 60);
        Img("crop80-resize60", ".jpg", B, "4", "centre crop 80% then scale 0.6, JPEG q85", r => r.CropFraction(0.8, 0.8, 0.5, 0.5).Scale(0.6), Raster.Format.Jpeg, 85);
        if (!heavy) Img("mirror-resize75-jpeg75", ".jpg", B, "3", "mirror, scale 0.75, JPEG q75", r => r.MirrorH().Scale(0.75), Raster.Format.Jpeg, 75);
    }
}
