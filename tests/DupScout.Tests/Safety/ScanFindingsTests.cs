using System.Text.Json;
using DupScout.Core.Models;
using DupScout.Core.Quarantine;
using DupScout.Core.Scanning;
using DupScout.Tests.Engine;

namespace DupScout.Tests.Safety;

/// <summary>Regression tests for the 5.3.1 security review.</summary>
public class ScanFindingsTests
{
    private static string Manifest(string review, string original, string held, string? restored = null, string state = "Moved")
    {
        var dir = Path.Combine(review, "_manifests"); Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "op-1.json");
        File.WriteAllText(file, JsonSerializer.Serialize(new
        {
            Label = "x", State = "Completed", CreatedUtc = DateTime.UtcNow,
            Items = new[] { new { OriginalPath = original, QuarantinePath = held, Size = 1, State = state, RestoredPath = restored } },
        }));
        return file;
    }

    private static string Held(string review)
    {
        var held = Path.Combine(review, "20260101-000000", "ExactDuplicates", "0001_payload"); Directory.CreateDirectory(Path.GetDirectoryName(held)!);
        File.WriteAllText(held, "payload");
        return held;
    }

    // A restore never writes where a file could not have been moved from: the per-user Startup folder (under AppData\Roaming\Microsoft), a repository's hooks, and the like.
    [Fact]
    public void A_manifest_cannot_make_restore_write_into_a_place_files_are_never_moved_from()
    {
        using var e = new TestEnv();
        var wanted = Path.Combine(e.Files, ".git", "hooks", "pre-commit");
        Manifest(e.Review, wanted, Held(e.Review));
        Assert.Equal(1, e.Quarantine.ReimportManifests());
        var op = Assert.Single(e.Quarantine.ListOps());
        Assert.Equal(RestoreIssue.Protected, Assert.Single(e.Quarantine.PreviewRestore(e.Quarantine.GetItems(op.Id))).Issue);
        var r = e.Quarantine.Restore(op.Id);
        Assert.Equal(0, r.Succeeded); Assert.Equal(1, r.Failed);
        Assert.False(File.Exists(wanted));
        // the per-user Startup folder is refused by the same rule (checked without restoring: a failing test must not write there)
        Assert.NotNull(ProtectedPaths.RemovalBlockReason(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "payload.cmd")));
    }

    // The journal's own note of the review folder is only believed when that folder really is a review folder.
    [Fact]
    public void An_edited_journal_cannot_declare_an_ordinary_folder_to_be_the_review_folder()
    {
        using var e = new TestEnv();
        var victim = e.Write("docs/precious.docx", TestEnv.Bytes(3, 500));
        var b = e.Write("photos/b.jpg", TestEnv.Bytes(4, 600)); e.Write("photos/a.jpg", TestEnv.Bytes(4, 600));
        var res = e.Quarantine.Execute(e.Quarantine.Plan("t", new[] { (b, GroupKind.Exact) }));
        var elsewhere = Path.Combine(e.Files, "moved-away.docx");
        using (var c = e.Db.Open())
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "UPDATE quarantine_ops SET root=@r; UPDATE quarantine_items SET quarantine_path=@q, original_path=@o";
            cmd.Parameters.AddWithValue("@r", e.Files); cmd.Parameters.AddWithValue("@q", victim); cmd.Parameters.AddWithValue("@o", elsewhere);
            cmd.ExecuteNonQuery();
        }
        var r = e.Quarantine.Restore(res.OpId);
        Assert.Equal(0, r.Succeeded);
        Assert.True(File.Exists(victim)); Assert.False(File.Exists(elsewhere));
    }

    [Fact]
    public void Files_held_in_a_previous_review_folder_are_still_restored_after_choosing_another()
    {
        using var e = new TestEnv();
        var b = e.Write("photos/b.jpg", TestEnv.Bytes(4, 600)); e.Write("photos/a.jpg", TestEnv.Bytes(4, 600));
        var res = e.Quarantine.Execute(e.Quarantine.Plan("t", new[] { (b, GroupKind.Exact) }));
        var other = new QuarantineService(e.Store, Path.Combine(e.Files, "new-review"));
        Assert.Equal(1, other.Restore(res.OpId).Succeeded);
        Assert.True(File.Exists(b));
    }

    // A stored network path would be contacted (with the user's Windows sign-in) just by listing or tidying up.
    [Fact]
    public void Network_places_in_an_imported_manifest_are_not_kept_as_restored_places_and_relative_paths_are_refused()
    {
        using var e = new TestEnv();
        var held = Held(e.Review);
        Manifest(e.Review, Path.Combine(e.Files, "a.jpg"), held, restored: @"\\attacker.invalid\share\a.jpg", state: "Restored");
        Assert.Equal(1, e.Quarantine.ReimportManifests());
        Assert.Null(Assert.Single(e.Quarantine.GetItems(Assert.Single(e.Quarantine.ListOps()).Id)).RestoredPath);

        using var e2 = new TestEnv();
        Manifest(e2.Review, @"..\..\a.jpg", Held(e2.Review));
        e2.Quarantine.ReimportManifests();
        Assert.Empty(e2.Quarantine.GetItems(Assert.Single(e2.Quarantine.ListOps()).Id));
    }

    [Theory]
    [InlineData(@"\\server\share\x.jpg", true)] [InlineData(@"\\?\UNC\server\share\x.jpg", true)] [InlineData("//server/share/x.jpg", true)] [InlineData(@"\\.\UNC\server\share\x", true)]
    [InlineData(@"C:\x\y.jpg", false)] [InlineData(@"\\?\C:\x\y.jpg", false)]
    public void Network_paths_are_recognised(string path, bool network) => Assert.Equal(network, ProtectedPaths.IsNetworkPath(path));
}

