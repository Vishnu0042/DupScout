using System.Globalization;

namespace DupScout.Accuracy;

/// <summary>Shared helpers for reference excerpts (created at plan time, idempotent, budget-checked).</summary>
public static class RefExcerpt
{
    public static string PathFor(GenContext ctx, string category, string id, string ext, string key = "") =>
        Path.Combine(ctx.Root.Generated, category, id + (key.Length > 0 ? "-" + DataRoot.Seed(key).ToString("x8") : "") + ext);   // key (source + position) keeps stale excerpts from being mistaken for new ones when ids shift

    /// <summary>Creates the excerpt when missing. Returns false (with a shortfall note) when it cannot be produced.</summary>
    public static bool Ensure(GenContext ctx, string path, Func<string, bool> make, string label)
    {
        if (File.Exists(path) && new FileInfo(path).Length > 0) return true;
        var tmp = ctx.TempFile(System.IO.Path.GetExtension(path));
        try
        {
            if (!make(tmp) || !File.Exists(tmp) || new FileInfo(tmp).Length == 0) throw new InvalidOperationException("no output");
            if (!ctx.Budget.TryReserve(new FileInfo(tmp).Length)) { File.Delete(tmp); ctx.Shortfalls.Add(label + ": reference excerpt skipped (budget)"); return false; }
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            File.Move(tmp, path, true);
            return true;
        }
        catch (Exception e)
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            ctx.Shortfalls.Add($"{label}: reference excerpt failed: {e.Message}");
            return false;
        }
    }

    public static string Inv(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);
}

public static class VideoGen
{
    public const double SegmentSeconds = 60;
    public const int MaxRefs = 14;
    static readonly string[] Exts = { ".mp4", ".mkv", ".webm", ".avi", ".mov", ".m4v", ".mpg", ".mpeg", ".wmv", ".flv", ".ogv", ".ts" };

    /// <summary>Re-encodes a segment of the source to the common reference form: H.264 (veryfast, crf 27, max 720p) + AAC 96k, mp4.</summary>
    static Func<string, bool> Excerpt(GenContext ctx, string src, double start, double len) => dest =>
    {
        ctx.Tools.RunFfmpeg("-ss", RefExcerpt.Inv(start), "-t", RefExcerpt.Inv(len), "-i", src,
            "-vf", "scale=-2:'min(480,trunc(ih/2)*2)'", "-c:v", "libx264", "-preset", "veryfast", "-crf", "27", "-pix_fmt", "yuv420p",
            "-c:a", "aac", "-b:a", "96k", "-movflags", "+faststart", dest);
        return true;
    };

