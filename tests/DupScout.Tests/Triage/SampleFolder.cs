using DupScout.Core.Infrastructure;
using DupScout.Core.Storage;
using DupScout.Core.Triage;
using DupScout.Tests.Documents;

namespace DupScout.Tests.Triage;

/// <summary>
/// Not a check: builds the folder used to try "Sort files" in the real application. Runs only when DUPSCOUT_SAMPLES names a folder; with DUPSCOUT_DATA also
/// set, three destinations are saved there. Pictures, video and audio are added with ffmpeg by the caller.
/// </summary>
public class SampleFolder
{
    [SkippableFact]
    public void Build_when_asked()
    {
        var root = Environment.GetEnvironmentVariable("DUPSCOUT_SAMPLES");
        Skip.If(string.IsNullOrWhiteSpace(root), "set DUPSCOUT_SAMPLES to build the sample folder");
        var source = Path.Combine(root!, "source");
        Directory.CreateDirectory(source);
        string F(string name) => Path.Combine(source, name);

        DocGen.Pdf(F("report.pdf"), TextGen.Paragraphs(1, 1500));
        DocGen.Pdf(F("short.pdf"), TextGen.Paragraphs(2, 60));
        OfficeFixtures.Docx(F("minutes.docx"));
        OfficeFixtures.Xlsx(F("figures.xlsx"));
        OfficeFixtures.Pptx(F("deck.pptx"));
        File.WriteAllText(F("notes.txt"), "Notes\r\nUnicode: café, Ünïcødé, 写真\r\n" + string.Join("\r\n", TextGen.Paragraphs(3, 300)));
        File.WriteAllText(F("utf16.log"), "UTF-16 log line one\r\nline two", System.Text.Encoding.Unicode);
        File.WriteAllText(F("table.csv"), "a,b,c\r\n1,2,3\r\n");
        File.WriteAllBytes(F("legacy.doc"), new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0, 0, 0, 0 });
        File.WriteAllBytes(F("unknown.zzz"), Enumerable.Range(0, 4000).Select(i => (byte)(i * 31 % 256)).ToArray());
        File.WriteAllText(F("broken.pdf"), "%PDF-1.7 this is not really a pdf");
        File.WriteAllText(F("broken.docx"), "not a zip");
        File.WriteAllText(F("broken.jpg"), "not a picture");
        File.WriteAllText(F("broken.mp4"), "not a video");
        File.Delete(F("bundle.zip"));
        using (var z = System.IO.Compression.ZipFile.Open(F("bundle.zip"), System.IO.Compression.ZipArchiveMode.Create))
            foreach (var n in new[] { "a.txt", "folder/b.txt" }) { using var w = new StreamWriter(z.CreateEntry(n).Open()); w.Write("hello"); }

        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DUPSCOUT_DATA")))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(AppPaths.DbPath)!);
            var config = new TriageConfig();
            foreach (var name in new[] { "Keep", "Archive", "Review later" })
                config.Destinations.Add(new TriageDestination { Name = name, Folder = Path.Combine(root!, "sorted", name), Key = Bindings.NextFreeKey(config) });
            config.Destinations[1].Color = "#16A34A"; config.Destinations[2].Color = "#D97706"; config.Destinations[2].Mouse = "XButton2";
            new TriageStore(new Database(AppPaths.DbPath)).SaveConfig(config);
        }
    }
}
