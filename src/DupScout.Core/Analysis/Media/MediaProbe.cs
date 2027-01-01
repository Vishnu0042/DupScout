using System.Globalization;
using System.Text.Json;

namespace DupScout.Core.Analysis.Media;

public sealed record ProbeInfo(
    long DurationMs, string Codec, int Width, int Height, double Fps, int BitrateKbps, int SampleRate,
    string? Title, string? Artist, string? Album);

/// <summary>ffprobe wrapper: one JSON call, parsed leniently. Returns null when the file is not probe-able media.</summary>
public static class MediaProbe
{
    public static ProbeInfo? Probe(string? ffprobe, string path, bool wantVideo, SemaphoreSlim? gate, CancellationToken ct)
    {
        var args = new[] { "-v", "error", "-print_format", "json", "-show_format", "-show_streams", "-i", "file:" + path };
        var r = FfmpegRunner.Run(ffprobe, args, 512 * 1024, TimeSpan.FromSeconds(15), gate, ct);
        if (!r.Ok || r.Truncated || r.Stdout.Length == 0) return null;
        try { return Parse(r.Stdout, wantVideo); }
        catch (JsonException) { return null; }
    }

    internal static ProbeInfo? Parse(byte[] json, bool wantVideo)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        JsonElement? stream = null;
        if (root.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in streams.EnumerateArray())
            {
                var type = Str(s, "codec_type");
                if (type != (wantVideo ? "video" : "audio")) continue;
                if (wantVideo && s.TryGetProperty("disposition", out var d) && Int(d, "attached_pic") == 1) continue; // cover art
                stream = s; break;
            }
        }
        if (stream == null) return null;
        var st = stream.Value;
        root.TryGetProperty("format", out var fmt);

        double durSec = Dbl(fmt, "duration");
        if (durSec <= 0) durSec = Dbl(st, "duration");
        long br = (long)Dbl(st, "bit_rate");
        if (br <= 0) br = (long)Dbl(fmt, "bit_rate");
        double fps = Rate(Str(st, "avg_frame_rate"));
        if (fps <= 0) fps = Rate(Str(st, "r_frame_rate"));

        string? Tag(string key) => TagOf(fmt, key) ?? TagOf(st, key);
        return new ProbeInfo(
            durSec > 0 && durSec < 1e7 ? (long)(durSec * 1000) : 0,
            Str(st, "codec_name") ?? "?", Int(st, "width"), Int(st, "height"), fps,
            (int)(br / 1000), Int(st, "sample_rate"), Tag("title"), Tag("artist"), Tag("album"));
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static double Dbl(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number) return v.GetDouble();
        return v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0;
    }

    private static int Int(JsonElement e, string name) { var d = Dbl(e, name); return d is > 0 and < int.MaxValue ? (int)d : 0; }

    private static double Rate(string? s)
    {
        if (string.IsNullOrEmpty(s)) return 0;
        var parts = s.Split('/');
        if (parts.Length == 2 && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var n)
            && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d > 0) return n / d;
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;
    }

    private static string? TagOf(JsonElement e, string key)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty("tags", out var tags) || tags.ValueKind != JsonValueKind.Object) return null;
        foreach (var p in tags.EnumerateObject())
            if (string.Equals(p.Name, key, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String)
            {
                var v = p.Value.GetString()?.Trim();
                if (!string.IsNullOrEmpty(v)) return v;
            }
        return null;
    }
}
