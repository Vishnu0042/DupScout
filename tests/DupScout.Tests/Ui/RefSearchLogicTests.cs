using System.Text.Json;
using DupScout.App.RefSearch.Logic;
using DupScout.Core.Models;
using DupScout.Core.Search;

namespace DupScout.Tests.Ui;

public class RefSearchLogicTests
{
    private static RefMatch M(string path, MatchClass c, double? score = null, long size = 100, string ext = ".jpg", int daysOld = 0, string rel = "Resized")
    {
        var f = new FileRecord { Path = path, Size = size, Extension = ext, Category = FileCategory.Image, ModifiedUtc = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(-daysOld) };
        return new RefMatch(f, c, rel, "pHash", score, "closeness of hashes", "Analysed");
    }

    // ---------- class wording ----------
    [Fact]
    public void Every_class_has_title_explanation_and_chip()
    {
        foreach (var c in RefMatchOrdering.AllClasses)
        {
            Assert.False(string.IsNullOrWhiteSpace(RefSearchText.ClassTitle(c)));
            Assert.False(string.IsNullOrWhiteSpace(RefSearchText.ClassExplain(c)));
            Assert.False(string.IsNullOrWhiteSpace(RefSearchText.ClassChip(c)));
            Assert.DoesNotContain("delete", RefSearchText.ClassExplain(c), StringComparison.OrdinalIgnoreCase);
        }
        Assert.Equal("Identical copies (byte-for-byte)", RefSearchText.ClassTitle(MatchClass.ExactBinary));
        Assert.StartsWith("Possible match", RefSearchText.ClassTitle(MatchClass.NeedsVerification));
    }

    [Fact]
    public void Score_text_only_when_a_score_exists_and_is_never_called_probability()
    {
        Assert.Null(RefSearchText.ScoreText(M(@"C:\a.jpg", MatchClass.ExactBinary, null)));
        Assert.Equal("hash similarity 94%", RefSearchText.ScoreText(M(@"C:\a.jpg", MatchClass.HighlySimilar, 0.94)));
        var tip = RefSearchText.ScoreTooltip(M(@"C:\a.jpg", MatchClass.HighlySimilar, 0.94));
        Assert.Contains("NOT the probability", tip);
    }

    [Theory]
    [InlineData("Exact + visual similarity", false)]
    [InlineData("Exact only", true)]
    [InlineData("Exact copies only (byte-identical, verified by SHA-256)", true)]
    [InlineData("Exact copies only (ffmpeg not found)", true)]
    [InlineData("Exact copies + visually similar images (resized)", false)]
    [InlineData("Not available", false)]
    public void Exact_only_detection(string support, bool expected) => Assert.Equal(expected, RefSearchText.IsExactOnly(support));

    // ---------- sorting / grouping ----------
    [Fact]
    public void Quality_sort_orders_by_class_then_best_score()
    {
        var list = new List<RefMatch>
        {
            M(@"C:\p1.jpg", MatchClass.PartialContent, 0.7), M(@"C:\x2.jpg", MatchClass.HighlySimilar, 0.80), M(@"C:\e.jpg", MatchClass.ExactBinary),
            M(@"C:\x1.jpg", MatchClass.HighlySimilar, 0.95), M(@"C:\n.jpg", MatchClass.NeedsVerification, 0.5), M(@"C:\c.jpg", MatchClass.ContentEquivalent, 0.99),
        };
        var sorted = list.OrderBy(m => m, RefMatchOrdering.Comparer(RefSortKey.Quality, false)).Select(m => m.File.Name).ToList();
        Assert.Equal(new[] { "e.jpg", "c.jpg", "x1.jpg", "x2.jpg", "p1.jpg", "n.jpg" }, sorted);
    }

    [Fact]
    public void Descending_flips_inside_a_class_but_never_the_class_order()
    {
        var list = new List<RefMatch>
        {
            M(@"C:\a.jpg", MatchClass.ExactBinary, size: 10), M(@"C:\b.jpg", MatchClass.ExactBinary, size: 30),
            M(@"C:\c.jpg", MatchClass.HighlySimilar, 0.9, size: 5), M(@"C:\d.jpg", MatchClass.HighlySimilar, 0.8, size: 50),
        };
        var asc = list.OrderBy(m => m, RefMatchOrdering.Comparer(RefSortKey.Size, false)).Select(m => m.File.Name).ToList();
        var desc = list.OrderBy(m => m, RefMatchOrdering.Comparer(RefSortKey.Size, true)).Select(m => m.File.Name).ToList();
        Assert.Equal(new[] { "a.jpg", "b.jpg", "c.jpg", "d.jpg" }, asc);
        Assert.Equal(new[] { "b.jpg", "a.jpg", "d.jpg", "c.jpg" }, desc);
    }