    public static CategoryPlan Plan(GenContext ctx, SourceCatalog cat)
    {
        var plan = new CategoryPlan { Category = "videos" };
        if (ctx.Tools.Ffmpeg == null) { ctx.Shortfalls.Add("videos: ffmpeg not found, no video dataset"); return plan; }
        int n = 0;
        // The Blender films ship the same movie in several encodings per folder; those are true duplicates of each other, so only the
        // longest file of each folder is used (otherwise ground truth would call a re-encoded sibling a negative).
        var vids = cat.Of("videos").Where(f => Exts.Contains(f.Ext)).ToList();
        var chosenVids = new List<SourceFile>();
        foreach (var g in vids.GroupBy(f => f.Rel.Contains("/blender-open-movies/") ? Path.GetDirectoryName(f.Path)! : f.Path))
            chosenVids.Add(g.OrderByDescending(f => ctx.Tools.ProbeDuration(f.Path) ?? 0).ThenByDescending(f => f.Size).First());
        foreach (var src in chosenVids.OrderBy(f => DataRoot.Seed(f.Rel + ctx.Seed)))   // seeded order: the reference cap below then spreads over datasets
        {
            double dur = ctx.Tools.ProbeDuration(src.Path) ?? 0;
            if (dur < 15) { ctx.Shortfalls.Add($"videos: {src.Rel} skipped (duration {dur:F0}s)"); continue; }
            double len = Math.Min(SegmentSeconds, Math.Floor(dur * 0.9));
            int slots = (int)Math.Min(4, Math.Floor(dur / (len + 10)));
            slots = Math.Max(1, slots);
            double step = slots > 1 ? (dur - len) / (slots - 1) : 0;
            double first = slots > 1 ? 0 : Math.Max(0, (dur - len) / 2);
            int refSlots = n >= MaxRefs ? 0 : slots >= 3 ? 2 : 1;   // past the cap a source only contributes one extra negative excerpt
            if (refSlots == 0) slots = 1;
            string film = src.Rel;
            for (int sl = 0; sl < slots; sl++)
            {
                double start = Math.Round(first + sl * step);
                string tag = $"{src.Name}@{start:0}s";
                if (sl < refSlots)
                {
                    n++;
                    string id = $"vid-{n:00}";
                    string refPath = RefExcerpt.PathFor(ctx, "videos", id, ".mp4", tag);
                    if (!RefExcerpt.Ensure(ctx, refPath, Excerpt(ctx, src.Path, start, len), $"videos/{id}")) { n--; continue; }
                    var rp = new RefPlan { Id = id, Category = "videos", ReferencePath = refPath, Subject = film };
                    AddVariants(ctx, rp, refPath);
                    plan.Refs.Add(rp);
                }
                else
                {
                    plan.Extras.Add(new ExtraNeg { Key = tag, Ext = ".mp4", Subject = film, Kind = NegKind.SameSubject, Make = Excerpt(ctx, src.Path, start, len) });
                }
            }
        }
        return plan;
    }

