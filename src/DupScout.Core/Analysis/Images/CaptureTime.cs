using System.Collections.Concurrent;
using System.Globalization;
using DupScout.Core.Compare;

namespace DupScout.Core.Analysis.Images;

/// <summary>
/// "When was it taken": EXIF DateTimeOriginal with SubSecTimeOriginal. Two pictures that look alike but were taken at different moments are DIFFERENT photographs (burst frames, a person who moved),
/// however well they line up, so a duplicate verdict is withdrawn (they stay listed as look-alikes for review). A copy, a resize or an edit of one photograph keeps the capture time of the original,
/// so real duplicates are untouched. When either picture has no capture time, nothing is decided from time.
/// </summary>
public static class CaptureTime
{
    private static readonly ConcurrentDictionary<string, (DateTime Time, bool Sub)?> Cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Capture time and whether it has sub-second precision; null when unknown. Not cached across runs (files change).</summary>
    public static (DateTime Time, bool Sub)? Read(string path)
    {
        try { return Parse(JpegReader.Read(path).Exif); } catch { return null; }
    }

    public static (DateTime Time, bool Sub)? Parse(ExifData e)
    {
        if (e.Original is not { Length: >= 19 } o) return null;
        if (!DateTime.TryParseExact(o[..19], "yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) || t.Year < 1990) return null;
        bool sub = false;
        if (e.SubSec is { Length: >= 3 } ss && ss.All(char.IsDigit) && ss.Any(c => c != '0')) { var frac = double.Parse("0." + ss, CultureInfo.InvariantCulture); t = t.AddSeconds(frac); sub = true; }
        return (t, sub);
    }

    /// <summary>True when both capture times are known and clearly different (at least 1 s, or 20 ms when both have sub-second precision). Never true when either is unknown.</summary>
    public static bool DifferentMoments(string pathA, string pathB, out string why)
    {
        why = "";
        var a = Cache.GetOrAdd(pathA, p => Read(p)); var b = Cache.GetOrAdd(pathB, p => Read(p));
        if (a is not { } x || b is not { } y) return false;
        bool both = x.Sub && y.Sub;
        double d = Math.Abs((both ? x.Time : TruncateSeconds(x.Time)).Subtract(both ? y.Time : TruncateSeconds(y.Time)).TotalSeconds);
        if (d < (both ? 0.02 : 1.0)) return false;
        why = $"taken at different times (EXIF {x.Time:HH:mm:ss.fff} and {y.Time:HH:mm:ss.fff}{(x.Time.Date != y.Time.Date ? ", " + x.Time.Date.ToString("d MMM yyyy", CultureInfo.InvariantCulture) + " / " + y.Time.Date.ToString("d MMM yyyy", CultureInfo.InvariantCulture) : "")}): different photographs";
        return true;
    }
    static DateTime TruncateSeconds(DateTime t) => new(t.Ticks - t.Ticks % TimeSpan.TicksPerSecond);

    /// <summary>Phones name burst frames "..._BURST001", "00001IMG_00001_BURST20190101..."; two different names that both say BURST are different frames of a burst, i.e. different photographs.</summary>
    public static bool DifferentBurstFrames(string pathA, string pathB, out string why)
    {
        why = ""; var a = Path.GetFileNameWithoutExtension(pathA); var b = Path.GetFileNameWithoutExtension(pathB);
        if (!a.Contains("burst", StringComparison.OrdinalIgnoreCase) || !b.Contains("burst", StringComparison.OrdinalIgnoreCase) || string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return false;
        // the names must differ only in digits (frame number, time stamp): a copy called "IMG_BURST001 - Copy" or "..._resized" is a copy, not another frame
        if (!string.Equals(System.Text.RegularExpressions.Regex.Replace(a, @"\d+", ""), System.Text.RegularExpressions.Regex.Replace(b, @"\d+", ""), StringComparison.OrdinalIgnoreCase)) return false;
        why = $"both are frames of a camera burst (\"{a}\" and \"{b}\"): different photographs"; return true;
    }

    /// <summary>Forgets cached capture times (a new scan).</summary>
    public static void Reset() => Cache.Clear();
}
