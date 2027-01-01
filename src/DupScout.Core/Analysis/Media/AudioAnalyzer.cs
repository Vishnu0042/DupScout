using System.IO.Hashing;
using System.Text;
using DupScout.Core.Models;

namespace DupScout.Core.Analysis.Media;

/// <summary>
/// Audio similarity via a Haitsma-Kalker style fingerprint of the first <see cref="WindowSeconds"/> seconds (one ffprobe +
/// one ffmpeg run per file). A second middle-of-track window was considered and rejected: it costs another process per
/// file, and offset voting in <see cref="AudioMatcher"/> already finds prefix cuts and shifted starts.
/// </summary>
public sealed class AudioAnalyzer : IContentAnalyzer
{
    public const int WindowSeconds = 60, MinValidFrames = 24;
    private const int PcmCapBytes = (WindowSeconds + 5) * AudioFingerprinter.SampleRate * 2;

    public string Kind => "audio";
    public int Version => 1;
    public FileCategory Category => FileCategory.Audio;
    public bool Supports(string ext) => FileTypes.Audio.Contains(ext);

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
            var info = MediaProbe.Probe(ffprobe, path, wantVideo: false, input.ExternalProcessGate, ct);
            if (info == null) return null;

            var args = new[]
            {
                "-nostdin", "-v", "error", "-i", "file:" + path, "-vn", "-sn", "-dn",
                "-t", WindowSeconds.ToString(), "-ac", "1", "-ar", AudioFingerprinter.SampleRate.ToString(), "-f", "s16le", "pipe:1",
            };
            var r = FfmpegRunner.Run(ffmpeg, args, PcmCapBytes, TimeSpan.FromSeconds(60), input.ExternalProcessGate, ct);
            if (!r.Started || r.TimedOut || r.Stdout.Length < 2 * AudioFingerprinter.FrameLen) return null;

            var pcm = new short[r.Stdout.Length / 2];
            Buffer.BlockCopy(r.Stdout, 0, pcm, 0, pcm.Length * 2);
            var (words, valid) = AudioFingerprinter.Compute(pcm);
            var feat = new AudioFeatures
            {
                DurationMs = (uint)Math.Min(Math.Max(info.DurationMs, pcm.Length * 1000L / AudioFingerprinter.SampleRate), uint.MaxValue),
                BitrateKbps = (ushort)Math.Clamp(info.BitrateKbps, 0, ushort.MaxValue),
                TagHash = TagHash(info), Codec = info.Codec, Words = words, Valid = valid,
            };
            if (feat.ValidCount < MinValidFrames) return null;   // silence / too short: nothing to fingerprint

            string? who = (info.Artist, info.Title) switch
            {
                (not null, not null) => $"{info.Artist} - {info.Title}",
                (null, not null) => info.Title, (not null, null) => info.Artist, _ => null,
            };
            var meta = new FileMeta(DurationMs: (long)feat.DurationMs,
                Format: info.BitrateKbps > 0 ? $"{info.Codec} {info.BitrateKbps} kbps" : info.Codec, Info: who);
            return new FeatureResult(feat.Encode(), meta);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            input.Log.Warn($"audio extract failed for '{path}': {ex.Message}");
            return null;
        }
    }

    /// <summary>Hash of artist|title|album (case-insensitive); 0 when the file has none of them.</summary>
    internal static uint TagHash(ProbeInfo i)
    {
        if (i.Title == null && i.Artist == null && i.Album == null) return 0;
        var h = XxHash32.HashToUInt32(Encoding.UTF8.GetBytes($"{i.Artist}|{i.Title}|{i.Album}".ToLowerInvariant()));
        return h == 0 ? 1 : h;
    }

    public IReadOnlyList<SimilarPair> Match(IReadOnlyList<FeatureItem> items, MatchContext ctx, CancellationToken ct) =>
        AudioMatcher.Match(items, ctx, ct);
}