    [Theory]
    [InlineData(RefSortKey.Name)]
    [InlineData(RefSortKey.Location)]
    [InlineData(RefSortKey.Type)]
    [InlineData(RefSortKey.Modified)]
    [InlineData(RefSortKey.Size)]
    [InlineData(RefSortKey.Quality)]
    public void Every_sort_key_gives_a_stable_total_order(RefSortKey key)
    {
        var list = new List<RefMatch> { M(@"C:\b\x.png", MatchClass.ExactBinary, ext: ".png", daysOld: 1), M(@"C:\a\x.jpg", MatchClass.ExactBinary, daysOld: 2), M(@"C:\a\y.jpg", MatchClass.ExactBinary, daysOld: 2) };
        var cmp = RefMatchOrdering.Comparer(key, false);
        var a = list.OrderBy(m => m, cmp).ToList();
        var b = Enumerable.Reverse(list).OrderBy(m => m, cmp).ToList();
        Assert.Equal(a.Select(m => m.File.Path), b.Select(m => m.File.Path));
    }

    [Fact]
    public void Name_location_type_and_date_sorts()
    {
        var a = M(@"C:\z\apple.jpg", MatchClass.ExactBinary, ext: ".jpg", daysOld: 10);
        var b = M(@"C:\a\banana.png", MatchClass.ExactBinary, ext: ".png", daysOld: 1);
        var l = new List<RefMatch> { a, b };
        Assert.Same(a, l.OrderBy(m => m, RefMatchOrdering.Comparer(RefSortKey.Name, false)).First());
        Assert.Same(b, l.OrderBy(m => m, RefMatchOrdering.Comparer(RefSortKey.Location, false)).First());
        Assert.Same(a, l.OrderBy(m => m, RefMatchOrdering.Comparer(RefSortKey.Type, false)).First());
        Assert.Same(a, l.OrderBy(m => m, RefMatchOrdering.Comparer(RefSortKey.Modified, false)).First());   // oldest first
        Assert.Same(b, l.OrderBy(m => m, RefMatchOrdering.Comparer(RefSortKey.Modified, true)).First());    // newest first
    }

    [Fact]
    public void Group_omits_empty_classes_and_orders_headers()
    {
        var list = new List<RefMatch> { M(@"C:\n.jpg", MatchClass.NeedsVerification, 0.5), M(@"C:\e.jpg", MatchClass.ExactBinary), M(@"C:\e2.jpg", MatchClass.ExactBinary) };
        var g = RefMatchOrdering.Group(list, RefSortKey.Quality, false);
        Assert.Equal(new[] { MatchClass.ExactBinary, MatchClass.NeedsVerification }, g.Select(x => x.Class).ToArray());
        Assert.Equal(2, g[0].Items.Count);
    }

    // ---------- filtering ----------
    [Fact]
    public void Filter_by_class_and_text()
    {
        var a = M(@"C:\photos\Holiday\beach.jpg", MatchClass.ExactBinary);
        var b = M(@"C:\docs\report.pdf", MatchClass.HighlySimilar, 0.9, ext: ".pdf", rel: "Edited text");
        Assert.True(RefMatchOrdering.Passes(a, null, null));
        Assert.True(RefMatchOrdering.Passes(a, null, "holiday"));
        Assert.True(RefMatchOrdering.Passes(a, null, "BEACH jpg"));
        Assert.False(RefMatchOrdering.Passes(a, null, "report"));
        Assert.True(RefMatchOrdering.Passes(b, null, "edited"));
        var onlyExact = new HashSet<MatchClass> { MatchClass.ExactBinary };
        Assert.True(RefMatchOrdering.Passes(a, onlyExact, ""));
        Assert.False(RefMatchOrdering.Passes(b, onlyExact, ""));
        var counts = RefMatchOrdering.CountByClass(new[] { a, b, b });
        Assert.Equal(1, counts[MatchClass.ExactBinary]);
        Assert.Equal(2, counts[MatchClass.HighlySimilar]);
        Assert.Equal(0, counts[MatchClass.PartialContent]);
    }

