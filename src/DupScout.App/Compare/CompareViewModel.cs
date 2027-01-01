using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using DupScout.App.Results.Logic;
using DupScout.Core.Compare;
using DupScout.Core.Models;

namespace DupScout.App.Compare;

public enum CompareMode { Image, Video, Audio, Document, Other }

public sealed record CompareRow(string Label, string A, string B, bool Differs);
public sealed record MediaRowView(string Property, string A, string B, string Better, string? Note, bool AIsBetter, bool BIsBetter);
public sealed record RegionItem(int Index, string Title, string Detail, bool IsEstimate, ChangedRegion Region);

/// <summary>One side (A or B) of the current pair, as shown in the info cards.</summary>
public sealed class CompareSide
{
    public GroupMember Member { get; }
    public FileRecord File => Member.File;
    public string Letter { get; }
    public string Name => File.Name;
    public string Folder => File.Folder;
    public string FullPath => File.Path;
    public string SummaryLine { get; }
    public string DatesLine { get; }
    public bool IsSuggestedKeeper => Member.IsSuggestedKeeper;
    public string KeeperTooltip => string.IsNullOrWhiteSpace(Member.KeeperReason) ? "Suggested as the one to keep. Suggestion only: you decide." : Member.KeeperReason!;
    public RelationClass RelationClass { get; }
    public string RelationLabel { get; }
    public bool ShowRelation { get; }
    public CompareSide(string letter, GroupMember m, GroupKind kind)
    {
        Letter = letter; Member = m;
        ShowRelation = !(m.IsSuggestedKeeper && string.IsNullOrWhiteSpace(m.Relation)) && kind != GroupKind.Exact;
        RelationClass = RelationInfo.Classify(m.Relation, kind);
        RelationLabel = RelationInfo.Label(RelationClass, kind, m.Relation);
        var f = m.File; var parts = new List<string>();
        if (UiFormat.Resolution(f.Meta) is { Length: > 0 } r) parts.Add(r);
        parts.Add(UiFormat.Bytes(f.Size));
        if (UiFormat.CleanFormat(f).Length > 0) parts.Add(UiFormat.CleanFormat(f));
        if (UiFormat.Duration(f.Meta?.DurationMs) is { Length: > 0 } d) parts.Add(d);
        SummaryLine = string.Join("  ·  ", parts);
        DatesLine = $"Modified {UiFormat.Date(f.ModifiedUtc)}   ·   Created {UiFormat.Date(f.CreatedUtc)}";
    }
}

/// <summary>Pair navigation, the metadata comparison table and the "What we found" state of the compare window.</summary>
public sealed partial class CompareViewModel : ObservableObject
{
    private readonly List<(int A, int B)> _pairs = new();
    public DuplicateGroup Group { get; }
    public ObservableCollection<CompareRow> Rows { get; } = new();
    public ObservableCollection<MediaRowView> MediaRows { get; } = new();
    public ObservableCollection<RegionItem> Regions { get; } = new();

    [ObservableProperty] private CompareSide _a = null!;
    [ObservableProperty] private CompareSide _b = null!;
    [ObservableProperty] private int _pairIndex;
    [ObservableProperty] private CompareMode _mode;
    [ObservableProperty] private ImageMode _imageMode = ImageMode.SideBySide;

    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _busyText = "";
    [ObservableProperty] private FindingsModel? _findings;
    [ObservableProperty] private string? _compareError;
    [ObservableProperty] private string? _modeNote;
    [ObservableProperty] private string _decisionText = "";
    [ObservableProperty] private string _regionSummary = "";
    [ObservableProperty] private string _techLine = "";

