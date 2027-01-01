using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using DupScout.Core.Analysis;
using DupScout.Core.Models;
using OpenCvSharp;

namespace DupScout.Core.Compare;

/// <summary>
/// "Which copy is the best one to keep?" - measured, transparent, and never certain when the evidence conflicts.
/// Images: real (effective) resolution, sharpness at a common size, compression (JPEG quality from quantisation tables + 8x8 blockiness), EXIF
/// completeness, integrity (truncation / decode), name hints, earliest date, upscale penalty. Largest or newest never wins by itself: a bloated
/// re-save is bigger but blockier, an upscaled copy has more pixels but no more detail. Other categories use the metadata the scan already stored
/// (video: resolution, bitrate, duration; audio: bitrate/lossless, duration, tags; documents: text length, pages, last modified).
/// Points per criterion are public (<see cref="FileQuality.Criteria"/>); the recommendation always carries the full ranking so the user can override.
/// Pure and thread-safe; decodes each image once (reduced-size grey versions for everything except native-grid metrics).
/// </summary>
public static partial class QualityAssessor
{
    const double ClearMargin = 10, SlightMargin = 4, ConflictShare = 0.35;
    static readonly string[] Major = { "resolution", "sharpness", "compression", "metadata" };

    public static GroupAssessment Assess(IReadOnlyList<FileRecord> members, QualityOptions? options = null, CancellationToken ct = default)
    {
        options ??= new QualityOptions();
        var sw = Stopwatch.StartNew();
        int n = members.Count;
        if (n == 0) return new GroupAssessment();

        var cats = members.Select(Resolve).ToArray();
        var dominant = cats.GroupBy(c => c).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).First().Key;
        bool mixed = cats.Distinct().Count() > 1;
        var probes = new ImageProbeResult?[n];
        try
        {
            if (dominant == FileCategory.Image && !mixed)
                Parallel.For(0, n, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, options.MaxParallelism), CancellationToken = ct },
                    i => probes[i] = ImageProbe.Probe(members[i].Path, options.ReadPixels, ct));

            var qs = (dominant == FileCategory.Image && !mixed) ? ScoreImages(members, probes, options, ct)
                   : mixed ? ScoreGeneric(members, cats, true)
                   : dominant switch
                   {
                       FileCategory.Video => ScoreVideo(members),
                       FileCategory.Audio => ScoreAudio(members),
                       FileCategory.Document => ScoreDocument(members),
                       _ => ScoreGeneric(members, cats, false),
                   };
            Rank(qs);
            var rec = Recommend(qs, dominant, mixed);
            var ordered = qs.OrderBy(q => q.Rank).ToList();
            return new GroupAssessment { Files = ordered, Recommendation = rec, ElapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 1) };
        }
        finally { foreach (var p in probes) p?.Dispose(); }
    }

    /// <summary>Diagnostics for tests/tuning: the round-trip error ratios (fractions 0.3,0.4,0.5,0.6,0.7,0.85) behind the effective-detail estimate of an image file.</summary>
    public static double[] DetailRatios(string path)
    {
        var bmp = DupScout.Core.Analysis.Images.WicDecoder.Load(path, _ => (0, 0), out _);
        if (bmp == null) return Array.Empty<double>();
        var conv = new System.Windows.Media.Imaging.FormatConvertedBitmap(bmp, System.Windows.Media.PixelFormats.Gray8, null, 0);
        var g = new byte[conv.PixelWidth * conv.PixelHeight]; conv.CopyPixels(g, conv.PixelWidth, 0);
        using var m = Mat.FromPixelData(conv.PixelHeight, conv.PixelWidth, MatType.CV_8UC1, g);
        return ImageProbe.EffectiveScaleDetail(m).Ratios;
    }

    static FileCategory Resolve(FileRecord f)
    {
        if (f.Category != FileCategory.Other) return f.Category;
        var ext = !string.IsNullOrEmpty(f.Extension) ? f.Extension : System.IO.Path.GetExtension(f.Path).ToLowerInvariant();
        return FileTypes.Classify(ext);
    }

    // ===================================================================================================================================
    // Images
    // ===================================================================================================================================

    static List<FileQuality> ScoreImages(IReadOnlyList<FileRecord> members, ImageProbeResult?[] probes, QualityOptions opt, CancellationToken ct)
    {
        int n = members.Count;
        // sharpness at the size every member can reach without upscaling
        int common = probes.Where(p => p is { Small: not null }).Select(p => Math.Max(p!.Small!.Cols, p.Small.Rows)).DefaultIfEmpty(0).Min();
        common = common == 0 ? 0 : Math.Max(128, common);
        var sharp = new (double S, double N)?[n];
        if (common > 0)
            for (int i = 0; i < n; i++)
                if (probes[i]?.Small != null) { ct.ThrowIfCancellationRequested(); sharp[i] = ImageProbe.SharpnessAt(probes[i]!.Small!, common); }

        bool folderMatters = members.Select(x => x.Folder.ToLowerInvariant()).Distinct().Count() > 1;
        var list = new List<FileQuality>(n);
        for (int i = 0; i < n; i++)
        {
            var f = members[i]; var p = probes[i]!;
            int w = p.Width > 0 ? p.Width : f.Meta?.Width ?? 0, h = p.Height > 0 ? p.Height : f.Meta?.Height ?? 0;
            var hints = NameHints(f, out _, folderMatters);
            bool up = p.PixelsRead && p.EffectiveScaleKnown && p.EffectiveScale <= 0.7;
            var props = new List<MediaProperty>
            {
                new("Pixels", $"{w}x{h} ({w * (double)h / 1e6:0.0} MP)"), new("File size", ImageComparer.Bytes(f.Size)),
                new("Format", p.Format.Length > 0 ? p.Format : f.Meta?.Format ?? f.Extension),
            };
            if (p.Jpeg.IsJpeg && p.Jpeg.Quality is { } jq) props.Add(new("JPEG quality", (p.Jpeg.QualityExact ? "~" : "about ") + jq + (p.Jpeg.Progressive ? " (progressive)" : "")));
            if (sharp[i] is { } s) props.Add(new("Sharpness", $"{s.S:0.0} (at {common}px)"));
            if (p.Blockiness is { } b) props.Add(new("Blockiness", b.ToString("0.00", CultureInfo.InvariantCulture)));
            if (p.EffectiveScaleKnown) props.Add(new("Real detail", p.EffectiveScale >= 0.99 ? "up to the pixel grid" : $"only up to {p.EffectiveScale * 100:0}% of the pixel grid"));
            props.Add(new("Metadata", p.Exif.Present));
            if (p.Exif.DateTaken != null) props.Add(new("Date taken", p.Exif.DateTaken));
            if (p.Timing.Length > 0) props.Add(new("Analysis time", p.Timing));
            props.Add(new("Integrity", p.Integrity == IntegrityStatus.Ok ? "decodes fully" : p.IntegrityDetail ?? p.Integrity.ToString()));
            list.Add(new FileQuality
            {
                FileId = f.Id, Sha256 = f.Sha256, Path = f.Path, Name = f.Name, Category = FileCategory.Image, SizeBytes = f.Size, Width = w, Height = h,
                Format = p.Format.Length > 0 ? p.Format : f.Meta?.Format ?? "",
                JpegQuality = p.Jpeg.IsJpeg ? p.Jpeg.Quality : null, JpegQualityApproximate = p.Jpeg.IsJpeg && !p.Jpeg.QualityExact,
                Sharpness = sharp[i]?.S, Noise = sharp[i]?.N, Blockiness = p.Blockiness,
                EffectiveScale = p.EffectiveScaleKnown ? p.EffectiveScale : 1, LikelyUpscaled = up,
                Exif = p.Exif, Integrity = p.Integrity, IntegrityDetail = p.IntegrityDetail,
                CreatedUtc = f.CreatedUtc, ModifiedUtc = f.ModifiedUtc, NameHints = hints, Properties = props,
            });
        }

        var el = list.Where(q => q.Eligible).ToList();
        double maxEff = el.Count == 0 ? 1 : el.Max(q => Math.Max(1e-6, q.EffectiveMegapixels));
        double? maxSharp = el.Select(q => q.Sharpness).Where(v => v != null).DefaultIfEmpty(null).Max();
        var earliest = EarliestSet(list);
        double? minBlock = el.Select(q => q.Blockiness).Where(v => v != null).DefaultIfEmpty(null).Min();
        for (int i = 0; i < n; i++)
        {
            var q = list[i]; var c = new List<CriterionScore>();
            double rel = Math.Max(1e-6, q.EffectiveMegapixels) / maxEff;
            double res = Math.Clamp(1 + Math.Log2(rel) / 2, 0, 1);
            c.Add(new("resolution", "Resolution (real detail)", 30 * res, 30, $"{q.Width}x{q.Height}" + (q.LikelyUpscaled ? $" (upscaled, real detail ~{q.EffectiveScale * q.Width:0}px wide)" : "")));
            if (maxSharp is > 0 && q.Sharpness is { } sh)
                c.Add(new("sharpness", "Sharpness", 15 * Math.Clamp(sh / maxSharp.Value * 1.05, 0, 1), 15, sh.ToString("0.0", CultureInfo.InvariantCulture)));
            double blockPenalty = q.Blockiness is { } bk && minBlock != null ? Math.Clamp((bk - minBlock.Value - 0.03) / 0.5, 0, 1) : 0;
            double qTerm; string cDetail;
            if (q.JpegQuality is { } jq) { qTerm = Math.Clamp((jq - 30) / 65.0, 0, 1); cDetail = "JPEG quality " + (q.JpegQualityApproximate ? "about " : "~") + jq; }
            else if (IsLossless(q.Format)) { qTerm = 1; cDetail = "lossless " + q.Format; }
            else { qTerm = 0.7; cDetail = q.Format.Length > 0 ? q.Format + " (compression not measured)" : "compression not measured"; }
            if (q.Blockiness is { } bk2) cDetail += $", blockiness {bk2:0.00}";
            c.Add(new("compression", "Compression / artefacts", 18 * qTerm * (1 - 0.75 * blockPenalty), 18, cDetail));
            c.Add(new("metadata", "Metadata completeness", 12 * q.MetadataCompleteness, 12, q.Exif.Present));
            c.Add(new("provenance", "File name / location", 8 * HintScore(q), 8, q.NameHints.Count == 0 ? "no hints" : string.Join("; ", q.NameHints)));
            var created = Created(q);
            c.Add(new("earliest", "Earliest date", earliest.Contains(i) ? 4 : 0, 4, created.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)));
            if (q.LikelyUpscaled) c.Add(new("upscale", "Upscaled copy (penalty)", -8, 0, "little real detail finer than " + (q.EffectiveScale * 100).ToString("0", CultureInfo.InvariantCulture) + "% of its pixel grid"));
            Finish(q, c);
        }
        return list;
    }

    static bool IsLossless(string fmt) => fmt.Contains("PNG", StringComparison.OrdinalIgnoreCase) || fmt.Contains("BMP", StringComparison.OrdinalIgnoreCase)
        || fmt.Contains("TIFF", StringComparison.OrdinalIgnoreCase) || fmt.Contains("TIF", StringComparison.OrdinalIgnoreCase);

    // ---- name / folder hints ----------------------------------------------------------------------------------------------------

    [GeneratedRegex(@"(?i)(^copy of\b|[ _-]copy\b|\bcopy \(\d+\)|\(\d+\)(\.[^.]+)?$|[ _-]kopie\b)")] private static partial Regex CopyName();
    [GeneratedRegex(@"(?i)(^IMG-\d{8}-WA\d{4}|WhatsApp Image|^VID-\d{8}-WA\d{4}|-WA\d{4}\b)")] private static partial Regex WhatsAppName();
    [GeneratedRegex(@"(?i)([ _-](edit|edited|resized?|thumb|thumbnail|small|compressed|lowres|low-res|web|optimi[sz]ed)\b|\bscreenshot\b)")] private static partial Regex DerivedName();
    [GeneratedRegex(@"(?i)^(IMG_\d{4,}|DSC[_F]?\d{4,}|PXL_\d{8}|P\d{7}|DJI_\d+|IMG_\d{8}_\d{6}|\d{8}_\d{6}|_?MG_\d{4})")] private static partial Regex CameraName();
    static readonly string[] GoodFolders = { "pictures", "photos", "originals", "masters", "library", "camera", "dcim" };
    static readonly string[] BadFolders = { "downloads", "temp", "tmp", "cache", "backup", "backups", "copy", "copies", "duplicate", "duplicates", "trash", "recycle", "old", "unsorted", "inbox" };

    static List<string> NameHints(FileRecord f, out double score, bool folderMatters = true)
    {
        var hints = new List<string>(); score = 0;
        string name = f.Name;
        if (WhatsAppName().IsMatch(name)) { hints.Add("WhatsApp-style name (messaging apps re-compress and strip metadata)"); score -= 1.0; }
        if (CopyName().IsMatch(name)) { hints.Add("name looks like a copy"); score -= 0.7; }
        if (DerivedName().IsMatch(name)) { hints.Add("name suggests an edited/resized version"); score -= 0.5; }
        if (CameraName().IsMatch(name)) { hints.Add("camera-style file name"); score += 0.3; }
        var segs = folderMatters ? f.Folder.Split('\\', '/').Where(s => s.Length > 0).Select(s => s.ToLowerInvariant()).ToArray() : Array.Empty<string>();
        if (segs.Any(s => BadFolders.Contains(s))) { hints.Add("in a download/temp/backup-style folder"); score -= 0.3; }
        if (segs.Any(s => GoodFolders.Contains(s))) { hints.Add("in a primary photo library folder"); score += 0.2; }
        score = Math.Clamp(score, -1, 0.5);
        return hints;
    }

    // hint score is stored by recomputing from the hint texts (keeps FileQuality immutable)
    static double HintScore(FileQuality q)
    {
        double s = 0;
        foreach (var h in q.NameHints)
        {
            if (h.StartsWith("WhatsApp", StringComparison.Ordinal)) s -= 1.0;
            else if (h.StartsWith("name looks like a copy", StringComparison.Ordinal)) s -= 0.7;
            else if (h.StartsWith("name suggests", StringComparison.Ordinal)) s -= 0.5;
            else if (h.StartsWith("camera-style", StringComparison.Ordinal)) s += 0.3;
            else if (h.StartsWith("in a download", StringComparison.Ordinal)) s -= 0.3;
            else if (h.StartsWith("in a primary", StringComparison.Ordinal)) s += 0.2;
        }
        return Math.Clamp(s, -1, 0.5);
    }

    static DateTime Created(FileQuality q) => q.CreatedUtc < q.ModifiedUtc ? q.CreatedUtc : q.ModifiedUtc;

    /// <summary>Indices of the members within 2 s of the group's earliest date; empty when all dates are alike (no information).</summary>
    static HashSet<int> EarliestSet(List<FileQuality> l)
    {
        var res = new HashSet<int>();
        var dates = l.Select(Created).ToArray();
        var min = dates.Min(); var max = dates.Max();
        if ((max - min).TotalSeconds <= 2) return res;
        for (int i = 0; i < dates.Length; i++) if ((dates[i] - min).TotalSeconds <= 2) res.Add(i);
        return res;
    }

    // ===================================================================================================================================
    // Video / audio / documents / other
    // ===================================================================================================================================

    [GeneratedRegex(@"(\d+)\s*kbps")] private static partial Regex Kbps();
    [GeneratedRegex(@"([\d,\.]+)\s*words")] private static partial Regex Words();
    [GeneratedRegex(@"(\d+)\s*pages?")] private static partial Regex Pages();

    static int ParseKbps(FileRecord f) => Kbps().Match(f.Meta?.Info ?? "") is { Success: true } m ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)
        : Kbps().Match(f.Meta?.Format ?? "") is { Success: true } m2 ? int.Parse(m2.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
    static string Codec(FileRecord f) => (f.Meta?.Format ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.ToLowerInvariant() ?? "";
    static long ParseWords(FileRecord f) => Words().Match(f.Meta?.Info ?? "") is { Success: true } m && long.TryParse(m.Groups[1].Value.Replace(",", "").Replace(".", ""), out var v) ? v : 0;
    static int ParsePages(FileRecord f) => Pages().Match(f.Meta?.Info ?? "") is { Success: true } m ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
    static string Dur(long ms) => TimeSpan.FromMilliseconds(ms).ToString(ms >= 3600_000 ? @"h\:mm\:ss" : @"m\:ss");

    static FileQuality Base(FileRecord f, FileCategory cat, List<MediaProperty> props, out List<string> hints, bool folderMatters = false)
    {
        hints = NameHints(f, out _, folderMatters);
        return new FileQuality
        {
            FileId = f.Id, Sha256 = f.Sha256, Path = f.Path, Name = f.Name, Category = cat, SizeBytes = f.Size, Width = f.Meta?.Width ?? 0, Height = f.Meta?.Height ?? 0,
            Format = f.Meta?.Format ?? f.Extension, CreatedUtc = f.CreatedUtc, ModifiedUtc = f.ModifiedUtc, NameHints = hints, Properties = props,
            Integrity = IntegrityStatus.NotChecked,
        };
    }

    static CriterionScore Prov(FileQuality q) => new("provenance", "File name / location", 8 * HintScore(q), 8, q.NameHints.Count == 0 ? "no hints" : string.Join("; ", q.NameHints));

    static List<FileQuality> ScoreVideo(IReadOnlyList<FileRecord> m)
    {
        var l = new List<FileQuality>();
        foreach (var f in m)
            l.Add(Base(f, FileCategory.Video, new()
            {
                new("File size", ImageComparer.Bytes(f.Size)), new("Resolution", f.Meta?.Width is > 0 ? $"{f.Meta.Width}x{f.Meta.Height}" : "unknown"),
                new("Duration", f.Meta?.DurationMs is > 0 ? Dur(f.Meta.DurationMs!.Value) : "unknown"),
                new("Bitrate", ParseKbps(f) > 0 ? ParseKbps(f) + " kbps" : "unknown"), new("Codec", Codec(f).Length > 0 ? Codec(f) : "unknown"),
            }, out _));
        long maxPx = m.Max(f => (long)(f.Meta?.Width ?? 0) * (f.Meta?.Height ?? 0)); int maxBr = m.Max(ParseKbps); long maxDur = m.Max(f => f.Meta?.DurationMs ?? 0);
        var earliest = EarliestSet(l);
        for (int i = 0; i < m.Count; i++)
        {
            var f = m[i]; var q = l[i]; var c = new List<CriterionScore>();
            long px = (long)(f.Meta?.Width ?? 0) * (f.Meta?.Height ?? 0);
            if (maxPx > 0) c.Add(new("resolution", "Resolution", 30 * Math.Clamp(1 + Math.Log2(Math.Max(1, px) / (double)maxPx) / 2, 0, 1), 30, px > 0 ? $"{f.Meta!.Width}x{f.Meta.Height}" : "unknown"));
            if (maxBr > 0) c.Add(new("bitrate", "Bitrate", 25 * Math.Clamp(ParseKbps(f) / (double)maxBr, 0, 1), 25, ParseKbps(f) > 0 ? ParseKbps(f) + " kbps" : "unknown"));
            if (maxDur > 0) { long d = f.Meta?.DurationMs ?? 0; c.Add(new("duration", "Duration", 20 * Math.Clamp(d / (double)maxDur / 0.98, 0, 1), 20, d > 0 ? Dur(d) : "unknown")); }
            c.Add(Prov(q));
            c.Add(Earliest(q, earliest.Contains(i)));
            Finish(q, c);
        }
        return l;
    }

    static List<FileQuality> ScoreAudio(IReadOnlyList<FileRecord> m)
    {
        var l = new List<FileQuality>();
        foreach (var f in m)
            l.Add(Base(f, FileCategory.Audio, new()
            {
                new("File size", ImageComparer.Bytes(f.Size)), new("Codec", Codec(f).Length > 0 ? Codec(f) : "unknown"),
                new("Bitrate", ParseKbps(f) > 0 ? ParseKbps(f) + " kbps" : IsLosslessAudio(Codec(f)) ? "lossless" : "unknown"),
                new("Duration", f.Meta?.DurationMs is > 0 ? Dur(f.Meta.DurationMs!.Value) : "unknown"), new("Tags", string.IsNullOrEmpty(f.Meta?.Info) ? "none" : f.Meta!.Info!),
            }, out _));
        int maxBr = m.Max(ParseKbps); long maxDur = m.Max(f => f.Meta?.DurationMs ?? 0);
        var earliest = EarliestSet(l);
        for (int i = 0; i < m.Count; i++)
        {
            var f = m[i]; var q = l[i]; var c = new List<CriterionScore>();
            bool lossless = IsLosslessAudio(Codec(f));
            double brTerm = lossless ? 1 : maxBr > 0 ? Math.Clamp(ParseKbps(f) / (double)maxBr, 0, 1) : 0.5;
            if (!lossless && m.Any(o => IsLosslessAudio(Codec(o)))) brTerm = Math.Min(brTerm, 0.5);
            c.Add(new("bitrate", "Bitrate / lossless", 30 * brTerm, 30, lossless ? "lossless " + Codec(f) : ParseKbps(f) > 0 ? ParseKbps(f) + " kbps" : "unknown"));
            if (maxDur > 0) { long d = f.Meta?.DurationMs ?? 0; c.Add(new("duration", "Duration", 20 * Math.Clamp(d / (double)maxDur / 0.98, 0, 1), 20, d > 0 ? Dur(d) : "unknown")); }
            c.Add(new("tags", "Tags", string.IsNullOrEmpty(f.Meta?.Info) ? 0 : 12, 12, string.IsNullOrEmpty(f.Meta?.Info) ? "none" : f.Meta!.Info!));
            c.Add(Prov(q));
            c.Add(Earliest(q, earliest.Contains(i)));
            Finish(q, c);
        }
        return l;
    }

    static bool IsLosslessAudio(string codec) => codec is "flac" or "alac" or "ape" or "wavpack" or "wav" or "aiff" || codec.StartsWith("pcm", StringComparison.Ordinal);

    static List<FileQuality> ScoreDocument(IReadOnlyList<FileRecord> m)
    {
        var l = new List<FileQuality>();
        foreach (var f in m)
            l.Add(Base(f, FileCategory.Document, new()
            {
                new("File size", ImageComparer.Bytes(f.Size)), new("Format", f.Meta?.Format ?? f.Extension),
                new("Text", ParseWords(f) > 0 ? ParseWords(f).ToString("N0", CultureInfo.InvariantCulture) + " words" : "unknown"),
                new("Pages", ParsePages(f) > 0 ? ParsePages(f).ToString(CultureInfo.InvariantCulture) : "unknown"),
                new("Modified", f.ModifiedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)),
            }, out _));
        long maxW = m.Max(ParseWords); int maxP = m.Max(ParsePages); var newest = m.Max(f => f.ModifiedUtc);
        bool anyDiffMod = m.Select(f => f.ModifiedUtc).Distinct().Count() > 1;
        for (int i = 0; i < m.Count; i++)
        {
            var f = m[i]; var q = l[i]; var c = new List<CriterionScore>();
            if (maxW > 0) c.Add(new("text", "Text content", 30 * Math.Clamp(ParseWords(f) / (double)maxW / 0.98, 0, 1), 30, ParseWords(f).ToString("N0", CultureInfo.InvariantCulture) + " words"));
            if (maxP > 0) c.Add(new("pages", "Pages", 10 * Math.Clamp(ParsePages(f) / (double)maxP, 0, 1), 10, ParsePages(f) + " pages"));
            if (anyDiffMod) c.Add(new("modified", "Last modified (latest edition)", (newest - f.ModifiedUtc).TotalSeconds <= 2 ? 10 : 0, 10, f.ModifiedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)));
            c.Add(Prov(q));
            Finish(q, c);
        }
        return l;
    }

    static List<FileQuality> ScoreGeneric(IReadOnlyList<FileRecord> m, FileCategory[] cats, bool mixed)
    {
        var l = new List<FileQuality>();
        for (int i = 0; i < m.Count; i++)
            l.Add(Base(m[i], cats[i], new() { new("File size", ImageComparer.Bytes(m[i].Size)), new("Modified", m[i].ModifiedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)) }, out _));
        var earliest = EarliestSet(l);
        for (int i = 0; i < m.Count; i++) Finish(l[i], new() { Prov(l[i]), Earliest(l[i], earliest.Contains(i)) });
        return l;
    }

    static CriterionScore Earliest(FileQuality q, bool isEarliest) =>
        new("earliest", "Earliest date", isEarliest ? 4 : 0, 4, Created(q).ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));

    static void Finish(FileQuality q, List<CriterionScore> c)
    {
        q.Criteria = c;
        q.Score = Math.Round(c.Sum(x => x.Points), 4);
    }

    // ===================================================================================================================================
    // Ranking + recommendation
    // ===================================================================================================================================

    static void Rank(List<FileQuality> qs)
    {
        var ordered = qs.OrderByDescending(q => q.Eligible).ThenByDescending(q => q.Score)
            .ThenBy(q => Created(q)).ThenBy(q => q.Name.Length).ThenBy(q => q.Path, StringComparer.OrdinalIgnoreCase).ToList();
        for (int i = 0; i < ordered.Count; i++) ordered[i].Rank = i + 1;
    }

    static KeeperRecommendation Recommend(List<FileQuality> qs, FileCategory cat, bool mixed)
    {
        var ranking = qs.OrderBy(q => q.Rank).Select(q => new RankedFile(q.FileId, q.Path, q.Rank, q.Score)).ToList();
        var el = qs.Where(q => q.Eligible).OrderBy(q => q.Rank).ToList();
        var caveats = new List<string>();
        if (el.Count == 0)
        {
            return new KeeperRecommendation
            {
                Headline = "No file can be recommended: every copy is damaged or unreadable.", Ranking = ranking,
                Reasons = new[] { "None of the files decodes completely." },
                Caveats = new[] { "Do not delete anything before checking the originals or a backup." },
                Others = qs.Select(q => new WhyNot(q.FileId, q.Path, new[] { q.IntegrityDetail ?? "damaged" })).ToList(),
            };
        }
        var top = el[0]; var second = el.Count > 1 ? el[1] : null;
        double margin = second == null ? 99 : top.Score - second.Score;

        // criteria that disagree with the winner
        var conflicts = new List<string>();
        if (second != null)
            foreach (var id in Major)
            {
                var ct = top.Criteria.FirstOrDefault(x => x.Id == id); var cs = second.Criteria.FirstOrDefault(x => x.Id == id);
                if (ct == null || cs == null) continue;
                if (cs.Points - ct.Points >= ConflictShare * ct.MaxPoints) conflicts.Add(Describe(second, cs, top, ct, true));
            }
        // other eligible members beating the winner on a major criterion
        foreach (var o in el.Skip(2))
            foreach (var id in Major)
            {
                var ct = top.Criteria.FirstOrDefault(x => x.Id == id); var co = o.Criteria.FirstOrDefault(x => x.Id == id);
                if (ct != null && co != null && co.Points - ct.Points >= ConflictShare * ct.MaxPoints) { conflicts.Add(Describe(o, co, top, ct, true)); break; }
            }

        bool identicalContent = AllSameHash(el);
        KeeperConfidence conf = margin >= ClearMargin ? KeeperConfidence.Clear : margin >= SlightMargin ? KeeperConfidence.Slight : KeeperConfidence.Tie;
        if (conflicts.Count > 0 && conf == KeeperConfidence.Clear) conf = KeeperConfidence.Slight;
        if (conflicts.Count >= 2 && margin < 15) conf = KeeperConfidence.Tie;
        if (identicalContent) conf = KeeperConfidence.Tie;
        if (el.Count == 1 && qs.Count > 1) conf = KeeperConfidence.Clear;

        var reasons = new List<string>();
        if (identicalContent) reasons.Add("The files are byte-identical; any of them can be kept. This one has the best name/location and earliest date.");
        else if (el.Count == 1 && qs.Count > 1) reasons.Add("It is the only copy that opens and decodes completely.");
        else if (second != null)
        {
            foreach (var cs in top.Criteria.OrderByDescending(x => x.MaxPoints))
            {
                if (cs.MaxPoints <= 0) continue;
                var cmp = el.Skip(1).Select(o => (o, c: o.Criteria.FirstOrDefault(x => x.Id == cs.Id))).Where(t => t.c != null).ToList();
                if (cmp.Count == 0 || cmp.Any(t => t.c!.Points - cs.Points >= 0.2 * cs.MaxPoints)) continue;      // someone is clearly better here: a caveat, not a reason
                var beaten = cmp.Where(t => cs.Points - t.c!.Points >= 0.2 * cs.MaxPoints).OrderByDescending(t => t.c!.Points).FirstOrDefault();
                if (beaten.c != null) reasons.Add(Phrase(cs, beaten.c, true, top, beaten.o));          // compared with the closest file it clearly beats
            }
            // native vs upscaled: the winner has fewer pixels than an upscaled competitor
            foreach (var o in el.Skip(1).Where(o => o.LikelyUpscaled && o.Megapixels > top.Megapixels * 1.1))
                reasons.Insert(0, $"Native resolution: the {o.Width}x{o.Height} copy is an upscaled version of a smaller picture (no extra detail), while this one is {top.Width}x{top.Height}.");
        }
        if (reasons.Count == 0) reasons.Add(conf == KeeperConfidence.Tie ? "No criterion separates the files clearly; they are equivalent on everything measured." : "Slightly better on the combined score, without one decisive reason.");

        foreach (var c in conflicts) caveats.Add("Criteria disagree: " + c);
        if (conf == KeeperConfidence.Tie) caveats.Add("No clear winner; choose by location, name or personal preference. The ranking is not a verdict.");
        else if (conf == KeeperConfidence.Slight) caveats.Add("The margin is small; look at both before deleting anything.");
        if (qs.Any(q => q.JpegQualityApproximate)) caveats.Add("JPEG quality is estimated from the quantisation tables; non-standard tables (cameras, editors) make it approximate.");
        if (cat == FileCategory.Image && el.Count > 1 && el.Max(q => q.Width / (double)Math.Max(1, q.Height)) / el.Min(q => q.Width / (double)Math.Max(1, q.Height)) > 1.03)
            caveats.Add("The files have different aspect ratios (a crop?): sharpness is compared on different framing and is only indicative.");
        if (cat == FileCategory.Image && qs.Any(q => q.Exif.IsEmpty) && qs.Any(q => !q.Exif.IsEmpty))
            caveats.Add("Missing metadata may have been removed by a messaging app or editor rather than lost: it says nothing about pixel quality.");
        foreach (var u in qs.Where(q => q.LikelyUpscaled)) caveats.Add($"{u.Name} looks upscaled or very soft (estimate from frequency content): its extra pixels carry little extra detail.");
        if (cat == FileCategory.Image && qs.Any(q => q.Path.Length > 0) && qs.Any(q => q.SizeBytes > 0) && top.SizeBytes < el.Skip(1).Select(q => q.SizeBytes).DefaultIfEmpty(0).Max() * 0.8)
            caveats.Add("The recommended file is smaller than another copy; size alone is not a quality signal (re-saves often grow without gaining detail).");
        if (cat == FileCategory.Document) caveats.Add("Documents are compared by text length and last-modified date only; open both to be sure which edition is current.");
        if (cat == FileCategory.Video || cat == FileCategory.Audio) caveats.Add("Bitrates are compared as stored; different codecs are not equally efficient, so equal numbers do not mean equal quality.");
        if (mixed) caveats.Add("The group mixes file types: only name, location and date were compared.");
        if (qs.Any(q => !q.Eligible)) caveats.Add("Damaged or unreadable files were excluded from the recommendation.");
        if (qs.Any(q => q.Category == FileCategory.Image && q.Integrity == IntegrityStatus.NotChecked)) caveats.Add("Pixels were not decoded: sharpness, artefacts and integrity were not assessed.");

        var others = new List<WhyNot>();
        foreach (var o in qs.Where(q => !ReferenceEquals(q, top)).OrderBy(q => q.Rank))
            others.Add(new WhyNot(o.FileId, o.Path, WhyNotReasons(top, o)));

        string headline = conf switch
        {
            KeeperConfidence.Clear => $"Keep {top.Name}: clearly the best copy.",
            KeeperConfidence.Slight => $"Slight preference for {top.Name}.",
            _ => $"No clear winner; {top.Name} edges ahead.",
        };
        return new KeeperRecommendation
        {
            KeepFileId = top.FileId, KeepPath = top.Path, Confidence = conf, Headline = headline, Reasons = reasons, Caveats = caveats,
            Others = others, Ranking = ranking, Margin = Math.Round(margin, 2),
        };
    }

    static bool AllSameHash(List<FileQuality> el) =>
        el.Count > 1 && el.All(q => !string.IsNullOrEmpty(q.Sha256)) && el.Select(q => q.Sha256!.ToLowerInvariant()).Distinct().Count() == 1;

    // ---- wording -----------------------------------------------------------------------------------------------------------------

    static string Vs(string a, string b)
    {
        int cut = 0;
        for (int i = 0; i < Math.Min(a.Length, b.Length) && a[i] == b[i]; i++) if (a[i] == ' ') cut = i + 1;
        return cut > 0 ? $"{a} vs {b[cut..]}" : $"{a} vs {b}";
    }

    /// <summary>Phrase for "winner is better on this criterion" (good=true) with the numbers.</summary>
    static string Phrase(CriterionScore win, CriterionScore other, bool good, FileQuality w, FileQuality o) => win.Id switch
    {
        "resolution" => $"Higher resolution ({Vs(win.Detail, other.Detail)})",
        "sharpness" => $"Sharper at the same size (detail {win.Detail} vs {other.Detail})",
        "compression" => $"Less compression / fewer artefacts ({Vs(win.Detail, other.Detail)})",
        "metadata" => $"More complete metadata ({win.Detail} vs {other.Detail})",
        "provenance" => win.Points > 0 || other.Points < 0 ? $"Original-looking name or location ({(other.Points < 0 ? "the other: " + other.Detail : win.Detail)})" : $"Better name/location ({win.Detail})",
        "earliest" => "Earliest copy, likely the original",
        "bitrate" => $"Higher bitrate ({Vs(win.Detail, other.Detail)})",
        "duration" => $"Longer ({win.Detail} vs {other.Detail})",
        "text" => $"More text content ({win.Detail} vs {other.Detail})",
        "pages" => $"More pages ({win.Detail} vs {other.Detail})",
        "tags" => "Has tags (artist/title) the other lacks",
        "modified" => $"Most recently modified ({win.Detail})",
        _ => win.Label,
    };

    /// <summary>A competitor's advantage described for the caveat list.</summary>
    static string Describe(FileQuality better, CriterionScore cb, FileQuality worse, CriterionScore cw, bool _) => cb.Id switch
    {
        "resolution" => $"{better.Name} has higher resolution ({Vs(cb.Detail, cw.Detail)}).",
        "sharpness" => $"{better.Name} is sharper (detail {cb.Detail} vs {cw.Detail}).",
        "compression" => $"{better.Name} is less compressed ({Vs(cb.Detail, cw.Detail)}).",
        "metadata" => $"{better.Name} has more complete metadata ({cb.Detail} vs {cw.Detail}).",
        _ => $"{better.Name} scores better on {cb.Label.ToLowerInvariant()}.",
    };

    static IReadOnlyList<string> WhyNotReasons(FileQuality top, FileQuality o)
    {
        var r = new List<string>();
        if (!o.Eligible) { r.Add("Damaged: " + (o.IntegrityDetail ?? o.Integrity.ToString()) + " Never recommended."); return r; }
        foreach (var co in o.Criteria)
        {
            var ct = top.Criteria.FirstOrDefault(x => x.Id == co.Id);
            if (co.Id == "upscale") { r.Add($"Looks upscaled (estimate): {co.Detail}."); continue; }
            if (ct == null || ct.MaxPoints <= 0) continue;
            if (ct.Points - co.Points >= 0.15 * ct.MaxPoints)
                r.Add(co.Id switch
                {
                    "resolution" => $"Lower resolution ({Vs(co.Detail, ct.Detail)})",
                    "sharpness" => $"Less sharp (detail {co.Detail} vs {ct.Detail})",
                    "compression" => $"More compressed / more artefacts ({Vs(co.Detail, ct.Detail)})",
                    "metadata" => $"Less metadata ({co.Detail} vs {ct.Detail})",
                    "provenance" => $"Name or location is less original-looking ({co.Detail})",
                    "earliest" => $"Later copy ({co.Detail})",
                    "bitrate" => $"Lower bitrate ({Vs(co.Detail, ct.Detail)})",
                    "duration" => $"Shorter ({co.Detail} vs {ct.Detail})",
                    "text" => $"Less text ({co.Detail} vs {ct.Detail})",
                    "pages" => $"Fewer pages ({co.Detail} vs {ct.Detail})",
                    "tags" => "No tags",
                    "modified" => $"Older edition ({co.Detail})",
                    _ => co.Label,
                });
        }
        if (o.SizeBytes > top.SizeBytes * 1.3 && top.SizeBytes > 0 && r.Count > 0 && o.Category == FileCategory.Image)
            r.Add($"Larger file ({ImageComparer.Bytes(o.SizeBytes)} vs {ImageComparer.Bytes(top.SizeBytes)}) without extra detail");
        if (o.JpegQuality is >= 85 && o.Blockiness is { } ob && top.Blockiness is { } tb && ob - tb >= 0.5)
            r.Add("Estimate: its blocking is far stronger than its quality setting implies, which usually means a re-save of a lower-quality copy");
        if (r.Count == 0) r.Add("Equivalent to the recommended file on everything measured; it ranks lower only by a small margin.");
        return r;
    }
}
