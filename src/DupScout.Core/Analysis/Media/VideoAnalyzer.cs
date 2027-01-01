using System.Diagnostics;
using System.Globalization;
using DupScout.Core.Models;

namespace DupScout.Core.Analysis.Media;

/// <summary>
/// Near-duplicate video detection from a handful of sampled frames. Staged: ffprobe (metadata) then N independent
/// ffmpeg input-seeks (never a full decode). See <see cref="VideoMatcher"/> for matching.
/// </summary>
public sealed class VideoAnalyzer : IContentAnalyzer
{
    public const int MinUsableFrames = 4;
    public static readonly TimeSpan ExtractBudget = TimeSpan.FromSeconds(45);   // hung-process guard only; scaled by FfmpegRunner.TimeoutScale

    public string Kind => "video";
    public int Version => 1;
    public FileCategory Category => FileCategory.Video;
    public bool Supports(string ext) => FileTypes.Videos.Contains(ext);

    public FeatureResult? Extract(AnalysisInput input, CancellationToken ct) =>
        Extract(input, input.Tools.Ffmpeg, input.Tools.Ffprobe, ct);

    /// <summary>Extract with explicit tool paths (null => tools missing => returns null).</summary>
    public FeatureResult? Extract(AnalysisInput input, string? ffmpeg, string? ffprobe, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (ffmpeg == null || ffprobe == null) return null;
        var path = input.File.Path;
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length == 0) return null;
            var info = MediaProbe.Probe(ffprobe, path, wantVideo: true, input.ExternalProcessGate, ct);
            if (info == null || info.DurationMs <= 0 || info.Width <= 0 || info.Height <= 0) return null;

            var frames = SampleFrames(input, ffmpeg, path, info, ct);
            if (frames == null) return null;
            var feat = new VideoFeatures
            {
                DurationMs = (uint)Math.Min(info.DurationMs, uint.MaxValue),
                Width = (ushort)Math.Min(info.Width, ushort.MaxValue), Height = (ushort)Math.Min(info.Height, ushort.MaxValue),
                Frames = frames,
            };
            var info2 = string.Join(", ", new[]
            {
                info.BitrateKbps > 0 ? $"{info.BitrateKbps} kbps" : null,
                info.Fps > 0 ? $"{info.Fps.ToString("0.##", CultureInfo.InvariantCulture)} fps" : null,
            }.Where(s => s != null));
            var meta = new FileMeta(info.Width, info.Height, info.DurationMs, $"{info.Codec} {info.Width}x{info.Height}", info2.Length > 0 ? info2 : null);
            return new FeatureResult(feat.Encode(), meta);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            input.Log.Warn($"video extract failed for '{path}': {ex.Message}");
            return null;
        }
    }

    /// <summary>Sample count by duration: fewer frames for very short clips.</summary>
    public static int SampleCount(long durationMs) => durationMs < 2000 ? 6 : durationMs < 8000 ? 8 : 12;

    private static VideoFrame[]? SampleFrames(AnalysisInput input, string ffmpeg, string path, ProbeInfo info, CancellationToken ct)
    {
        int n = SampleCount(info.DurationMs);
        var frames = new VideoFrame[n];
        int got = 0;
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < n; i++)
        {
            var left = TimeSpan.FromTicks((long)(ExtractBudget.Ticks * Math.Max(1.0, FfmpegRunner.TimeoutScale))) - sw.Elapsed;
            if (left <= TimeSpan.Zero) break;
            double t = (i + 0.5) / n * info.DurationMs / 1000.0;
            var args = new[]
            {
                "-nostdin", "-v", "error", "-ss", t.ToString("0.###", CultureInfo.InvariantCulture), "-i", "file:" + path,
                "-an", "-sn", "-dn", "-frames:v", "1",
                "-vf", $"scale={FrameHasher.Size}:{FrameHasher.Size}:flags=area,format=gray",
                "-f", "rawvideo", "-pix_fmt", "gray", "pipe:1",
            };
            var r = FfmpegRunner.Run(ffmpeg, args, FrameHasher.Size * FrameHasher.Size, TimeSpan.FromSeconds(20),
                input.ExternalProcessGate, ct);
            if (!r.Started) return null;
            // Truncated is expected: ffmpeg may emit more than one raster before being stopped at the cap.
            if (r.Stdout.Length < FrameHasher.Size * FrameHasher.Size) continue;
            var f = FrameHasher.Hash(r.Stdout);
            frames[i] = f; got++;
        }
        if (got < n) input.Log.Warn($"video: read {got} of {n} frames (ffmpeg timed out, was starved of CPU, or failed): {path}");
        return got >= MinUsableFrames ? frames : null;
    }

    public IReadOnlyList<SimilarPair> Match(IReadOnlyList<FeatureItem> items, MatchContext ctx, CancellationToken ct) =>
        VideoMatcher.Match(items, ctx, ct);
}