/// <summary>Small crafted files must not be able to demand gigabytes or freeze the window.</summary>
public sealed class ScanFindingsSizeTests : IDisposable
{
    private readonly string _d = Directory.CreateTempSubdirectory("dupscout-scanfix").FullName;
    public void Dispose() { try { Directory.Delete(_d, true); } catch { } }

    private const string Rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static string Rels(params (string Id, string Type, string Target)[] r) =>
        "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
        string.Concat(r.Select(x => $"<Relationship Id=\"{x.Id}\" Type=\"{Rel}/{x.Type}\" Target=\"{x.Target}\"/>")) + "</Relationships>";

    private string Zip(string name, params (string Part, string Content)[] parts)
    {
        var file = Path.Combine(_d, name);
        using var z = System.IO.Compression.ZipFile.Open(file, System.IO.Compression.ZipArchiveMode.Create);
        foreach (var (part, content) in parts) { using var w = new StreamWriter(z.CreateEntry(part).Open()); w.Write(content); }
        return file;
    }

    [Fact]
    public void A_long_shared_string_is_kept_once_and_a_sheet_part_is_read_once()
    {
        var s = "xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"";
        var file = Zip("a.xlsx",
            ("xl/workbook.xml", $"<workbook {s} xmlns:r=\"{Rel}\"><sheets><sheet name=\"one\" r:id=\"r1\"/><sheet name=\"two\" r:id=\"r1\"/></sheets></workbook>"),
            ("xl/_rels/workbook.xml.rels", Rels(("r1", "worksheet", "worksheets/s.xml"), ("r2", "sharedStrings", "sharedStrings.xml"))),
            ("xl/sharedStrings.xml", $"<sst {s}><si><t>{new string('x', 600)}</t></si></sst>"),
            ("xl/worksheets/s.xml", $"<worksheet {s}><sheetData><row r=\"1\"><c r=\"A1\" t=\"s\"><v>0</v></c><c r=\"B1\" t=\"s\"><v>0</v></c></row></sheetData></worksheet>"));
        var sheets = DupScout.Core.Triage.Preview.OfficePreview.Xlsx(file)!;
        Assert.Equal(new[] { "one", "two" }, sheets.Select(x => x.Name));
        Assert.Same(sheets[0].Rows, sheets[1].Rows);
        Assert.Same(sheets[0].Rows[0][0], sheets[0].Rows[0][1]);
        Assert.Equal(501, sheets[0].Rows[0][0].Length);
    }

    [Fact]
    public void Line_breaks_count_towards_the_limit_of_a_slide_paragraph()
    {
        var ns = "xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\" xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\"";
        var file = Zip("a.pptx",
            ("ppt/presentation.xml", $"<p:presentation {ns} xmlns:r=\"{Rel}\"><p:sldIdLst><p:sldId id=\"256\" r:id=\"r1\"/></p:sldIdLst></p:presentation>"),
            ("ppt/_rels/presentation.xml.rels", Rels(("r1", "slide", "slides/s.xml"))),
            ("ppt/slides/s.xml", $"<p:sld {ns}><p:cSld><p:spTree><p:sp><p:txBody><a:p>{string.Concat(Enumerable.Repeat("<a:br/>", 5000))}</a:p></p:txBody></p:sp></p:spTree></p:cSld></p:sld>"));
        var deck = DupScout.Core.Triage.Preview.OfficePreview.Pptx(file)!;
        var runs = deck.Slides[0].Shapes[0].Text[0].Runs;
        Assert.True(runs.Count <= 101);
        Assert.Equal("…", runs[^1].Text);           // the cut is shown on the slide
    }

