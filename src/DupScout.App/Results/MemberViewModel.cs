using CommunityToolkit.Mvvm.ComponentModel;
using DupScout.App.Compare;
using DupScout.App.Results.Logic;
using DupScout.Core.Models;

namespace DupScout.App.Results;

public sealed record Fact(string Label, string Value);

/// <summary>One copy of a file inside a group, as a card in the decision view (the recommended copy is shown large, the others as smaller cards).</summary>
public sealed partial class MemberViewModel : ObservableObject
{
    private readonly GroupDetailViewModel _owner;
    public GroupMember Member { get; }
    public FileRecord File => Member.File;
    public string Name => File.Name;
    public string Folder => File.Folder;
    public string FullPath => File.Path;
    public FileCategory Category => File.Category;
    public long? DurationMs => File.Meta?.DurationMs;
    public string SizeText => UiFormat.Bytes(File.Size);
    public string DimsText { get; }
    public string FormatText { get; }
    public string ModifiedText { get; }
    public string CreatedText { get; }
    /// <summary>"4032 x 3024 · 3.2 MB · JPEG" in one line.</summary>
    public string SummaryLine { get; }
    public string RelationLabel { get; }
    public bool ShowRelation { get; }
    public string AutomationName => $"{Name}, {SummaryLine}";

    [ObservableProperty] private bool _isKeeper;
    [ObservableProperty] private bool _isRecommended;
    [ObservableProperty] private bool _isUserChoice;
    [ObservableProperty] private bool _exists = true;
    [ObservableProperty] private bool _isFocusedCard;
    [ObservableProperty] private IReadOnlyList<MemberBadge> _badges = Array.Empty<MemberBadge>();
    [ObservableProperty] private IReadOnlyList<string> _whyNot = Array.Empty<string>();

    // "Why matched" (loaded when the expander opens)
    [ObservableProperty] private bool _isWhyOpen;
    [ObservableProperty] private bool _whyLoading;
    [ObservableProperty] private IReadOnlyList<EvidenceItem> _whyItems = Array.Empty<EvidenceItem>();
    [ObservableProperty] private string _whyStrength = "";
    [ObservableProperty] private string? _whyWeak;
    private bool _isSelected;

    public bool HasWhyNot => WhyNot.Count > 0;
    public bool HasWhyStrength => WhyStrength.Length > 0;
    public bool HasWhyWeak => WhyWeak != null;
    public bool MissingBadgeVisible => !Exists;
    public double CardOpacity => Exists ? 1.0 : 0.55;
    /// <summary>The keeper cannot be ticked for moving, so its checkbox is not offered.</summary>
    public bool CanTick => Exists && !IsKeeper;
    public bool ShowTick => !IsKeeper;

    public MemberViewModel(GroupMember m, GroupDetailViewModel owner, GroupKind kind)
    {
        Member = m; _owner = owner;
        var cls = RelationInfo.Classify(m.Relation, kind);
        RelationLabel = RelationInfo.Label(cls, kind, m.Relation);
        ShowRelation = !(m.IsSuggestedKeeper && string.IsNullOrWhiteSpace(m.Relation)) && kind != GroupKind.Exact;
        var res = UiFormat.Resolution(File.Meta);
        double mp = (File.Meta?.Width ?? 0) * (double)(File.Meta?.Height ?? 0) / 1e6;
        DimsText = res.Length == 0 ? "" : mp >= 0.1 ? $"{res} · {mp:0.#} MP" : res;
        FormatText = UiFormat.CleanFormat(File);
        ModifiedText = UiFormat.Date(File.ModifiedUtc);
        CreatedText = UiFormat.Date(File.CreatedUtc);
        var parts = new List<string>();
        if (DimsText.Length > 0) parts.Add(res);
        parts.Add(SizeText);
        if (FormatText.Length > 0) parts.Add(FormatText);
        if (UiFormat.Duration(DurationMs) is { Length: > 0 } d) parts.Add(d);
        SummaryLine = string.Join("  ·  ", parts);
    }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            if (value && !CanTick) { OnPropertyChanged(); return; }       // the keeper and missing files cannot be ticked
            _isSelected = value; OnPropertyChanged();
            _owner.OnMemberChecked(this, value);
        }
    }

    internal void SyncSelected(bool value)
    {
        if (_isSelected == value) return;
        _isSelected = value; OnPropertyChanged(nameof(IsSelected));
    }

    partial void OnIsKeeperChanged(bool value) { OnPropertyChanged(nameof(CanTick)); OnPropertyChanged(nameof(ShowTick)); }
    partial void OnExistsChanged(bool value)
    {
        OnPropertyChanged(nameof(CanTick)); OnPropertyChanged(nameof(MissingBadgeVisible)); OnPropertyChanged(nameof(CardOpacity));
        if (!value && _isSelected) { _isSelected = false; OnPropertyChanged(nameof(IsSelected)); _owner.OnMemberChecked(this, false); }
    }
    partial void OnWhyNotChanged(IReadOnlyList<string> value) => OnPropertyChanged(nameof(HasWhyNot));
    partial void OnWhyStrengthChanged(string value) => OnPropertyChanged(nameof(HasWhyStrength));
    partial void OnWhyWeakChanged(string? value) => OnPropertyChanged(nameof(HasWhyWeak));
    partial void OnIsWhyOpenChanged(bool value) { if (value) _ = _owner.LoadWhyAsync(this); }
}
