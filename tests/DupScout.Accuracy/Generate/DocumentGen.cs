using System.Text;
using System.Text.RegularExpressions;

namespace DupScout.Accuracy;

public sealed class DocContent
{
    public string Title { get; init; } = "";
    public List<string> Paras { get; init; } = new();
    public bool IsTable { get; init; }
    public IReadOnlyList<IReadOnlyList<string>> Rows => Paras.Select(p => (IReadOnlyList<string>)p.Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToList();
    public DocContent With(List<string> paras) => new() { Title = Title, Paras = paras, IsTable = IsTable };
}

public static class DocumentGen
{
    public const int ExcerptWords = 12000;
    public const int MaxTextRefs = 16;
    public const int MaxTableRefs = 3;
    public const int MaxRealDocRefs = 6;
    static readonly string[] ProseRotation = { "docx", "pdf", "txt", "odt", "rtf", "epub" };
    static readonly string[] TableRotation = { "csv", "xlsx", "ods" };
    static readonly string[] RealDocExts = { ".pdf", ".docx", ".xlsx", ".pptx", ".odt", ".ods", ".odp", ".rtf", ".epub" };

    public static string ExtOf(string fmt) => "." + fmt;

    public static byte[] Write(string fmt, DocContent c, DocStyle? st = null)
    {
        st ??= fmt == "pdf" ? new DocStyle(Font: "Helvetica", FontPt: 11, PageWidthPt: 595, PageHeightPt: 842, MarginPt: 56) : new DocStyle();
        var rows = c.Rows;
        return fmt switch
        {
            "txt" => DocWriters.Txt(c.Paras, st),
            "csv" => DocWriters.Csv(c.IsTable ? rows : c.Paras.Select(p => (IReadOnlyList<string>)new[] { p }).ToList(), st.Crlf, quoteAll: st.WrapColumns > 0),
            "docx" => c.IsTable ? DocWriters.Docx(c.Paras, st, rows) : DocWriters.Docx(c.Paras, st),
            "xlsx" => DocWriters.Xlsx(c.IsTable ? rows : c.Paras.Select(p => (IReadOnlyList<string>)new[] { p }).ToList(), st.WrapColumns > 0 ? "Sheet" + st.WrapColumns : "Sheet1"),
            "pptx" => DocWriters.Pptx(c.Paras, c.IsTable ? 40 : 12),
            "odt" => DocWriters.Odt(c.Paras, st),
            "ods" => DocWriters.Ods(c.IsTable ? rows : c.Paras.Select(p => (IReadOnlyList<string>)new[] { p }).ToList(), st.WrapColumns > 0 ? "Sheet" + st.WrapColumns : "Sheet1"),
            "odp" => DocWriters.Odp(c.Paras, c.IsTable ? 40 : 12),
            "rtf" => DocWriters.Rtf(c.Paras, st),
            "html" => c.IsTable ? DocWriters.HtmlTable(c.Title, rows) : DocWriters.Html(c.Title, c.Paras, st),
            "epub" => st.WrapColumns > 0 ? DocWriters.Epub(c.Title, c.Paras, Math.Max(5, 1200 / st.WrapColumns), $"body{{font-family:{st.Font};font-size:{st.FontPt}pt}}") : DocWriters.Epub(c.Title, c.Paras),
            "pdf" => DocWriters.Pdf(c.Title, c.Paras, st),
            _ => throw new ArgumentException("format " + fmt),
        };
    }

    // ---------- Gutenberg-style text loading ----------
    public sealed record Book(SourceFile Src, string Title, string Author, List<string> Paras);

