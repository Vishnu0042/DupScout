using System.Globalization;
using System.Text;
using DupScout.Core.Ai;

namespace DupScout.App.Photos.Logic;

public enum PhotoSort { Newest, Oldest, Name, Largest, Smallest, Relevance, Blurriest, Darkest, Brightest }
public enum DatePreset { Any, Last30Days, ThisYear, Older }
public enum SizeBand { Any, Small, Medium, Large }
public enum SimilarityBand { Very, Similar, Loose }
public enum RelevanceBand { Strong, Possible, Weak }
public enum Readiness { NoFolders, NothingListed, ModelMissing, NotAnalysed, Ready }

/// <summary>What the Browse / Search views show. Every field is optional; the defaults show everything.</summary>
public sealed record BrowseFilter(string? Folder = null, string? Kind = null, bool HasPeople = false, bool HasPet = false,
    DatePreset Date = DatePreset.Any, SizeBand Size = SizeBand.Any, string Name = "", string? Technical = null)
{
    public bool IsEmpty => Folder == null && Kind == null && !HasPeople && !HasPet && Date == DatePreset.Any && Size == SizeBand.Any && string.IsNullOrWhiteSpace(Name) && Technical == null;
}

public sealed record FolderFacet(string Path, string Display, int Count);
public sealed record FacetCounts(int Total, IReadOnlyDictionary<string, int> Kinds, int People, int Pets, IReadOnlyDictionary<string, int>? Technical = null);
public sealed record CollectionItem(long Id, string Name, string Kind, int Items);

/// <summary>
/// Pure rules of the Photos page (no WPF): filtering, sorting, facet counts, score words, label search, grid arithmetic, model wording.
/// Semantic matches are only ever described as "looks alike" / "best guess": there is deliberately no percentage and no "duplicate" wording here.
/// </summary>
public static class PhotoBrowse
{
    // ---------- filtering ----------
    public static bool Matches(PhotoInfo p, BrowseFilter f, DateTime now, bool skipKind = false, bool skipPeople = false, bool skipPets = false, bool skipTechnical = false)
    {
        if (f.Folder != null && !InFolder(p.Path, f.Folder)) return false;
        if (!skipKind && f.Kind != null && !p.Kinds.Contains(f.Kind, StringComparer.OrdinalIgnoreCase)) return false;
        if (!skipPeople && f.HasPeople && p.People == 0) return false;
        if (!skipPets && f.HasPet && p.Pets == 0) return false;
        if (!skipTechnical && f.Technical != null && !MatchesTechnical(p, f.Technical)) return false;
        if (!InDate(p.ModifiedUtc, f.Date, now)) return false;
        if (!InSize(p.Size, f.Size)) return false;
        if (!string.IsNullOrWhiteSpace(f.Name))
        {
            var name = Fold(System.IO.Path.GetFileName(p.Path));
            foreach (var w in Fold(f.Name).Split(' ', StringSplitOptions.RemoveEmptyEntries)) if (!name.Contains(w, StringComparison.Ordinal)) return false;
        }
        return true;
    }

    /// <summary>
    /// The quality filter. A flag matches only photos that were measured, carry it and were not marked fine; "Marked fine" lists the photos the user cleared (to look at or undo); "Not measured yet" lists photos without a measurement.
    /// A photo that was never measured never matches a flag.
    /// </summary>
    public static bool MatchesTechnical(PhotoInfo p, string value)
    {
        // the categories are disjoint, in this order: marked fine, cannot be measured, not measured yet, then the flags (so a count and the list behind it always agree)
        if (string.Equals(value, PhotoFlags.Fine, StringComparison.OrdinalIgnoreCase)) return p.MarkedFine;
        if (string.Equals(value, PhotoFlags.Unreadable, StringComparison.OrdinalIgnoreCase)) return !p.MarkedFine && p.Unmeasurable;
        if (string.Equals(value, PhotoFlags.NotMeasured, StringComparison.OrdinalIgnoreCase)) return !p.MarkedFine && p.Technical == null && !p.Unmeasurable;
        return !p.MarkedFine && p.Technical != null && p.Technical.Contains(value, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The flags of a photo that count right now: none when it was marked fine or not measured.</summary>
    public static IReadOnlyList<string> ActiveFlags(PhotoInfo p) => p.MarkedFine || p.Technical == null ? Array.Empty<string>() : p.Technical;

    public static List<PhotoInfo> Apply(IEnumerable<PhotoInfo> all, BrowseFilter f, DateTime now) => all.Where(p => Matches(p, f, now)).ToList();

    public static bool InFolder(string path, string folder)
    {
        folder = folder.TrimEnd('\\', '/');
        return path.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase) || path.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase);
    }

