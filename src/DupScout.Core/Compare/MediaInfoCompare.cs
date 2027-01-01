using System.Globalization;
using System.Text.RegularExpressions;
using DupScout.Core.Analysis;
using DupScout.Core.Models;

namespace DupScout.Core.Compare;

public enum BetterSide { A, B, Same, Unknown }

/// <summary>One row of the property table for non-image comparison. <see cref="Better"/> is Unknown when a larger/newer value is not inherently better (file size, dates).</summary>
public sealed record MediaInfoRow(string Property, string ValueA, string ValueB, BetterSide Better, string? Note = null);

/// <summary>Property-by-property comparison of two files using only what the scan already stored (FileRecord + FileMeta). No decoding, no new dependencies.</summary>
public static partial class MediaInfoCompare
{
    [GeneratedRegex(@"(\d+)\s*kbps")] private static partial Regex Kbps();
    [GeneratedRegex(@"([\d,\.]+)\s*words")] private static partial Regex Words();
    [GeneratedRegex(@"(\d+)\s*pages?")] private static partial Regex Pages();
    [GeneratedRegex(@"([\d\.]+)\s*fps")] private static partial Regex Fps();

    public static IReadOnlyList<MediaInfoRow> Compare(FileRecord a, FileRecord b)
    {
        var rows = new List<MediaInfoRow>();
        var cat = a.Category != FileCategory.Other ? a.Category : FileTypes.Classify(a.Extension);
        var inv = CultureInfo.InvariantCulture;

        rows.Add(Row("File size", Bytes(a.Size), Bytes(b.Size), a.Size == b.Size ? BetterSide.Same : BetterSide.Unknown,
            a.Size == b.Size ? null : "Size alone is not a quality signal."));
        rows.Add(Row("Format", a.Meta?.Format ?? a.Extension, b.Meta?.Format ?? b.Extension, Eq(a.Meta?.Format ?? a.Extension, b.Meta?.Format ?? b.Extension)));

        long pxA = (long)(a.Meta?.Width ?? 0) * (a.Meta?.Height ?? 0), pxB = (long)(b.Meta?.Width ?? 0) * (b.Meta?.Height ?? 0);
        if (cat is FileCategory.Image or FileCategory.Video && (pxA > 0 || pxB > 0))
        {
            rows.Add(Row("Resolution", Dims(a), Dims(b), Higher(pxA, pxB, 0.0)));
            rows.Add(Row("Megapixels", pxA > 0 ? (pxA / 1e6).ToString("0.0", inv) : "?", pxB > 0 ? (pxB / 1e6).ToString("0.0", inv) : "?", Higher(pxA, pxB, 0.0)));
            if (cat == FileCategory.Image)
                rows.Add(Row("Bytes per pixel", pxA > 0 ? (a.Size / (double)pxA).ToString("0.00", inv) : "?", pxB > 0 ? (b.Size / (double)pxB).ToString("0.00", inv) : "?", BetterSide.Unknown,
                    "Higher means less compression, or a bloated re-save: not conclusive."));
        }
        if (cat is FileCategory.Video or FileCategory.Audio)
        {
            long da = a.Meta?.DurationMs ?? 0, db = b.Meta?.DurationMs ?? 0;
            rows.Add(Row("Duration", Dur(da), Dur(db), Higher(da, db, 0.01), da > 0 && db > 0 && Math.Abs(da - db) / (double)Math.Max(da, db) > 0.01 ? "A shorter copy may be a cut or truncated version." : null));
            int ka = Kb(a), kb = Kb(b);
            string ca = Codec(a), cb = Codec(b);
            bool lossA = Lossless(ca), lossB = Lossless(cb);
            BetterSide br = lossA != lossB && cat == FileCategory.Audio ? (lossA ? BetterSide.A : BetterSide.B) : Higher(ka, kb, 0.03);
            rows.Add(Row("Bitrate", ka > 0 ? ka + " kbps" : lossA ? "lossless" : "?", kb > 0 ? kb + " kbps" : lossB ? "lossless" : "?", br,
                ca != cb && ca.Length > 0 && cb.Length > 0 ? "Different codecs: bitrates are not directly comparable." : null));
            rows.Add(Row("Codec", ca.Length > 0 ? ca : "?", cb.Length > 0 ? cb : "?", Eq(ca, cb)));
            if (cat == FileCategory.Video)
            {
                double fa = Num(Fps().Match(a.Meta?.Info ?? "")), fb = Num(Fps().Match(b.Meta?.Info ?? ""));
                if (fa > 0 || fb > 0) rows.Add(Row("Frame rate", fa > 0 ? fa.ToString("0.##", inv) + " fps" : "?", fb > 0 ? fb.ToString("0.##", inv) + " fps" : "?", Higher(fa, fb, 0.02)));
            }
            else
            {
                string ta = a.Meta?.Info ?? "", tb = b.Meta?.Info ?? "";
                rows.Add(Row("Tags", ta.Length > 0 ? ta : "none", tb.Length > 0 ? tb : "none", ta.Length == tb.Length && ta == tb ? BetterSide.Same : ta.Length > 0 && tb.Length == 0 ? BetterSide.A : tb.Length > 0 && ta.Length == 0 ? BetterSide.B : BetterSide.Unknown));
            }
        }
        if (cat == FileCategory.Document)
        {
            long wa = Words(a), wb = Words(b); int pa = Pg(a), pb = Pg(b);
            if (wa > 0 || wb > 0) rows.Add(Row("Words", wa > 0 ? wa.ToString("N0", inv) : "?", wb > 0 ? wb.ToString("N0", inv) : "?", Higher(wa, wb, 0.01), "More text usually means the more complete edition."));
            if (pa > 0 || pb > 0) rows.Add(Row("Pages", pa > 0 ? pa.ToString(inv) : "?", pb > 0 ? pb.ToString(inv) : "?", Higher(pa, pb, 0)));
        }
        rows.Add(Row("Modified", Date(a.ModifiedUtc), Date(b.ModifiedUtc), a.ModifiedUtc == b.ModifiedUtc ? BetterSide.Same : BetterSide.Unknown,
            a.ModifiedUtc == b.ModifiedUtc ? null : "Copying a file can change dates; neither is automatically the original."));
        rows.Add(Row("Created", Date(a.CreatedUtc), Date(b.CreatedUtc), a.CreatedUtc == b.CreatedUtc ? BetterSide.Same : BetterSide.Unknown));
        return rows;
    }