    public static Book? LoadBook(SourceFile f)
    {
        string raw;
        try { raw = File.ReadAllText(f.Path, Encoding.UTF8); } catch { return null; }
        var lines = raw.Replace("\r\n", "\n").Split('\n');
        string title = f.Name, author = "";
        int start = 0, end = lines.Length;
        for (int i = 0; i < lines.Length; i++)
        {
            var l = lines[i];
            if (l.StartsWith("Title:")) title = l[6..].Trim();
            else if (l.StartsWith("Author:")) author = l[7..].Trim();
            if (l.StartsWith("*** START OF", StringComparison.OrdinalIgnoreCase) || l.StartsWith("***START OF", StringComparison.OrdinalIgnoreCase)) { start = i + 1; break; }
            if (i > 200) break;
        }
        for (int i = lines.Length - 1; i > start; i--) if (lines[i].StartsWith("*** END OF", StringComparison.OrdinalIgnoreCase) || lines[i].StartsWith("***END OF", StringComparison.OrdinalIgnoreCase)) { end = i; break; }
        var paras = new List<string>(); var cur = new StringBuilder();
        void Flush()
        {
            if (cur.Length == 0) return;
            var p = Regex.Replace(DocWriters.Sanitize(cur.ToString()), @"\s+", " ").Trim(); cur.Clear();
            if (p.Split(' ').Length >= 6) paras.Add(p);
        }
        for (int i = start; i < end; i++) { if (string.IsNullOrWhiteSpace(lines[i])) Flush(); else cur.Append(lines[i]).Append(' '); }
        Flush();
        if (paras.Count < 20) return null;
        return new Book(f, DocWriters.Sanitize(title), author, paras);
    }

    /// <summary>Contiguous paragraphs starting at <paramref name="startFraction"/> of the book, about <paramref name="words"/> words.</summary>
    public static List<string> Excerpt(IReadOnlyList<string> paras, double startFraction, int words)
    {
        int i = Math.Clamp((int)(paras.Count * startFraction), 0, Math.Max(0, paras.Count - 1)); var r = new List<string>(); int w = 0;
        for (; i < paras.Count && w < words; i++) { r.Add(paras[i]); w += paras[i].Split(' ').Length; }
        return r;
    }

    // ---------- plan ----------
    static HashSet<ulong> Shingles(IEnumerable<string> paras, int k = 4)
    {
        var set = new HashSet<ulong>();
        foreach (var p in paras)
        {
            var w = p.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i + k <= w.Length; i++)
            {
                ulong h = 1469598103934665603UL;
                for (int j = 0; j < k; j++) foreach (var ch in w[i + j].ToLowerInvariant()) { h ^= ch; h *= 1099511628211UL; }
                set.Add(h);
            }
        }
        return set;
    }

    static double Overlap(HashSet<ulong> a, HashSet<ulong> b)
    {
        if (a.Count == 0 || b.Count == 0) return 0;
        var (small, big) = a.Count <= b.Count ? (a, b) : (b, a);
        int n = 0; foreach (var h in small) if (big.Contains(h)) n++;
        return (double)n / small.Count;
    }

    sealed record Job(Book? Book, bool Table, int Index, string Title = "", List<string>? Rows = null, string Key = "", string? Subject = null);

    public static CategoryPlan Plan(GenContext ctx, SourceCatalog cat)
    {
        var plan = new CategoryPlan { Category = "documents" };
        // Gutenberg ships html/epub renditions of the same books: they would be (partial) true matches of our text excerpts, so they stay out.
        var docs = cat.Of("documents").Where(f => !(f.Rel.Contains("/gutenberg/") && f.Ext != ".txt")).ToList();
        var books = docs.Where(f => f.Ext == ".txt" && f.Rel.Contains("/gutenberg/")).OrderBy(f => f.Rel, StringComparer.Ordinal).Select(LoadBook).Where(b => b != null).Cast<Book>().ToList();
        // the Complete Works contain the single plays that are also separate books
        if (books.Any(b => b.Title.Contains("Romeo", StringComparison.OrdinalIgnoreCase))) books.RemoveAll(b => b.Title.Contains("Complete Works", StringComparison.OrdinalIgnoreCase));
        var byAuthor = books.GroupBy(b => b.Author).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => g.ToList()).ToList();
        var picked = new List<Book>();
        for (int round = 0; picked.Count < MaxTextRefs; round++)
        {
            bool any = false;
            foreach (var g in byAuthor) if (round < g.Count && picked.Count < MaxTextRefs) { picked.Add(g[round]); any = true; }
            if (!any) break;
        }
        var remaining = books.Where(b => !picked.Contains(b)).ToList();
        int n = 0;
        string Subject(Book b) => b.Author.Length > 0 ? "author:" + b.Author : b.Src.Set ?? "book:" + b.Src.Rel;
        var accepted = new List<(string book, HashSet<ulong> sh)>();
        bool Accept(string book, IEnumerable<string> paras, string what)
        {
            var sh = Shingles(paras);
            foreach (var (b, other) in accepted)
                if (Overlap(sh, other) >= 0.02) { ctx.Shortfalls.Add($"documents: {what} dropped, shares text with another excerpt ({b})"); return false; }
            accepted.Add((book, sh)); return true;
        }