    static void AddVariants(GenContext ctx, RefPlan rp, string refPath)
    {
        var t = ctx.Tools;
        double dur = t.ProbeDuration(refPath) ?? SegmentSeconds;
        int height = 480;
        const string F = Support.Fully, B = Support.BestEffort, X = Support.ExpectedMiss;
        void Add(string name, string ext, string sup, string min, string prm, params string[] ffArgs) =>
            rp.Variants.Add(new VariantSpec { Transform = name, Ext = ext, Support = sup, MinClass = min, Params = prm, Make = d => { var a = new List<string>(ffArgs); a.Add(d); t.RunFfmpeg(a.ToArray()); return true; } });
        string[] V264(string crf) => new[] { "-c:v", "libx264", "-preset", "veryfast", "-crf", crf, "-pix_fmt", "yuv420p" };

        rp.Variants.Add(new VariantSpec { Transform = "exact-copy", Ext = ".mp4", Support = F, MinClass = "1", Params = "byte copy", Make = d => { File.Copy(refPath, d, true); return true; } });
        rp.Variants.Add(new VariantSpec { Transform = "renamed-copy", Ext = ".mp4", Support = F, MinClass = "1", Params = "byte copy, different name", Make = d => { File.Copy(refPath, d, true); return true; } });

        // re-encodes
        Add("x264-crf18", ".mp4", F, "2", "libx264 veryfast crf 18, audio copied", Concat("-i", refPath, V264("18"), "-c:a", "copy"));
        Add("x264-crf28", ".mp4", F, "2", "libx264 veryfast crf 28, audio copied", Concat("-i", refPath, V264("28"), "-c:a", "copy"));
        if (t.Has("libx265")) Add("x265-crf26", ".mp4", B, "3", "libx265 ultrafast crf 26, hvc1", Concat("-i", refPath, "-c:v", "libx265", "-preset", "ultrafast", "-crf", "26", "-x265-params", "log-level=error", "-tag:v", "hvc1", "-pix_fmt", "yuv420p", "-c:a", "copy"));
        if (t.Has("libvpx-vp9")) Add("vp9-webm", ".webm", B, "3", "libvpx-vp9 crf 36 realtime, opus 64k", Concat("-i", refPath, "-c:v", "libvpx-vp9", "-crf", "36", "-b:v", "0", "-deadline", "realtime", "-cpu-used", "8", "-c:a", "libopus", "-b:a", "64k"));
        if (t.Has("mpeg4") && t.Has("libmp3lame")) Add("mpeg4-avi", ".avi", B, "3", "mpeg4 q5 + mp3 128k in AVI", Concat("-i", refPath, "-c:v", "mpeg4", "-q:v", "5", "-c:a", "libmp3lame", "-b:a", "128k"));

        // resolution and bitrate
        Add("res-240p", ".mp4", B, "3", "scaled to 240p, x264 crf 27", Concat("-i", refPath, "-vf", "scale=-2:240", V264("27"), "-c:a", "copy"));
        Add("res-360p", ".mp4", B, "3", "scaled to 360p, x264 crf 27", Concat("-i", refPath, "-vf", "scale=-2:360", V264("27"), "-c:a", "copy"));
        Add("bitrate-1000k", ".mp4", B, "3", "x264 1000 kbit/s", Concat("-i", refPath, "-c:v", "libx264", "-preset", "veryfast", "-b:v", "1000k", "-maxrate", "1000k", "-bufsize", "2000k", "-pix_fmt", "yuv420p", "-c:a", "copy"));
        Add("bitrate-300k", ".mp4", B, "3", "x264 300 kbit/s", Concat("-i", refPath, "-c:v", "libx264", "-preset", "veryfast", "-b:v", "300k", "-maxrate", "300k", "-bufsize", "600k", "-pix_fmt", "yuv420p", "-c:a", "copy"));

        // container swaps (stream copy)
        Add("container-mkv", ".mkv", F, "2", "remux to Matroska (stream copy)", Concat("-i", refPath, "-c", "copy"));
        Add("container-mov", ".mov", F, "2", "remux to QuickTime (stream copy)", Concat("-i", refPath, "-c", "copy"));
        Add("container-avi", ".avi", B, "2", "remux to AVI (stream copy)", Concat("-i", refPath, "-c", "copy"));

        // trims (re-encoded so cuts are frame accurate)
        foreach (var pct in new[] { 5, 10, 20 })
            Add($"trim-start-{pct}pct", ".mp4", B, "4", $"first {pct}% removed ({dur * pct / 100:F1}s), x264 crf 27", Concat("-ss", RefExcerpt.Inv(dur * pct / 100), "-i", refPath, V264("27"), "-c:a", "aac", "-b:a", "96k"));
        Add("trim-end-10pct", ".mp4", B, "4", "last 10% removed, x264 crf 27", Concat("-t", RefExcerpt.Inv(dur * 0.9), "-i", refPath, V264("27"), "-c:a", "aac", "-b:a", "96k"));

        // metadata / audio
        Add("metadata-only", ".mp4", F, "2", "metadata rewritten, streams copied", Concat("-i", refPath, "-c", "copy", "-map_metadata", "-1", "-metadata", "title=Edited copy", "-metadata", "comment=accuracy-harness"));
        Add("audio-removed", ".mp4", B, "3", "audio stream dropped, video copied", Concat("-i", refPath, "-an", "-c:v", "copy"));
    }

    internal static string[] Concat(params object[] parts)
    {
        var l = new List<string>();
        foreach (var p in parts) { if (p is string s) l.Add(s); else if (p is string[] a) l.AddRange(a); }
        return l.ToArray();
    }
}

public static class AudioGen
{
    static readonly string[] Exts = { ".mp3", ".wav", ".flac", ".ogg", ".m4a", ".aac", ".opus", ".wma", ".oga", ".aiff" };
    public const double ExcerptSeconds = 30;
    public const int MaxRefs = 24, MaxExtras = 24;

    static Func<string, bool> Excerpt(GenContext ctx, string src, double start, double len, string[] codec) => dest =>
    {
        var a = new List<string> { "-ss", RefExcerpt.Inv(start), "-t", RefExcerpt.Inv(len), "-i", src, "-vn" };
        a.AddRange(codec); a.Add(dest);
        ctx.Tools.RunFfmpeg(a.ToArray());
        return true;
    };