    [Fact]
    public void Text_typed_into_cells_is_limited_across_the_whole_workbook()
    {
        var s = "xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"";
        var text = new string('y', 500);
        var rows = string.Concat(Enumerable.Range(1, 100).Select(r => $"<row r=\"{r}\">" +
            string.Concat(Enumerable.Range(0, 20).Select(_ => $"<c t=\"inlineStr\"><is><t>{text}</t></is></c>")) + "</row>"));
        var parts = new List<(string, string)>
        {
            ("xl/workbook.xml", $"<workbook {s} xmlns:r=\"{Rel}\"><sheets>{string.Concat(Enumerable.Range(1, 12).Select(i => $"<sheet name=\"s{i}\" r:id=\"r{i}\"/>"))}</sheets></workbook>"),
            ("xl/_rels/workbook.xml.rels", Rels(Enumerable.Range(1, 12).Select(i => ($"r{i}", "worksheet", $"worksheets/s{i}.xml")).ToArray())),
        };
        parts.AddRange(Enumerable.Range(1, 12).Select(i => ($"xl/worksheets/s{i}.xml", $"<worksheet {s}><sheetData>{rows}</sheetData></worksheet>")));
        var sheets = DupScout.Core.Triage.Preview.OfficePreview.Xlsx(Zip("b.xlsx", parts.ToArray()))!;
        Assert.InRange(sheets.Sum(x => x.Rows.Sum(r => r.Sum(c => (long)c.Length))), 1, 8_000_000);
        Assert.Contains(sheets, x => x.Truncated);
    }

    [Fact]
    public void One_picture_used_over_and_over_is_loaded_once_and_only_so_often()
    {
        var ns = $"xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\" xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" xmlns:r=\"{Rel}\"";
        var drawing = "<w:p><w:r><w:drawing><a:blip r:embed=\"r1\"/></w:drawing></w:r></w:p>";
        var file = Zip("a.docx",
            ("word/document.xml", $"<w:document {ns}><w:body>{string.Concat(Enumerable.Repeat(drawing, 1000))}</w:body></w:document>"),
            ("word/_rels/document.xml.rels", Rels(("r1", "image", "media/p.png"))),
            ("word/media/p.png", "not really a picture"));
        var doc = DupScout.Core.Triage.Preview.OfficePreview.Docx(file)!;
        var pictures = doc.Blocks.OfType<DupScout.Core.Triage.Preview.DocImage>().ToList();
        Assert.InRange(pictures.Count, 1, 200);
        Assert.All(pictures, p => Assert.Same(pictures[0].Data, p.Data));
        Assert.True(doc.Truncated);
    }

    [Fact]
    public void A_tar_with_enormous_member_names_is_not_listed()
    {
        var file = Path.Combine(_d, "a.tar");
        using (var fs = File.Create(file))
        using (var tar = new System.Formats.Tar.TarWriter(fs, System.Formats.Tar.TarEntryFormat.Gnu))
            for (int i = 0; i < 1100; i++)
                tar.WriteEntry(new System.Formats.Tar.GnuTarEntry(System.Formats.Tar.TarEntryType.RegularFile, i + new string('n', 31_000)));
        Assert.Null(DupScout.Core.Triage.Preview.TextPreview.ReadArchive(file, default));
    }

    [Theory]
    [InlineData(1, 16000, 1, 16)] [InlineData(16000, 1, 16, 1)] [InlineData(100, 5000, 100, 1600)] [InlineData(4000, 3000, 4000, 3000)]
    public void Extremely_narrow_pictures_are_trimmed_to_their_middle_before_being_enlarged(int w, int h, int wantW, int wantH)
    {
        var (bgra, cw, ch) = DupScout.Core.Ai.Preprocess.LimitAspect(new byte[w * h * 4], w, h);
        Assert.Equal((wantW, wantH, wantW * wantH * 4), (cw, ch, bgra.Length));
    }
}