        // real tabular data (csv) becomes table references: first tokens, 8 per row
        var csvs = docs.Where(f => f.Ext == ".csv" && f.Size is > 2_000 and <= 6_000_000).OrderBy(f => f.Rel, StringComparer.Ordinal).ToList();
        var jobs = new List<Job>();
        for (int i = 0; i < picked.Count; i++) jobs.Add(new Job(picked[i], false, i));
        int tables = 0;
        var usedCsv = new HashSet<string>();
        foreach (var f in csvs.Where((_, i) => i % Math.Max(1, csvs.Count / MaxTableRefs) == 0))
        {
            if (tables >= MaxTableRefs) break;
            string txt; try { txt = DocWriters.Sanitize(File.ReadAllText(f.Path)); } catch { continue; }
            var toks = Regex.Split(txt, @"[\s,;|]+").Where(t => t.Length > 0).Take(2400).ToList();
            var rows = new List<string>(); for (int k = 0; k + 8 <= toks.Count; k += 8) rows.Add(string.Join(' ', toks.Skip(k).Take(8)));
            if (rows.Count < 40) continue;
            jobs.Add(new Job(null, true, tables++, Path.GetFileNameWithoutExtension(f.Path), rows, f.Rel, null)); usedCsv.Add(f.Rel);
        }
        foreach (var b in books.Take(Math.Max(0, MaxTableRefs - tables)))
        {
            var words = Excerpt(b.Paras, 0.45, 2400).SelectMany(p => p.Split(' ')).ToList();
            var rows = new List<string>(); for (int k = 0; k + 8 <= words.Count; k += 8) rows.Add(string.Join(' ', words.Skip(k).Take(8)));
            jobs.Add(new Job(null, true, tables++, b.Title + " (table)", rows, b.Src.Rel + "#table", Subject(b)));
        }