    public static CategoryPlan Plan(GenContext ctx, SourceCatalog cat)
    {
        var plan = new CategoryPlan { Category = "audio" };
        if (ctx.Tools.Ffmpeg == null) { ctx.Shortfalls.Add("audio: ffmpeg not found, no audio dataset"); return plan; }
        int n = 0;
        // references: round-robin over albums / books (so same-album tracks become hard negatives), capped for the disk budget;
        // the remaining tracks become extra negatives
        var allAudio = cat.Of("audio").Where(f => Exts.Contains(f.Ext)).OrderBy(f => f.Rel, StringComparer.Ordinal).ToList();
        var groups = allAudio.GroupBy(f => f.Set ?? f.Rel).OrderBy(g => DataRoot.Seed(g.Key + ctx.Seed)).Select(g => g.ToList()).ToList();
        var chosen = new List<SourceFile>();
        for (int round = 0; chosen.Count < MaxRefs; round++)
        {
            bool any = false;
            foreach (var g in groups) if (round < g.Count && chosen.Count < MaxRefs) { chosen.Add(g[round]); any = true; }
            if (!any) break;
        }
        var chosenSet = chosen.ToHashSet();
        int extraCount = 0;
        foreach (var o in allAudio.Where(a => !chosenSet.Contains(a)).OrderBy(a => DataRoot.Seed(a.Rel + ctx.Seed)).Take(MaxExtras))
        {
            double od = ctx.Tools.ProbeDuration(o.Path) ?? 0;
            if (od < 12) continue;
            double ol = Math.Min(ExcerptSeconds, Math.Floor(od * 0.9)); double os = od > ol + 20 ? Math.Round(od * 0.3) : 0;
            plan.Extras.Add(new ExtraNeg { Key = o.Rel + "@x", Ext = ".mp3", Subject = o.Set ?? o.Rel, Kind = o.Set != null ? NegKind.SameSubject : NegKind.Unrelated, Make = Excerpt(ctx, o.Path, os, ol, new[] { "-ac", "2", "-ar", "44100", "-c:a", "libmp3lame", "-b:a", "192k" }) });
            extraCount++;
        }
        foreach (var src in chosen.OrderBy(f => f.Rel, StringComparer.Ordinal))
        {
            double dur = ctx.Tools.ProbeDuration(src.Path) ?? 0;
            if (dur < 12) { ctx.Shortfalls.Add($"audio: {src.Rel} skipped (duration {dur:F0}s)"); continue; }
            double len = Math.Min(ExcerptSeconds, Math.Floor(dur * 0.9));
            double start = dur > len + 20 ? Math.Round(dur * 0.2) : 0;
            if (start + len > dur) start = Math.Max(0, Math.Floor(dur - len));
            n++;
            string id = $"aud-{n:00}";
            string refPath = RefExcerpt.PathFor(ctx, "audio", id, ".wav", src.Rel + "@" + start);
            string subject = src.Set ?? src.Rel;   // other excerpts of the same recording are hard negatives
            if (!RefExcerpt.Ensure(ctx, refPath, Excerpt(ctx, src.Path, start, len, new[] { "-ac", "2", "-ar", "44100", "-c:a", "pcm_s16le" }), $"audio/{id}")) { n--; continue; }
            var rp = new RefPlan { Id = id, Category = "audio", ReferencePath = refPath, Subject = subject };
            AddVariants(ctx, rp, refPath);
            plan.Refs.Add(rp);
            // a different part of the same recording (same artist / speaker / mix) as a hard negative
            if (dur >= 2 * len + 40)
            {
                double s2 = start > dur / 2 ? Math.Round(dur * 0.05) : Math.Round(dur * 0.6);
                if (s2 + len <= dur && Math.Abs(s2 - start) >= len + 5)
                    plan.Extras.Add(new ExtraNeg { Key = src.Rel + "@" + s2, Ext = ".mp3", Subject = subject, Kind = NegKind.SameSubject, Make = Excerpt(ctx, src.Path, s2, len, new[] { "-ac", "2", "-ar", "44100", "-c:a", "libmp3lame", "-b:a", "192k" }) });
            }
        }
        return plan;
    }