    // ---------- option mapping and safety rules ----------
    [Fact]
    public void Strictness_maps_monotonically_and_recommended_is_the_engine_default()
    {
        var s = RefSearchRules.Similarity(Strictness.Strict); var r = RefSearchRules.Similarity(Strictness.Recommended); var l = RefSearchRules.Similarity(Strictness.Loose);
        var d = new SimilaritySettings();
        Assert.Equal(d.ImageMaxHamming, r.ImageMaxHamming); Assert.Equal(d.VideoMinSimilarity, r.VideoMinSimilarity);
        Assert.True(s.ImageMaxHamming < r.ImageMaxHamming && r.ImageMaxHamming < l.ImageMaxHamming);
        Assert.True(s.VideoMinSimilarity > r.VideoMinSimilarity && r.VideoMinSimilarity > l.VideoMinSimilarity);
        Assert.True(s.AudioMinSimilarity > r.AudioMinSimilarity && r.AudioMinSimilarity > l.AudioMinSimilarity);
        Assert.True(s.DocumentMinSimilarity > r.DocumentMinSimilarity && r.DocumentMinSimilarity > l.DocumentMinSimilarity);
        Assert.Equal(Strictness.Strict, RefSearchRules.StrictnessOf(s)); Assert.Equal(Strictness.Loose, RefSearchRules.StrictnessOf(l)); Assert.Equal(Strictness.Recommended, RefSearchRules.StrictnessOf(r));
        Assert.Contains("more of them will be wrong", RefSearchText.StrictnessExplain(Strictness.Loose));
    }

    [Fact]
    public void Extensions_are_normalised_and_junk_is_dropped()
    {
        Assert.Equal(new[] { ".jpg", ".png", ".gif" }, RefSearchRules.ParseExtensions("jpg, .PNG; *.gif jpg"));
        Assert.Empty(RefSearchRules.ParseExtensions("  ,, "));
        Assert.Empty(RefSearchRules.ParseExtensions(@"..\evil, a/b, c:d"));
        Assert.Empty(RefSearchRules.ParseExtensions(null));
    }

    [Fact]
    public void Quarantine_bucket_follows_category_and_exact()
    {
        Assert.Equal(GroupKind.Exact, RefSearchRules.GroupKindFor(MatchClass.ExactBinary, FileCategory.Image));
        Assert.Equal(GroupKind.SimilarImage, RefSearchRules.GroupKindFor(MatchClass.HighlySimilar, FileCategory.Image));
        Assert.Equal(GroupKind.SimilarVideo, RefSearchRules.GroupKindFor(MatchClass.PartialContent, FileCategory.Video));
        Assert.Equal(GroupKind.SimilarAudio, RefSearchRules.GroupKindFor(MatchClass.ContentEquivalent, FileCategory.Audio));
        Assert.Equal(GroupKind.SimilarDocument, RefSearchRules.GroupKindFor(MatchClass.NeedsVerification, FileCategory.Document));
        Assert.Equal(GroupKind.SimilarArchive, RefSearchRules.GroupKindFor(MatchClass.ContentEquivalent, FileCategory.Archive));
    }

    [Theory]
    [InlineData(".exe", true)] [InlineData(".BAT", true)] [InlineData(".ps1", true)] [InlineData(".lnk", true)]
    [InlineData(".jpg", false)] [InlineData(".pdf", false)] [InlineData("", false)]
    public void Program_files_need_confirmation_before_opening(string ext, bool risky) => Assert.Equal(risky, RefSearchRules.IsRiskyToOpen(ext));