        foreach (var job in jobs)
        {
            DocContent content; string subject, src; var b = job.Book; int i = job.Index;
            if (job.Table)
            {
                content = new DocContent { Title = job.Title, Paras = job.Rows!, IsTable = true }; subject = job.Subject ?? "table:" + job.Key; src = job.Key;
                if (!Accept(src, job.Rows!, "table " + job.Title)) continue;
            }
            else
            {
                var paras = Excerpt(b!.Paras, 0.10, ExcerptWords);
                content = new DocContent { Title = b.Title, Paras = new List<string> { b.Title }.Concat(paras).ToList() }; subject = Subject(b); src = b.Src.Rel;
                if (!Accept(src, paras, "book " + b.Title)) continue;
            }
            n++;
            string fmt = job.Table ? TableRotation[i % TableRotation.Length] : ProseRotation[i % ProseRotation.Length];
            string id = $"doc-{n:00}";
            string refPath = RefExcerpt.PathFor(ctx, "documents", id, ExtOf(fmt), src);
            if (!RefExcerpt.Ensure(ctx, refPath, d => { File.WriteAllBytes(d, Write(fmt, content)); return true; }, $"documents/{id}")) { n--; continue; }
            var rp = new RefPlan { Id = id, Category = "documents", ReferencePath = refPath, Subject = subject };
            AddVariants(ctx, rp, content, fmt, refPath);
            plan.Refs.Add(rp);
            // another passage of the same book: shares author, vocabulary and names, but is different text
            if (!job.Table)
            {
                var other = Excerpt(b!.Paras, 0.62, 3000);
                if (other.Count > 3 && Accept(src + "#part2", other, "second passage of " + b.Title))
                {
                    var oc = new DocContent { Title = b.Title + " part 2", Paras = other };
                    string ofmt = ProseRotation[(i + 2) % ProseRotation.Length];
                    plan.Extras.Add(new ExtraNeg { Key = b.Src.Rel + "#part2", Ext = ExtOf(ofmt), Subject = subject, Kind = NegKind.SameSubject, Make = d => { File.WriteAllBytes(d, Write(ofmt, oc)); return true; } });
                }
            }
        }
        // books we did not pick: unrelated texts in assorted formats
        int jx = 0;
        foreach (var b in remaining)
        {
            var ex = Excerpt(b.Paras, 0.3, 6000);
            if (!Accept(b.Src.Rel + "#neg", ex, "book " + b.Title)) continue;
            string fmt = new[] { "txt", "docx", "pdf", "epub" }[jx++ % 4];
            var oc = new DocContent { Title = b.Title, Paras = new List<string> { b.Title }.Concat(ex).ToList() };
            plan.Extras.Add(new ExtraNeg { Key = b.Src.Rel + "#neg", Ext = ExtOf(fmt), Subject = Subject(b), Kind = NegKind.SameSubject, Make = d => { File.WriteAllBytes(d, Write(fmt, oc)); return true; } });
        }
        // real documents from the sources: exact + renamed copies only (their text is not ours to re-render). Curated, mutually unrelated reports.
        var reports = docs.Where(f => RealDocExts.Contains(f.Ext) && (f.Rel.Contains("/usgov-pdfs/") || f.Rel.Contains("/nasa-ntrs-pdfs/")) && f.Size <= 30_000_000).OrderBy(f => f.Rel, StringComparer.Ordinal).ToList();
        int realRefs = 0;
        for (int k = 0; k < reports.Count; k++)
        {
            var f = reports[k];
            if (k % 3 == 0 && realRefs < MaxRealDocRefs)
            {
                realRefs++; n++;
                var rp = new RefPlan { Id = $"doc-{n:00}", Category = "documents", ReferencePath = f.Path, Subject = null };
                rp.Variants.Add(new VariantSpec { Transform = "exact-copy", Ext = f.Ext, MinClass = "1", Params = "byte copy of a real document", Make = d => { File.Copy(f.Path, d, true); return true; } });
                rp.Variants.Add(new VariantSpec { Transform = "renamed-copy", Ext = f.Ext, MinClass = "1", Params = "byte copy, different name", Make = d => { File.Copy(f.Path, d, true); return true; } });
                plan.Refs.Add(rp);
            }
            else plan.Extras.Add(new ExtraNeg { Key = f.Rel, Ext = f.Ext, Make = d => { File.Copy(f.Path, d, true); return true; } });
        }
        // office-format test documents: unrelated real files as filler (capped, small)
        foreach (var f in docs.Where(f => RealDocExts.Contains(f.Ext) && (f.Rel.Contains("/apache-poi-testdata/") || f.Rel.Contains("/apache-tika-testdocs/")) && f.Size is >= 2_000 and <= 2_000_000)
                              .OrderBy(f => DataRoot.Seed(f.Rel)).Take(60))
            plan.Extras.Add(new ExtraNeg { Key = f.Rel, Ext = f.Ext, Make = d => { File.Copy(f.Path, d, true); return true; } });
        // remaining csv sources (not used as table references) are plain unrelated data files
        foreach (var f in csvs.Where(f => f.Size <= 3_000_000 && !usedCsv.Contains(f.Rel)).Take(12))
            plan.Extras.Add(new ExtraNeg { Key = f.Rel, Ext = f.Ext, Make = d => { File.Copy(f.Path, d, true); return true; } });
        return plan;
    }

    static void AddVariants(GenContext ctx, RefPlan rp, DocContent c, string refFmt, string refPath)
    {
        const string F = Support.Fully, B = Support.BestEffort, X = Support.ExpectedMiss;
        int seed = DataRoot.Seed(rp.Id + ctx.Seed);
        string refExt = ExtOf(refFmt);
        void Bytes(string name, string fmt, string sup, string min, string prm, Func<byte[]> make) =>
            rp.Variants.Add(new VariantSpec { Transform = name, Ext = ExtOf(fmt), Support = sup, MinClass = min, Params = prm, Make = d => { File.WriteAllBytes(d, make()); return true; } });

        rp.Variants.Add(new VariantSpec { Transform = "exact-copy", Ext = refExt, Support = F, MinClass = "1", Params = "byte copy", Make = d => { File.Copy(refPath, d, true); return true; } });
        rp.Variants.Add(new VariantSpec { Transform = "renamed-copy", Ext = refExt, Support = F, MinClass = "1", Params = "byte copy, different name", Make = d => { File.Copy(refPath, d, true); return true; } });

        // same words, other file format
        var targets = c.IsTable ? new[] { "csv", "xlsx", "ods", "docx", "html", "txt", "pdf" } : new[] { "txt", "docx", "pdf", "odt", "rtf", "epub", "html", "pptx", "xlsx", "odp" };
        foreach (var fmt in targets)
        {
            if (fmt == refFmt) continue;
            string sup = fmt == "html" ? X : fmt is "pptx" or "xlsx" or "odp" or "ods" ? B : F;
            Bytes($"format-{fmt}", fmt, sup, "2", $"same text written as {fmt}", () => Write(fmt, c));
        }

        // same words, different look (only meaningful for formats with layout)
        var s1 = new DocStyle(Font: "Arial", FontPt: 10, LineSpacing: 1.5, PageWidthPt: 612, PageHeightPt: 792, MarginPt: 54, Crlf: true, WrapColumns: 60);
        var s2 = new DocStyle(Font: "Courier New", FontPt: 14, LineSpacing: 1.0, PageWidthPt: 420, PageHeightPt: 595, MarginPt: 40, Crlf: false, WrapColumns: 90);
        Bytes("reformat-1", refFmt, F, "2", "font Arial 10pt, 1.5 spacing, Letter page (txt: wrapped at 60, CRLF)", () => Write(refFmt, c, refFmt == "pdf" ? s1 with { Font = "Helvetica" } : s1));
        Bytes("reformat-2", refFmt, F, "2", "font Courier 14pt, A5 page (txt: wrapped at 90)", () => Write(refFmt, c, s2));

        // textual edits
        Bytes("edit-minor-1pct", refFmt, B, "3", "1% of the words replaced", () => Write(refFmt, c.With(TextEdits.ChangeWords(c.Paras, 0.01, seed + 1))));
        Bytes("edit-minor-3pct", refFmt, B, "3", "3% of the words replaced", () => Write(refFmt, c.With(TextEdits.ChangeWords(c.Paras, 0.03, seed + 2))));
        Bytes("edit-moderate-15pct", refFmt, B, "any", "15% of the words replaced", () => Write(refFmt, c.With(TextEdits.ChangeWords(c.Paras, 0.15, seed + 3))));
        Bytes("edit-moderate-25pct", refFmt, X, "any", "25% of the words replaced", () => Write(refFmt, c.With(TextEdits.ChangeWords(c.Paras, 0.25, seed + 4))));
        Bytes("reordered-paragraphs", refFmt, B, "3", "paragraph order shuffled", () => Write(refFmt, c.With(c.IsTable ? TextEdits.Shuffle(c.Paras, seed + 5) : new List<string> { c.Paras[0] }.Concat(TextEdits.Shuffle(c.Paras.Skip(1).ToList(), seed + 5)).ToList())));
        Bytes("partial-first-30pct", refFmt, B, "4", "only the first 30% of the text", () => Write(refFmt, c.With(TextEdits.FirstFraction(c.Paras, 0.30))));
        Bytes("partial-first-60pct", refFmt, B, "4", "only the first 60% of the text", () => Write(refFmt, c.With(TextEdits.FirstFraction(c.Paras, 0.60))));
    }
}