/// <summary>Other spellings of a refused place, and records that name another computer.</summary>
public sealed class ScanFindingsPathTests
{
    private static string Drive => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)[..1];

    [Fact]
    public void Every_spelling_of_a_refused_place_is_refused()
    {
        // DupScout's own data folder: refused only as that exact folder, so a spelling that hides the drive would walk past it
        var plain = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DupScout", "x.txt");
        Assert.NotNull(ProtectedPaths.RemovalBlockReason(plain));
        foreach (var spelled in new[]
        {
            "//?/" + plain.Replace('\\', '/'), @"\\?\" + plain, @"\\?\GLOBALROOT\??\" + plain, @"\\?\Global\" + plain, @"\\?\BootPartition" + plain[2..],
            @"\\?\Volume{00000000-0000-0000-0000-000000000000}" + plain[2..], @"\\localhost\" + Drive + "$" + plain[2..], @"\\127.0.0.1\" + Drive + "$" + plain[2..],
            @"\\" + Environment.MachineName + @"\" + Drive + "$" + plain[2..], @"\\server\c$\Windows\x.dll", @"\\server\ADMIN$\x.dll",
            @"\\server\users\me\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup\x.cmd",
        })
            Assert.True(ProtectedPaths.RemovalBlockReason(spelled) != null, spelled);
    }

    [Fact]
    public void Ordinary_files_on_a_server_are_still_allowed()
    {
        Assert.Null(ProtectedPaths.RemovalBlockReason(@"\\nas\photos\2024\a.jpg"));
        Assert.Null(ProtectedPaths.RemovalBlockReason(@"\\server\d$\data\a.jpg"));
    }

    [Theory]
    [InlineData(@"\??\UNC\server\share\a.jpg")] [InlineData("//server/share/a.jpg")] [InlineData(@"\\?\UNC\server\share\a.jpg")] [InlineData(@"\\?\GLOBALROOT\Device\Mup\server\share\a.jpg")]
    public void Network_spellings_are_recognised(string path) => Assert.True(ProtectedPaths.IsNetworkPath(path));

    [Fact]
    public void An_unfinished_record_naming_another_computer_is_not_left_for_startup_recovery_to_probe()
    {
        using var e = new TestEnv();
        var held = Path.Combine(e.Review, "20260101-000000", "ExactDuplicates", "0001_p"); Directory.CreateDirectory(Path.GetDirectoryName(held)!);
        File.WriteAllText(held, "x");
        var dir = Path.Combine(e.Review, "_manifests"); Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "op-9.json"), System.Text.Json.JsonSerializer.Serialize(new
        {
            Label = "x", State = "Running", CreatedUtc = DateTime.UtcNow,
            Items = new[] { new { OriginalPath = @"\\server.invalid\share\a.jpg", QuarantinePath = held, Size = 1, State = "Pending" } },
        }));
        Assert.Equal(1, e.Quarantine.ReimportManifests());
        var item = Assert.Single(e.Quarantine.GetItems(Assert.Single(e.Quarantine.ListOps()).Id));
        Assert.Equal("Moved", item.State);
        // the restore dialog is only a preview: it must not ask the other computer anything
        var shown = Assert.Single(e.Quarantine.PreviewRestore(new[] { item }));
        Assert.Equal(RestoreIssue.None, shown.Issue);
        Assert.Contains("network", shown.Note);
    }
}

public sealed class ScanFindingsDeckTests
{
    [Fact]
    public void Every_slide_of_a_picture_heavy_deck_keeps_its_pictures()
    {
        var file = Path.Combine(Path.GetTempPath(), "dupscout-scanfix-" + Guid.NewGuid().ToString("N") + ".pptx");
        const string rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        var ns = "xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\" xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" xmlns:r=\"" + rel + "\"";
        string Rels(IEnumerable<(string Id, string Target)> r) => "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
            string.Concat(r.Select(x => $"<Relationship Id=\"{x.Id}\" Type=\"{rel}/x\" Target=\"{x.Target}\"/>")) + "</Relationships>";
        try
        {
            using (var z = System.IO.Compression.ZipFile.Open(file, System.IO.Compression.ZipArchiveMode.Create))
            {
                void Part(string name, string content) { using var w = new StreamWriter(z.CreateEntry(name).Open()); w.Write(content); }
                Part("ppt/presentation.xml", $"<p:presentation {ns}><p:sldIdLst>{string.Concat(Enumerable.Range(1, 120).Select(i => $"<p:sldId id=\"{255 + i}\" r:id=\"r{i}\"/>"))}</p:sldIdLst></p:presentation>");
                Part("ppt/_rels/presentation.xml.rels", Rels(Enumerable.Range(1, 120).Select(i => ($"r{i}", $"slides/s{i}.xml"))));
                for (int i = 1; i <= 120; i++)
                {
                    Part($"ppt/slides/s{i}.xml", $"<p:sld {ns}><p:cSld><p:spTree><p:pic><p:blipFill><a:blip r:embed=\"a\"/></p:blipFill></p:pic><p:pic><p:blipFill><a:blip r:embed=\"b\"/></p:blipFill></p:pic></p:spTree></p:cSld></p:sld>");
                    Part($"ppt/slides/_rels/s{i}.xml.rels", Rels(new[] { ("a", $"../media/{i}a.png"), ("b", $"../media/{i}b.png") }));
                    Part($"ppt/media/{i}a.png", "x"); Part($"ppt/media/{i}b.png", "y");
                }
            }
            var deck = DupScout.Core.Triage.Preview.OfficePreview.Pptx(file)!;
            Assert.All(deck.Slides, s => Assert.Equal(2, s.Shapes.Count(x => x.Picture != null)));
        }
        finally { try { File.Delete(file); } catch { } }
    }
}