    static void AddVariants(GenContext ctx, RefPlan rp, string refPath)
    {
        var t = ctx.Tools; const string F = Support.Fully, B = Support.BestEffort;
        double dur = t.ProbeDuration(refPath) ?? ExcerptSeconds;
        void Add(string name, string ext, string sup, string min, string prm, params string[] ff) =>
            rp.Variants.Add(new VariantSpec { Transform = name, Ext = ext, Support = sup, MinClass = min, Params = prm, Make = d => { var a = new List<string> { "-i", refPath }; a.AddRange(ff); a.Add(d); t.RunFfmpeg(a.ToArray()); return true; } });
        void Copy(string name) => rp.Variants.Add(new VariantSpec { Transform = name, Ext = ".wav", Support = F, MinClass = "1", Params = "byte copy", Make = d => { File.Copy(refPath, d, true); return true; } });
        Copy("exact-copy"); Copy("renamed-copy");

        Add("flac", ".flac", F, "2", "lossless FLAC", "-c:a", "flac");
        Add("mp3-128", ".mp3", F, "2", "libmp3lame CBR 128k", "-c:a", "libmp3lame", "-b:a", "128k");
        Add("mp3-192", ".mp3", F, "2", "libmp3lame CBR 192k", "-c:a", "libmp3lame", "-b:a", "192k");
        Add("mp3-320", ".mp3", F, "2", "libmp3lame CBR 320k", "-c:a", "libmp3lame", "-b:a", "320k");
        Add("aac-m4a-128", ".m4a", F, "2", "AAC 128k in M4A", "-c:a", "aac", "-b:a", "128k");
        Add("aac-m4a-64", ".m4a", B, "3", "AAC 64k in M4A", "-c:a", "aac", "-b:a", "64k");
        if (t.Has("libvorbis")) Add("ogg-q3", ".ogg", F, "2", "Vorbis quality 3", "-c:a", "libvorbis", "-q:a", "3");
        Add("sr-22050", ".flac", F, "2", "resampled to 22.05 kHz", "-ar", "22050", "-c:a", "flac");
        Add("sr-48000", ".flac", F, "2", "resampled to 48 kHz", "-ar", "48000", "-c:a", "flac");
        Add("volume+6db", ".flac", F, "2", "gain +6 dB with limiter", "-af", "volume=6dB,alimiter=limit=0.98", "-c:a", "flac");
        Add("volume-6db", ".flac", F, "2", "gain -6 dB", "-af", "volume=-6dB", "-c:a", "flac");
        Add("mono-downmix", ".flac", F, "3", "downmixed to mono", "-ac", "1", "-c:a", "flac");
        foreach (var s in new[] { 2, 5 })
        {
            Add($"trim-start-{s}s", ".flac", F, "3", $"first {s}s removed", "-ss", s.ToString(), "-c:a", "flac");
            Add($"trim-end-{s}s", ".flac", F, "3", $"last {s}s removed", "-t", RefExcerpt.Inv(Math.Max(1, dur - s)), "-c:a", "flac");
        }
        Add("trim-start-20pct", ".flac", B, "4", "first 20% removed", "-ss", RefExcerpt.Inv(dur * 0.2), "-c:a", "flac");
        Add("trim-end-20pct", ".flac", B, "4", "last 20% removed", "-t", RefExcerpt.Inv(dur * 0.8), "-c:a", "flac");
        Add("mp3-128-mono-trim", ".mp3", B, "3", "mono, first 2s removed, MP3 128k", "-ss", "2", "-ac", "1", "-c:a", "libmp3lame", "-b:a", "128k");
    }
}