    [Theory]
    [InlineData(@"C:\x\setup.exe.", true)] [InlineData(@"C:\x\setup.exe ", true)] [InlineData(@"C:\x\setup.exe. .", true)]            // Windows ignores trailing dots and spaces
    [InlineData(@"C:\x\notes.txt:run.exe", true)]                                                                                     // alternate data stream
    [InlineData(@"C:\x\a.msc", true)] [InlineData(@"C:\x\a.scf", true)] [InlineData(@"C:\x\a.py", true)] [InlineData(@"C:\x\a.pyw", true)] [InlineData(@"C:\x\a.vb", true)]
    [InlineData(@"C:\x\a.ws", true)] [InlineData(@"C:\x\a.wsc", true)] [InlineData(@"C:\x\a.sct", true)] [InlineData(@"C:\x\a.jnlp", true)] [InlineData(@"C:\x\a.settingcontent-ms", true)]
    [InlineData(@"C:\x\a.appref-ms", true)] [InlineData(@"C:\x\a.diagcab", true)] [InlineData(@"C:\x\a.xll", true)] [InlineData(@"C:\x\a.rdp", true)] [InlineData(@"C:\x\a.ps1xml", true)]
    [InlineData(@"C:\x\a.iqy", true)] [InlineData(@"C:\x\a.slk", true)] [InlineData(@"C:\x\a.docm", true)] [InlineData(@"C:\x\a.xlsm", true)] [InlineData(@"C:\x\a.pptm", true)]
    [InlineData(@"C:\x\a.lnk", true)] [InlineData(@"C:\x\a.url", true)] [InlineData(@"C:\x\a.hta", true)] [InlineData(@"C:\x\a.jar", true)] [InlineData(@"C:\x\a.reg", true)] [InlineData(@"C:\x\a.inf", true)] [InlineData(@"C:\x\a.cpl", true)]
    [InlineData(@"C:\x.exe\photo.jpg", false)] [InlineData(@"C:\x\photo.jpg.", false)] [InlineData(@"C:\x\report.docx", false)] [InlineData(@"C:\x\archive.tar.gz", false)]
    public void Whole_paths_are_judged_by_what_the_shell_would_really_open(string path, bool risky) => Assert.Equal(risky, RefSearchRules.IsRiskyToOpen(path));

    // The shell runs "Invoice.cmd" when asked to open a file called "Invoice", so only a name with a known, harmless extension is ever handed to it.
    [Theory]
    [InlineData(@"C:\x\photo.JPG", true)] [InlineData(@"C:\x\a.pdf", true)] [InlineData(@"C:\x\a.mp4", true)] [InlineData(@"C:\x\a.docx", true)] [InlineData(@"C:\x\old.doc", true)] [InlineData(@"C:\x\a.zip", true)] [InlineData(@"C:\x\notes.txt", true)]
    [InlineData(@"C:\x\Invoice", false)] [InlineData(@"C:\x.pdf\Invoice", false)] [InlineData(@"C:\x\photo. jpg", false)] [InlineData(@"C:\x\photo.jpg ", false)] [InlineData(@"C:\x\photo.jpg.", false)] [InlineData(@"C:\x\a.txt:run.exe", false)]
    [InlineData(@"C:\x\a.exe", false)] [InlineData(@"C:\x\a.cmd", false)] [InlineData(@"C:\x\a.pyc", false)] [InlineData(@"C:\x\a.wsb", false)] [InlineData(@"C:\x\a.xlsb", false)] [InlineData(@"C:\x\a.html", false)] [InlineData(@"C:\x\a.m3u", false)] [InlineData(@"C:\x\a.something-new", false)]
    public void Only_known_harmless_types_are_handed_to_the_shell(string path, bool safe) => Assert.Equal(safe, RefSearchRules.IsSafeToOpen(path));

    [Theory]
    [InlineData(@"C:\x\a.exe", true)] [InlineData(@"C:\x\a.something-new", true)] [InlineData(@"C:\x\Invoice", false)] [InlineData(@"C:\x\photo. jpg", false)] [InlineData(@"C:\x\setup.exe.", false)] [InlineData(@"C:\x\a.", false)]
    public void A_name_the_shell_could_complete_with_another_extension_is_never_opened(string path, bool complete) => Assert.Equal(complete, RefSearchRules.HasCompleteExtension(path));