    public bool HasDecisionSink { get; }
    public int PairCount => _pairs.Count;
    public string PairText => $"Pair {PairIndex + 1} of {_pairs.Count}";
    public bool CanPrev => PairIndex > 0;
    public bool CanNext => PairIndex < _pairs.Count - 1;
    public bool HasMultiplePairs => _pairs.Count > 1;
    public string Heading => $"{UiFormat.KindName(Group.Kind)} · {Group.Members.Count} files in this group";
    public bool HasFindings => Findings != null;
    public bool HasCompareError => CompareError != null;
    public bool HasModeNote => ModeNote != null;
    public bool HasDecision => DecisionText.Length > 0;
    public bool IsImage => Mode == CompareMode.Image;
    public bool IsMedia => Mode is CompareMode.Video or CompareMode.Audio;
    public bool IsDocument => Mode == CompareMode.Document;
    public bool IsOther => Mode == CompareMode.Other;
    public bool HasMediaRows => MediaRows.Count > 0;

    public string KeeperText
    {
        get
        {
            var k = Group.Members.FirstOrDefault(m => m.IsSuggestedKeeper);
            if (k == null) return "No suggested keeper for this group. You decide which file to keep.";
            return $"The scan suggested keeping {k.File.Name}. A suggestion only: you decide.";
        }
    }

    public string SimilarNote => Group.Kind == GroupKind.Exact
        ? "These files are byte-for-byte identical."
        : Group.NeedsReview
            ? "Possible match, NOT confirmed: they look alike but may be different. Look carefully before deciding."
            : Group.Kind == GroupKind.SimilarImage
                ? "Confirmed to be the same photo in a modified form. Compare to see what changed."
                : "These files are similar, not identical. Look carefully before moving anything.";

    public CompareViewModel(DuplicateGroup group, GroupMember a, GroupMember b, bool hasDecisionSink = false)
    {
        Group = group; HasDecisionSink = hasDecisionSink;
        int n = group.Members.Count;
        int ia = Math.Max(0, group.Members.FindIndex(m => ReferenceEquals(m, a) || m.File.Path.Equals(a.File.Path, StringComparison.OrdinalIgnoreCase)));
        int ib = Math.Max(0, group.Members.FindIndex(m => ReferenceEquals(m, b) || m.File.Path.Equals(b.File.Path, StringComparison.OrdinalIgnoreCase)));
        _pairs.AddRange(PairPlan.Build(n, ia, ib));
        Apply(0);
    }

    partial void OnFindingsChanged(FindingsModel? value) => OnPropertyChanged(nameof(HasFindings));
    partial void OnCompareErrorChanged(string? value) => OnPropertyChanged(nameof(HasCompareError));
    partial void OnModeNoteChanged(string? value) => OnPropertyChanged(nameof(HasModeNote));
    partial void OnDecisionTextChanged(string value) => OnPropertyChanged(nameof(HasDecision));
    partial void OnModeChanged(CompareMode value)
    {
        foreach (var p in new[] { nameof(IsImage), nameof(IsMedia), nameof(IsDocument), nameof(IsOther) }) OnPropertyChanged(p);
    }

    private void Apply(int index)
    {
        PairIndex = index;
        var (ia, ib) = _pairs[index];
        A = new CompareSide("A", Group.Members[ia], Group.Kind);
        B = new CompareSide("B", Group.Members[ib], Group.Kind);
        Mode = ModeFor(A.File, B.File);
        Findings = null; CompareError = null; ModeNote = null; DecisionText = ""; Regions.Clear(); RegionSummary = ""; TechLine = "";
        ImageMode = ImageMode.SideBySide;
        BuildRows();
        BuildMediaRows();
        OnPropertyChanged(nameof(PairText)); OnPropertyChanged(nameof(CanPrev)); OnPropertyChanged(nameof(CanNext));
    }

    public bool Next() { if (!CanNext) return false; Apply(PairIndex + 1); return true; }
    public bool Prev() { if (!CanPrev) return false; Apply(PairIndex - 1); return true; }

