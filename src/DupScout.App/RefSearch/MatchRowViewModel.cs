using CommunityToolkit.Mvvm.ComponentModel;
using DupScout.App.Controls;
using DupScout.App.RefSearch.Logic;
using DupScout.App.Results.Logic;
using DupScout.Core.Models;
using DupScout.Core.Search;

namespace DupScout.App.RefSearch;

/// <summary>One candidate file in the results list. The checkbox starts un-ticked and only changes by the user's own action.</summary>
public sealed partial class MatchRowViewModel : ObservableObject
{
    private readonly Action<MatchRowViewModel, bool> _onChecked;
    private bool _isSelected;

    public RefMatch Match { get; }
    public FileRecord File => Match.File;
    public MatchClass Class => Match.Class;
    public string Name => File.Name;
    public string Folder => File.Folder;
    public string FullPath => File.Path;
    public FileCategory Category => File.Category;
    public long? DurationMs => File.Meta?.DurationMs;
    public string ChipText => RefSearchText.ClassChip(Match.Class);
    public string Relation => string.IsNullOrWhiteSpace(Match.Relation) ? "Related" : Match.Relation;
    public string Method => Match.Method;
    public string MethodText => string.IsNullOrWhiteSpace(Match.Method) ? "" : "Method: " + Match.Method;
    public string Status => Match.Status;
    public string StatusText => string.IsNullOrWhiteSpace(Match.Status) ? "" : Match.Status;
    public string FactsLine { get; }
    public string? ScoreText { get; }
    public bool HasScore => ScoreText != null;
    public string ScoreTooltip { get; }
    public bool IsUncertain => Match.Class == MatchClass.NeedsVerification;
    public string AutomationName { get; }
    public string CheckAutomation => $"Tick {File.Name} to add it to the review folder";
    public GroupKind Kind => RefSearchRules.GroupKindFor(Match.Class, File.Category);

    // "why was this matched?": measured evidence (identical bytes) versus an estimate
    public RefSearchText.WhyInfo Why { get; }
    public string WhyHeadline => Why.Headline;
    public string WhyDetail => Why.Detail;
    public Severity EvidenceKind => Why.Kind switch { RefSearchText.EvidenceKind.Measured => Severity.Success, RefSearchText.EvidenceKind.Estimate => Severity.Info, _ => Severity.Caution };
    public string EvidenceGlyph => Why.Kind switch { RefSearchText.EvidenceKind.Measured => "", RefSearchText.EvidenceKind.Estimate => "", _ => "" };
    public string ClassBadgeText => Why.Kind == RefSearchText.EvidenceKind.Measured ? "Identical" : Why.Kind == RefSearchText.EvidenceKind.Estimate ? "Estimate" : "Please check";

    [ObservableProperty] private bool _exists = true;

    public MatchRowViewModel(RefMatch m, Action<MatchRowViewModel, bool> onChecked)
    {
        Match = m; _onChecked = onChecked;
        Why = RefSearchText.Why(m);
        FactsLine = RefSearchText.FactsLine(m.File);
        ScoreText = RefSearchText.ScoreText(m);
        ScoreTooltip = RefSearchText.ScoreTooltip(m);
        AutomationName = $"{m.File.Name}, {RefSearchText.ClassChip(m.Class)}, {UiFormat.Bytes(m.File.Size)}";
    }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            if (value && !Exists) return;           // files that are gone cannot be ticked
            _isSelected = value;
            OnPropertyChanged();
            _onChecked(this, value);
        }
    }

    /// <summary>Syncs the checkbox from the shared selection without echoing back.</summary>
    internal void SyncSelected(bool value)
    {
        if (_isSelected == value) return;
        _isSelected = value; OnPropertyChanged(nameof(IsSelected));
    }

    partial void OnExistsChanged(bool value)
    {
        if (!value && _isSelected) { _isSelected = false; OnPropertyChanged(nameof(IsSelected)); _onChecked(this, false); }
        OnPropertyChanged(nameof(MissingVisible)); OnPropertyChanged(nameof(RowOpacity));
    }

    public bool MissingVisible => !Exists;
    public double RowOpacity => Exists ? 1.0 : 0.55;
}