    static MediaInfoRow Row(string p, string a, string b, BetterSide s, string? note = null) => new(p, a, b, s, note);
    static BetterSide Eq(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase) ? BetterSide.Same : BetterSide.Unknown;

    /// <summary>Higher wins; values within <paramref name="tol"/> (relative) are the same; a missing value (0) is Unknown.</summary>
    static BetterSide Higher(double a, double b, double tol)
    {
        if (a <= 0 || b <= 0) return a <= 0 && b <= 0 ? BetterSide.Unknown : BetterSide.Unknown;
        if (Math.Abs(a - b) <= tol * Math.Max(a, b) || a == b) return BetterSide.Same;
        return a > b ? BetterSide.A : BetterSide.B;
    }

    static string Dims(FileRecord f) => f.Meta?.Width is > 0 && f.Meta.Height is > 0 ? $"{f.Meta.Width}x{f.Meta.Height}" : "?";
    static string Bytes(long n) => ImageComparer.Bytes(n);
    static string Dur(long ms) => ms <= 0 ? "?" : TimeSpan.FromMilliseconds(ms).ToString(ms >= 3600_000 ? @"h\:mm\:ss" : @"m\:ss");
    static string Date(DateTime utc) => utc == default ? "?" : utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    static double Num(Match m) => m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;
    static int Kb(FileRecord f) => Kbps().Match(f.Meta?.Info ?? "") is { Success: true } m ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)
        : Kbps().Match(f.Meta?.Format ?? "") is { Success: true } m2 ? int.Parse(m2.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
    static string Codec(FileRecord f) => (f.Meta?.Format ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.ToLowerInvariant() ?? "";
    static bool Lossless(string c) => c is "flac" or "alac" or "ape" or "wavpack" or "wav" or "aiff" || c.StartsWith("pcm", StringComparison.Ordinal);
    static long Words(FileRecord f) => Words().Match(f.Meta?.Info ?? "") is { Success: true } m && long.TryParse(m.Groups[1].Value.Replace(",", "").Replace(".", ""), out var v) ? v : 0;
    static int Pg(FileRecord f) => Pages().Match(f.Meta?.Info ?? "") is { Success: true } m ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
}
