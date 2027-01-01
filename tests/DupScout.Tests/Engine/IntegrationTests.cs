using System.IO.Compression;
using System.Diagnostics;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;
using DupScout.Tests.Images;

namespace DupScout.Tests.Engine;

/// <summary>End-to-end: real engine + every discovered analyzer over a mixed tree.</summary>
[Collection("EmbeddingConfig")]   // shares static EmbeddingConfig with the Gpu tests => never run concurrently
public class IntegrationTests
{
    public IntegrationTests() { DupScout.Core.Analysis.Embeddings.EmbeddingConfig.ModelPath = null; }

    private static string Docx(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var z = ZipFile.Open(path, ZipArchiveMode.Create);
        void Put(string n, string c) { using var w = new StreamWriter(z.CreateEntry(n).Open()); w.Write(c); }
        Put("[Content_Types].xml", "<?xml version=\"1.0\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"xml\" ContentType=\"application/xml\"/></Types>");
        Put("word/document.xml", "<?xml version=\"1.0\"?><w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body>"
            + string.Concat(text.Split('\n').Select(l => $"<w:p><w:r><w:t>{System.Security.SecurityElement.Escape(l)}</w:t></w:r></w:p>")) + "</w:body></w:document>");
        return path;
    }

    private static void Img(System.Windows.Media.Imaging.BitmapSource s, string path) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); ImageFactory.Save(s, path); }

    private static string Prose(int seed, int words)
    {
        var r = new Random(seed); var sb = new System.Text.StringBuilder();
        var vocab = Enumerable.Range(0, 3000).Select(i => "word" + ((i + seed * 977) * 2654435761L % 99991).ToString("x")).ToArray();
        for (int i = 0; i < words; i++) sb.Append(vocab[r.Next(vocab.Length)]).Append(i % 12 == 11 ? ".\n" : " ");
        return sb.ToString();
    }

    [Fact]
    public async Task Full_pipeline_finds_exact_image_document_archive_and_audio_groups()
    {
        using var e = new TestEnv(DupScout.Core.Analysis.AnalyzerRegistry.Discover());
        // images: original, resized, jpeg, rotated, crop, unrelated
        var orig = ImageFactory.Render(1, 800, 600);
        Img(orig, Path.Combine(e.Files, "photos", "orig.png"));
        Img(ImageFactory.Resize(orig, 400, 300), Path.Combine(e.Files, "web", "small.jpg"));
        Img(orig, Path.Combine(e.Files, "backup", "orig-copy.png"));          // exact copy of orig.png
        Img(ImageFactory.Rotate(orig, 90), Path.Combine(e.Files, "rot", "rot.png"));
        for (int i = 10; i < 20; i++) Img(ImageFactory.Render(i, 640, 480), Path.Combine(e.Files, "other", $"u{i}.jpg"));
        // documents: same text docx + txt, unrelated doc
        var text = Prose(5, 800);
        Docx(Path.Combine(e.Files, "docs", "report.docx"), text);
        e.Write("docs/report.txt", System.Text.Encoding.UTF8.GetBytes(text));
        e.Write("docs/unrelated.txt", System.Text.Encoding.UTF8.GetBytes(Prose(99, 800)));
        // archives: same files, two containers
        foreach (var (name, level) in new[] { ("a.zip", CompressionLevel.Fastest), ("b.zip", CompressionLevel.SmallestSize) })
        {
            using var z = ZipFile.Open(Path.Combine(e.Files, "arc-" + name), ZipArchiveMode.Create);
            for (int i = 0; i < 20; i++) { using var s = z.CreateEntry($"f{i}.bin", level).Open(); s.Write(TestEnv.Bytes(i, 3000)); }
        }
        var (summary, groups) = await e.Scan();

        string Names(DuplicateGroup g) => string.Join(",", g.Members.Select(m => m.File.Name).OrderBy(x => x));
        var images = groups.Where(g => g.Kind == GroupKind.SimilarImage).ToList();
        var imgGroup = Assert.Single(images);
        Assert.Contains("orig.png", Names(imgGroup)); Assert.Contains("small.jpg", Names(imgGroup)); Assert.Contains("rot.png", Names(imgGroup));
        Assert.Contains("orig-copy.png", Names(imgGroup));                                  // exact copy rides along
        Assert.Equal(4, imgGroup.Members.Count);
        Assert.DoesNotContain(imgGroup.Members, m => m.File.Name.StartsWith("u"));         // unrelated photos stay out
        Assert.Contains(groups, g => g.Kind == GroupKind.Exact && Names(g) == "orig-copy.png,orig.png");
        Assert.Single(imgGroup.Members, m => m.IsSuggestedKeeper);

        var doc = Assert.Single(groups, g => g.Kind == GroupKind.SimilarDocument);
        Assert.Equal("report.docx,report.txt", Names(doc));
        var arc = Assert.Single(groups, g => g.Kind == GroupKind.SimilarArchive);
        Assert.Equal("arc-a.zip,arc-b.zip", Names(arc));
        Assert.True(summary.ReclaimableBytes > 0);

        // second scan hits the feature cache and yields identical groups
        var (_, groups2) = await e.Scan();
        Assert.Equal(groups.Count, groups2.Count);
    }

    [SkippableFact]
    public async Task Audio_same_signal_in_wav_and_mp3_is_grouped_and_different_song_is_not()
    {
        var tools = new ToolLocator();
        Skip.IfNot(tools.HasFfmpeg, "ffmpeg not installed");
        using var e = new TestEnv(DupScout.Core.Analysis.AnalyzerRegistry.Discover());
        void Gen(string file, string expr, string codecArgs)
        {
            var psi = new ProcessStartInfo(tools.Ffmpeg!) { CreateNoWindow = true, UseShellExecute = false };
            foreach (var a in new[] { "-y", "-v", "error", "-f", "lavfi", "-i", $"aevalsrc={expr}:s=44100:d=20" }.Concat(codecArgs.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Append(Path.Combine(e.Files, file))) psi.ArgumentList.Add(a);
            Directory.CreateDirectory(e.Files);
            using var p = Process.Start(psi)!; p.WaitForExit(60_000);
        }
        var song = "sin(2*PI*(220+40*floor(t*2))*t)*0.4+sin(2*PI*(330+25*floor(t*3))*t)*0.3";
        Gen("song.wav", song, "-c:a pcm_s16le");
        Gen("song.mp3", song, "-b:a 128k");
        Gen("other.wav", "sin(2*PI*(500+70*floor(t*5))*t)*0.4+sin(2*PI*(910+13*floor(t*7))*t)*0.3", "-c:a pcm_s16le");
        var (_, groups) = await e.Scan();
        var g = Assert.Single(groups, x => x.Kind == GroupKind.SimilarAudio);
        Assert.Equal(new[] { "song.mp3", "song.wav" }, g.Members.Select(m => m.File.Name).OrderBy(x => x).ToArray());
    }
}