    public static bool InDate(DateTime modifiedUtc, DatePreset d, DateTime nowUtc)
    {
        switch (d)
        {
            case DatePreset.Any: return true;
            case DatePreset.Last30Days: return modifiedUtc >= nowUtc.AddDays(-30);
            case DatePreset.ThisYear: return modifiedUtc.Year == nowUtc.Year;
            case DatePreset.Older: return modifiedUtc.Year < nowUtc.Year;
            default: return true;
        }
    }

    public const long OneMb = 1024 * 1024;
    public static bool InSize(long bytes, SizeBand s) => s switch
    {
        SizeBand.Small => bytes < OneMb,
        SizeBand.Medium => bytes >= OneMb && bytes < 5 * OneMb,
        SizeBand.Large => bytes >= 5 * OneMb,
        _ => true,
    };

    // ---------- counts per filter value (each facet counts with every OTHER filter applied) ----------
    public static FacetCounts Counts(IReadOnlyList<PhotoInfo> all, BrowseFilter f, DateTime now)
    {
        var kinds = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase); var tech = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int total = 0, people = 0, pets = 0;
        foreach (var p in all)
        {
            if (Matches(p, f, now)) total++;
            if (Matches(p, f, now, skipKind: true)) foreach (var k in p.Kinds) kinds[k] = kinds.GetValueOrDefault(k) + 1;
            if (Matches(p, f, now, skipPeople: true) && p.People > 0) people++;
            if (Matches(p, f, now, skipPets: true) && p.Pets > 0) pets++;
            if (Matches(p, f, now, skipTechnical: true))
            {
                if (p.MarkedFine) tech[PhotoFlags.Fine] = tech.GetValueOrDefault(PhotoFlags.Fine) + 1;
                else if (p.Unmeasurable) tech[PhotoFlags.Unreadable] = tech.GetValueOrDefault(PhotoFlags.Unreadable) + 1;
                else if (p.Technical == null) tech[PhotoFlags.NotMeasured] = tech.GetValueOrDefault(PhotoFlags.NotMeasured) + 1;
                else foreach (var t in p.Technical) tech[t] = tech.GetValueOrDefault(t) + 1;
            }
        }
        return new FacetCounts(total, kinds, people, pets, tech);
    }

    /// <summary>The folders that directly hold photos, biggest first, with a short readable name.</summary>
    public static List<FolderFacet> Folders(IEnumerable<PhotoInfo> all)
    {
        return all.GroupBy(p => System.IO.Path.GetDirectoryName(p.Path) ?? "", StringComparer.OrdinalIgnoreCase).Where(g => g.Key.Length > 0)
            .Select(g => new FolderFacet(g.Key, ShortFolder(g.Key), g.Count())).OrderByDescending(x => x.Count).ThenBy(x => x.Display, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>The last two folder names ("Photos\Edited"), or the whole path when it is short.</summary>
    public static string ShortFolder(string dir)
    {
        var parts = dir.TrimEnd('\\', '/').Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length <= 2 ? string.Join("\\", parts) : "...\\" + string.Join("\\", parts[^2..]);
    }

    // ---------- sorting ----------
    public static List<PhotoInfo> Sort(IEnumerable<PhotoInfo> list, PhotoSort sort, IReadOnlyDictionary<long, float>? relevance = null)
    {
        IOrderedEnumerable<PhotoInfo> o = sort switch
        {
            PhotoSort.Newest => list.OrderByDescending(p => p.ModifiedUtc),
            PhotoSort.Oldest => list.OrderBy(p => p.ModifiedUtc),
            PhotoSort.Name => list.OrderBy(p => System.IO.Path.GetFileName(p.Path), StringComparer.OrdinalIgnoreCase),
            PhotoSort.Largest => list.OrderByDescending(p => p.Size),
            PhotoSort.Smallest => list.OrderBy(p => p.Size),
            PhotoSort.Blurriest => list.OrderBy(p => p.Quality?.SharpnessForSort ?? float.MaxValue),          // plain pictures (sky, fog) and photos not measured yet go last
            PhotoSort.Darkest => list.OrderBy(p => p.Quality?.Brightness ?? float.MaxValue),
            PhotoSort.Brightest => list.OrderByDescending(p => p.Quality?.Brightness ?? float.MinValue),
            PhotoSort.Relevance when relevance != null => list.OrderByDescending(p => relevance.GetValueOrDefault(p.Id, float.MinValue)),
            _ => list.OrderByDescending(p => p.ModifiedUtc),
        };
        return o.ThenBy(p => p.Path, StringComparer.OrdinalIgnoreCase).ToList();
    }

    // ---------- score words (no percentages) ----------
    /// <summary>Words for a DINOv2 cosine. Even "very similar" is a look-alike, not a copy.</summary>
    public static SimilarityBand Similarity(float cosine) => cosine >= 0.80f ? SimilarityBand.Very : cosine >= 0.65f ? SimilarityBand.Similar : SimilarityBand.Loose;
    public static string Words(SimilarityBand b) => b switch { SimilarityBand.Very => "Very similar", SimilarityBand.Similar => "Similar", _ => "Loosely similar" };

    /// <summary>Description-search scores have no absolute scale, so a result is described relative to the best one found.</summary>
    public static RelevanceBand Relevance(float score, float top) => score >= top - 0.015f ? RelevanceBand.Strong : score >= top - 0.04f ? RelevanceBand.Possible : RelevanceBand.Weak;
    public static string Words(RelevanceBand b) => b switch { RelevanceBand.Strong => "Best guess", RelevanceBand.Possible => "Possible", _ => "Weak guess" };

    /// <summary>How many of the best-first search scores are worth listing: everything within a window below the best guess (half the way down to the middle of the pack, at least 0.03), but always at least a dozen so a query never looks empty.</summary>
    public static int KeepCount(IReadOnlyList<float> scoresBestFirst, int atLeast = 12, float minWindow = 0.03f)
    {
        if (scoresBestFirst.Count == 0) return 0;
        // SigLIP cosines of a good match sit only a little above the bulk of the library, so the window is half the distance between the best guess and the middle of the pack
        float top = scoresBestFirst[0], median = scoresBestFirst[scoresBestFirst.Count / 2];
        float floor = top - Math.Max(minWindow, 0.5f * (top - median)); int n = 0;
        while (n < scoresBestFirst.Count && scoresBestFirst[n] >= floor) n++;
        return Math.Min(scoresBestFirst.Count, Math.Max(n, atLeast));
    }

    // ---------- search text ----------
    public const int MinQueryLength = 2;
    public static string NormalizeQuery(string? q) => string.Join(' ', (q ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    public static bool IsSearchable(string? q) => NormalizeQuery(q).Length >= MinQueryLength;

    /// <summary>Lower case, no accents, single spaces: how labels and queries are compared.</summary>
    public static string Fold(string s)
    {
        var d = s.Normalize(NormalizationForm.FormD); var sb = new StringBuilder(d.Length);
        foreach (var ch in d) if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark) sb.Append(char.ToLowerInvariant(ch));
        return NormalizeQuery(sb.ToString());
    }

    /// <summary>Search box over albums and people labels: every word must appear in the name; names that start with the text come first.</summary>
    public static List<CollectionItem> MatchCollections(IEnumerable<CollectionItem> all, string? query, string? kind = null)
    {
        var src = all.Where(c => kind == null || c.Kind == kind);
        var words = Fold(query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return src.OrderBy(c => c.Kind).ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList();
        return src.Select(c => (c, n: Fold(c.Name))).Where(x => words.All(w => x.n.Contains(w, StringComparison.Ordinal)))
            .OrderBy(x => x.n.StartsWith(words[0], StringComparison.Ordinal) ? 0 : 1).ThenBy(x => x.c.Name, StringComparer.OrdinalIgnoreCase).Select(x => x.c).ToList();
    }

    // ---------- grid ----------
    public static int PerRow(double width, double tile, double gap = 8) => Math.Max(1, (int)Math.Floor((Math.Max(0, width) + gap) / (tile + gap)));
    public static List<List<T>> Chunk<T>(IReadOnlyList<T> items, int perRow)
    {
        perRow = Math.Max(1, perRow); var rows = new List<List<T>>((items.Count + perRow - 1) / perRow);
        for (int i = 0; i < items.Count; i += perRow) rows.Add(items.Skip(i).Take(perRow).ToList());
        return rows;
    }

    // ---------- wording from the model catalogue (never hard-coded) ----------
    /// <summary>"SigLIP 2 base" from "SigLIP 2 base (search photos by description)".</summary>
    public static string ShortName(ModelInfo m) { int i = m.Name.IndexOf(" (", StringComparison.Ordinal); return i > 0 ? m.Name[..i] : m.Name; }

    /// <summary>Download size in the same unit the AI models page uses (MB = 1,048,576 bytes), rounded: "about 658 MB", "0.2 MB".</summary>
    public static string SizeText(ModelInfo m)
    {
        double mb = m.TotalBytes / 1048576.0;
        return mb < 1 ? $"{mb:0.0} MB" : mb < 10 ? $"about {mb:0.#} MB" : $"about {Math.Round(mb):0} MB";
    }

    public static ModelInfo? ModelFor(ModelRole r) => ModelCatalog.All.FirstOrDefault(m => m.Role == r);

    /// <summary>The feature a model switches on, in plain words.</summary>
    public static string FeatureOf(ModelRole r) => r switch
    {
        ModelRole.SimilarPhotos => "photos that look alike",
        ModelRole.TextSearch => "search by description and browsing by kind",
        ModelRole.Objects => "people, pets and things in photos",
        ModelRole.Faces => "face boxes",
        ModelRole.FaceRecognition => "finding and naming the people in your photos",
        _ => "",
    };

    /// <summary>"Install SigLIP 2 base (about 658 MB) in AI models to search by description."</summary>
    public static string InstallHint(ModelRole r)
    {
        var m = ModelFor(r); if (m == null) return "";
        return $"Install {ShortName(m)} ({SizeText(m)}) in AI models to switch on {FeatureOf(r)}.";
    }

    // ---------- what a section can show right now ----------
    public static Readiness ReadinessFor(int folders, int photos, bool modelInstalled, int analysed) =>
        photos == 0 ? (folders == 0 ? Readiness.NoFolders : Readiness.NothingListed) : !modelInstalled ? Readiness.ModelMissing : analysed == 0 ? Readiness.NotAnalysed : Readiness.Ready;

    /// <summary>One short line for what the models run on, from the engine report ("Similar photos: GPU (DirectML #1, NVIDIA ...)"). Empty when nothing has loaded yet.</summary>
    public static string DeviceSummary(IReadOnlyList<string> engines)
    {
        engines = engines.Where(e => e.Contains("GPU", StringComparison.OrdinalIgnoreCase) || e.Contains("CPU", StringComparison.OrdinalIgnoreCase)).ToList();
        if (engines.Count == 0) return "";
        bool gpu = engines.Any(e => e.Contains("GPU", StringComparison.OrdinalIgnoreCase));
        bool cpu = engines.Any(e => e.Contains("CPU", StringComparison.OrdinalIgnoreCase) && !e.Contains("GPU", StringComparison.OrdinalIgnoreCase));
        var name = engines.Select(e => System.Text.RegularExpressions.Regex.Match(e, @"#\d+,\s*([^)]+)\)")).FirstOrDefault(m => m.Success)?.Groups[1].Value.Trim();
        string g = name != null ? $"graphics card ({name})" : "graphics card";
        return gpu && cpu ? $"{g} and processor" : gpu ? g : "processor (CPU)";
    }
}

/// <summary>
/// Turns the indexer's progress reports into what the page shows: which step is running, how far, the speed and an estimate that appears only once
/// the speed is known. The overall bar is unknown while listing and never shows 100 % before the run is finished.
/// </summary>
public sealed class IndexTracker
{
    public const string Listing = "Listing pictures";
    private readonly List<string> _plan; private readonly Dictionary<string, (DateTime At, int Done)> _started = new();
    public IndexTracker(IEnumerable<string> stagesInOrder) { _plan = new List<string> { Listing }; _plan.AddRange(stagesInOrder); }

    public IReadOnlyList<string> Plan => _plan;
    public string Stage { get; private set; } = Listing;
    public int Done { get; private set; }
    public int Total { get; private set; }
    public string? Current { get; private set; }
    public bool Finished { get; private set; }
    public double? Rate { get; private set; }
    public TimeSpan? Eta { get; private set; }

    public void Update(IndexProgress p, DateTime now)
    {
        if (p.Stage == "Done") { Finished = true; Stage = "Done"; Done = Total; Eta = null; return; }
        if (p.Stage != Stage) { Stage = p.Stage; Rate = null; Eta = null; }
        if (!_started.ContainsKey(p.Stage) || p.Done == 0) _started[p.Stage] = (now, p.Done);
        Done = p.Done; Total = Math.Max(p.Total, 0); Current = p.Current;
        var (at, d0) = _started[p.Stage]; var secs = (now - at).TotalSeconds; int n = Done - d0;
        if (Total > 0 && n >= 3 && secs >= 2) { Rate = n / secs; Eta = Done >= Total ? TimeSpan.Zero : TimeSpan.FromSeconds((Total - Done) / Rate.Value); }
    }

    public bool StageKnown => Total > 0;
    public double StageFraction => Total > 0 ? Math.Clamp(Done / (double)Total, 0, 1) : 0;
    public int StepIndex => Math.Max(0, _plan.IndexOf(Stage));

    /// <summary>Overall progress 0..0.99, or null while the plan is not known (listing).</summary>
    public double? Overall
    {
        get
        {
            if (Finished) return 1;
            int i = _plan.IndexOf(Stage); if (i <= 0 || _plan.Count <= 1) return null;
            return Math.Min(0.99, ((i - 1) + StageFraction) / (_plan.Count - 1));
        }
    }

    public StageState StateOf(string stage)
    {
        int i = _plan.IndexOf(stage), cur = _plan.IndexOf(Stage);
        if (Finished) return StageState.Done;
        return i < cur ? StageState.Done : i == cur ? StageState.Running : StageState.Waiting;
    }
}
public enum StageState { Waiting, Running, Done }