    [Fact]
    public void No_match_note_is_honest()
    {
        var stats = new RefSearchStats(1200, 3, 40, 12, 0, 2, TimeSpan.FromSeconds(4), 0);
        var note = RefSearchText.NoMatchNote(stats, FileCategory.Image, false);
        Assert.Contains("1,200", note.Replace('\u00A0', ','), StringComparison.Ordinal);
        Assert.Contains("may still exist", note);
        Assert.DoesNotContain("no duplicates", note, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("similar content", RefSearchText.NoMatchNote(stats, FileCategory.Image, true));
    }

    // ---------- export ----------
    private static RefExportModel Model(bool cancelled = false)
    {
        var reference = new FileRecord { Path = @"C:\ref\my, ""quoted"" photo.jpg", Size = 2048, Extension = ".jpg", Category = FileCategory.Image, Sha256 = "abc123", ModifiedUtc = new DateTime(2024, 5, 1, 10, 0, 0, DateTimeKind.Utc) };
        var matches = new List<RefMatch>
        {
            M(@"C:\x\=SUM(A1).jpg", MatchClass.ExactBinary, null, size: 2048),
            M("C:\\y\\comma, name \"q\".jpg", MatchClass.HighlySimilar, 0.934, rel: "Cropped, rotated"),
        };
        return new RefExportModel(reference, "Image", "Exact + visual similarity", new[] { @"C:\x", @"D:\" }, new[] { "Mode: exact + similar files" },
            new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc), new DateTime(2025, 1, 2, 3, 9, 0, DateTimeKind.Utc), cancelled, 5000, 3, new[] { "1 folder could not be read" }, matches);
    }

    [Fact]
    public void Csv_has_reference_options_timestamps_and_escapes_everything()
    {
        var csv = RefSearchExport.ToCsv(Model(cancelled: true));
        Assert.Contains("PARTIAL", csv);
        Assert.Contains("Searched at (UTC),2025-01-02 03:04:05Z", csv);
        Assert.Contains("\"C:\\ref\\my, \"\"quoted\"\" photo.jpg\"", csv);                 // RFC 4180 quoting
        Assert.Contains(",'=SUM(A1).jpg,", csv);                                           // file name that looks like a formula is defused
        Assert.Contains("\"Cropped, rotated\"", csv);
        Assert.Contains("Mode: exact + similar files", csv);
        var header = csv.Split("\r\n").First(l => l.StartsWith("Match type"));
        Assert.Equal(RefSearchExport.CsvColumns.Length, header.Split(',').Length);
        // the exact copy has no score and no score note
        var exactLine = csv.Split("\r\n").First(l => l.StartsWith("Identical copies"));
        Assert.Contains(",,,", exactLine);
        // the similar one has a score of 93 and says it is not a probability
        Assert.Contains("93", csv.Split("\r\n").First(l => l.StartsWith("Highly similar")));
        Assert.Contains("NOT the probability", csv);
    }

    [Fact]
    public void Json_is_valid_and_complete()
    {
        var json = RefSearchExport.ToJson(Model());
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal("complete", root.GetProperty("result").GetString());
        Assert.Equal(@"C:\ref\my, ""quoted"" photo.jpg", root.GetProperty("reference").GetProperty("path").GetString());
        Assert.Equal(2, root.GetProperty("matchCount").GetInt32());
        var m = root.GetProperty("matches");
        Assert.Equal("ExactBinary", m[0].GetProperty("matchType").GetString());
        Assert.Equal(JsonValueKind.Null, m[0].GetProperty("score").ValueKind);
        Assert.Equal(0.934, m[1].GetProperty("score").GetDouble(), 3);
        Assert.Contains("NOT the probability", m[1].GetProperty("scoreNote").GetString());
        Assert.Equal(2, root.GetProperty("locations").GetArrayLength());
        Assert.Equal("2025-01-02 03:04:05Z", root.GetProperty("searchedUtc").GetString());
    }

    [Fact]
    public void WriteFile_picks_format_from_extension()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dupscout-refexport-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var csv = Path.Combine(dir, "r.csv"); var js = Path.Combine(dir, "r.json");
            RefSearchExport.WriteFile(csv, Model()); RefSearchExport.WriteFile(js, Model());
            Assert.StartsWith("DupScout", File.ReadAllText(csv).TrimStart('\uFEFF'));
            using var d = JsonDocument.Parse(File.ReadAllText(js));
            Assert.Equal("find-similar-to-file", d.RootElement.GetProperty("kind").GetString());
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void Options_summary_describes_the_run()
    {
        var o = new ReferenceSearchOptions { Mode = SearchMode.ExactAndSimilar, Similarity = RefSearchRules.Similarity(Strictness.Loose), IncludeExtensions = { ".jpg" } };
        var s = string.Join("\n", RefSearchText.OptionsSummary(o));
        Assert.Contains("exact + similar", s); Assert.Contains("Loose", s); Assert.Contains(".jpg", s);
        Assert.DoesNotContain("Strictness", string.Join("\n", RefSearchText.OptionsSummary(new ReferenceSearchOptions { Mode = SearchMode.ExactOnly })));
    }
}
