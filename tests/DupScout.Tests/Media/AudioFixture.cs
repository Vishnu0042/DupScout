using System.Collections.Concurrent;

namespace DupScout.Tests.Media;

/// <summary>Synthetic songs plus transcoded / gain-changed / re-tagged / trimmed variants, generated once per test class.</summary>
public sealed class AudioFixture : IDisposable
{
    public string Dir { get; } = MediaEnv.NewTempDir("aud");
    public const int Songs = 12, Seconds = 30;
    public ConcurrentDictionary<string, string> Files { get; } = new();

    public AudioFixture()
    {
        if (!MediaEnv.ToolsPresent) return;
        Parallel.For(0, Songs, new ParallelOptions { MaxDegreeOfParallelism = 4 }, s =>
        {
            string wav = Path.Combine(Dir, $"song{s}.wav");
            Synth.WriteWav(wav, Synth.Song(s + 1, Seconds));
            Files[$"{s}|wav"] = wav;
            if (s >= 3) return;   // variants only for the first three songs
            Variant(s, "mp3", wav, ".mp3", "-c:a", "libmp3lame", "-b:a", "128k", "-metadata", $"title=Song {s}", "-metadata", "artist=Tester");
            Variant(s, "mp3lo", wav, ".mp3", "-c:a", "libmp3lame", "-b:a", "64k");
            Variant(s, "flac", wav, ".flac", "-c:a", "flac");
            Variant(s, "ogg", wav, ".ogg", "-c:a", "libvorbis", "-q:a", "3");
            Variant(s, "aac", wav, ".m4a", "-c:a", "aac", "-b:a", "128k");
            Variant(s, "quiet", wav, ".wav", "-af", "volume=-9dB");
            Variant(s, "loud_mp3", wav, ".mp3", "-af", "volume=6dB,alimiter=limit=0.95", "-c:a", "libmp3lame", "-b:a", "192k");
            Variant(s, "first15", wav, ".wav", "-t", "15");
            Variant(s, "from6", wav, ".wav", "-ss", "6");
            // same MP3 stream, different tags: bytes differ, decoded audio identical
            string retag = Path.Combine(Dir, $"song{s}_retag.mp3");
            MediaEnv.Ffmpeg("-i", Files[$"{s}|mp3"], "-c:a", "copy", "-map_metadata", "-1", "-metadata", "title=Other name", "-metadata", "artist=Someone else", "-metadata", "album=Elsewhere", retag);
            Files[$"{s}|retag"] = retag;
        });
    }

    private void Variant(int s, string name, string src, string ext, params string[] args)
    {
        string path = Path.Combine(Dir, $"song{s}_{name}{ext}");
        MediaEnv.Ffmpeg(new[] { "-i", src }.Concat(args).Append(path).ToArray());
        Files[$"{s}|{name}"] = path;
    }

    public void Dispose() { try { Directory.Delete(Dir, true); } catch { } }
}