    public static CompareMode ModeFor(FileRecord a, FileRecord b)
    {
        if (a.Category != b.Category) return CompareMode.Other;
        return a.Category switch
        {
            FileCategory.Image => CompareMode.Image, FileCategory.Video => CompareMode.Video,
            FileCategory.Audio => CompareMode.Audio, FileCategory.Document => CompareMode.Document, _ => CompareMode.Other
        };
    }

    private void BuildMediaRows()
    {
        MediaRows.Clear();
        if (Mode == CompareMode.Image) return;
        try
        {
            foreach (var r in MediaInfoCompare.Compare(A.File, B.File))
                MediaRows.Add(new MediaRowView(r.Property, r.ValueA, r.ValueB, r.Better.ToString(), r.Note, r.Better == BetterSide.A, r.Better == BetterSide.B));
        }
        catch { /* the generic rows below still work */ }
        OnPropertyChanged(nameof(HasMediaRows));
    }

    private void BuildRows()
    {
        Rows.Clear();
        void Add(string label, string? x, string? y, bool alwaysShow = false)
        {
            x ??= ""; y ??= "";
            if (x.Length == 0 && y.Length == 0 && !alwaysShow) return;
            Rows.Add(new CompareRow(label, x, y, !string.Equals(x, y, StringComparison.Ordinal)));
        }
        var fa = A.File; var fb = B.File;
        Add("Name", fa.Name, fb.Name, true);
        Add("Folder", fa.Folder, fb.Folder, true);
        Add("Size", $"{UiFormat.Bytes(fa.Size)} ({fa.Size:N0} bytes)", $"{UiFormat.Bytes(fb.Size)} ({fb.Size:N0} bytes)", true);
        Add("Format", UiFormat.FormatName(fa), UiFormat.FormatName(fb));
        Add("Resolution", UiFormat.Resolution(fa.Meta), UiFormat.Resolution(fb.Meta));
        Add("Duration", UiFormat.Duration(fa.Meta?.DurationMs), UiFormat.Duration(fb.Meta?.DurationMs));
        Add("Details", fa.Meta?.Info, fb.Meta?.Info);
        Add("Modified", UiFormat.Date(fa.ModifiedUtc), UiFormat.Date(fb.ModifiedUtc));
        Add("Created", UiFormat.Date(fa.CreatedUtc), UiFormat.Date(fb.CreatedUtc));
        Add("SHA-256", Short(fa.Sha256), Short(fb.Sha256));
        if (fa.VolumeSerial != 0 && fa.VolumeSerial == fb.VolumeSerial && fa.FileIndex == fb.FileIndex)
            Rows.Add(new CompareRow("Same file?", "Hard link: both names point to the same data on disk", "Moving one name away frees no space", false));
        Add("Relation", A.ShowRelation ? A.RelationLabel : "", B.ShowRelation ? B.RelationLabel : "");
        Add("Method", A.Member.Method, B.Member.Method);
    }

    private static string Short(string? sha) => string.IsNullOrEmpty(sha) ? "" : sha.Length > 24 ? sha[..24] + "..." : sha;

    /// <summary>Fills the region list (Regions mode) from a thresholded analysis.</summary>
    public void SetRegions(DiffAnalysis a, ImageComparison c)
    {
        Regions.Clear(); int i = 0;
        foreach (var r in a.Regions.OrderByDescending(r => r.AreaFraction).Take(40))
        {
            i++;
            var loc = string.IsNullOrWhiteSpace(r.Location) ? "" : r.Location + ", ";
            Regions.Add(new RegionItem(i, $"Region {i}", $"{loc}{r.AreaFraction * 100:0.0}% of the overlap" + (r.LikelyWatermark ? "" : ""), r.LikelyWatermark, r));
        }
        RegionSummary = a.Regions.Count == 0 ? "No region changed at this threshold." : $"{a.Regions.Count} changed region{(a.Regions.Count == 1 ? "" : "s")}; {a.ChangedFraction * 100:0.0}% of the overlap differs.";
    }
}
