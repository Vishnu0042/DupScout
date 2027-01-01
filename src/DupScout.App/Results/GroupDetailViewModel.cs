using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using DupScout.App.Compare;
using DupScout.App.Controls;
using DupScout.App.Results.Logic;
using DupScout.Core.Compare;
using DupScout.Core.Models;

namespace DupScout.App.Results;

/// <summary>
/// The decision view of one group: the recommended copy first and large, the other copies as cards, the reasons, the quality table and the
/// selection for the review folder. Nothing is ever selected automatically; the keeper can never be selected; every recommendation can be overridden.
/// </summary>
public sealed partial class GroupDetailViewModel : ObservableObject, IDisposable
{
    private const int PageOfCards = 24, MaxAssessed = 40;
    private readonly SelectionState _selection;
    private readonly DecisionStore _store;
    private readonly List<MemberViewModel> _all = new();
    private readonly CancellationTokenSource _cts = new();
    private bool _syncing, _disposed;
    private int _visibleOthers = PageOfCards;
    private Dictionary<string, MemberFacts> _facts = new(StringComparer.OrdinalIgnoreCase);

    public DuplicateGroup Group { get; }
    public GroupDecision Decision { get; }
    public ObservableCollection<MemberViewModel> Others { get; } = new();
    public IReadOnlyList<MemberViewModel> AllMembers => _all;
    public string Title { get; }
    public string Headline { get; }
    public string Subtitle { get; }
    public bool NeedsReview => Group.NeedsReview;
    public bool IsExact => Group.Kind == GroupKind.Exact;
    public IReadOnlyList<string> Chips { get; }

    [ObservableProperty] private MemberViewModel? _hero;
    [ObservableProperty] private int _hiddenOthers;
    [ObservableProperty] private int _focusedIndex;

    // recommendation
    [ObservableProperty] private bool _isAssessing = true;
    [ObservableProperty] private string? _assessError;
    [ObservableProperty] private string _recHeadline = "";
    [ObservableProperty] private string _confidenceText = "";
    [ObservableProperty] private BadgeKind _confidenceKind = BadgeKind.Neutral;
    [ObservableProperty] private IReadOnlyList<string> _reasons = Array.Empty<string>();
    [ObservableProperty] private IReadOnlyList<string> _caveats = Array.Empty<string>();
    [ObservableProperty] private string _overrideNote = "";
    [ObservableProperty] private QualityTableModel? _table;
    [ObservableProperty] private string _storageText = "";
    [ObservableProperty] private string _selectedText = "";
    [ObservableProperty] private bool _keepAll;

    public bool HasReasons => Reasons.Count > 0;
    public bool HasCaveats => Caveats.Count > 0;
    public bool HasOverrideNote => OverrideNote.Length > 0;
    public bool HasTable => Table != null && Table.Rows.Count > 0;
    public bool HasMoreOthers => HiddenOthers > 0;
    public string MoreText => $"Show {Math.Min(PageOfCards, HiddenOthers)} more of {HiddenOthers} hidden copies";
    public bool HasAssessError => AssessError != null;
    public bool NotAssessing => !IsAssessing;
    public string KeepAllText => "You chose to keep every copy. None of them is offered for the review folder.";

    public GroupDetailViewModel(DuplicateGroup g, SelectionState selection, DecisionStore store)
    {
        Group = g; _selection = selection; _store = store;
        var suggested = g.Members.FirstOrDefault(m => m.IsSuggestedKeeper)?.File.Path;
        Decision = new GroupDecision(g.Id, g.Members.Select(m => m.File.Path), suggested, null, store.Get(g.Id));
        Title = (g.Members.FirstOrDefault(m => m.IsSuggestedKeeper) ?? g.Members.FirstOrDefault())?.File.Name ?? "(empty group)";
        Headline = WhyMatched.GroupHeadline(g.Kind, g.NeedsReview);
        Chips = RelationInfo.Chips(g.Summary);
        long total = g.Members.Sum(m => m.File.Size);
        Subtitle = $"{g.Members.Count} files · {UiFormat.Bytes(total)} in total · {UiFormat.Bytes(g.ReclaimableBytes)} could be recovered";
        foreach (var m in g.Members) { var vm = new MemberViewModel(m, this, g.Kind); vm.SyncSelected(selection.Contains(m.File.Path)); _all.Add(vm); }
        foreach (var m in _all) _facts[m.FullPath] = MemberFacts.FromRecord(m.File);
        KeepAll = Decision.KeepAll;
        Rebuild();
        _selection.Changed += OnSelectionChanged;
        UpdateTexts();
    }

    partial void OnReasonsChanged(IReadOnlyList<string> value) => OnPropertyChanged(nameof(HasReasons));
    partial void OnCaveatsChanged(IReadOnlyList<string> value) => OnPropertyChanged(nameof(HasCaveats));
    partial void OnOverrideNoteChanged(string value) => OnPropertyChanged(nameof(HasOverrideNote));
    partial void OnTableChanged(QualityTableModel? value) => OnPropertyChanged(nameof(HasTable));
    partial void OnHiddenOthersChanged(int value) { OnPropertyChanged(nameof(HasMoreOthers)); OnPropertyChanged(nameof(MoreText)); }
    partial void OnAssessErrorChanged(string? value) => OnPropertyChanged(nameof(HasAssessError));
    partial void OnIsAssessingChanged(bool value) => OnPropertyChanged(nameof(NotAssessing));

    // ---------------- loading ----------------
    public async Task InitAsync()
    {
        await CheckExistenceAsync();
        await AssessAsync();
    }

    public async Task CheckExistenceAsync()
    {
        var paths = _all.Select(m => m.FullPath).ToList();
        var exists = await Task.Run(() => paths.Select(p => { try { return File.Exists(p); } catch { return false; } }).ToList());
        if (_disposed) return;
        for (int i = 0; i < _all.Count; i++)
        {
            _all[i].Exists = exists[i];
            if (!exists[i]) Decision.MarkMissing(_all[i].FullPath);
        }
        Rebuild();
    }

    private async Task AssessAsync()
    {
        var ct = _cts.Token;
        IsAssessing = true; AssessError = null;
        try
        {
            var records = _all.Where(m => m.Exists).Take(MaxAssessed).Select(m => m.File).ToList();
            if (records.Count < 2) { IsAssessing = false; return; }
            var a = await AssessmentCache.GetOrAssessAsync(Group.Id, records, IsExact, ct);
            if (_disposed || ct.IsCancellationRequested) return;
            ApplyAssessment(a);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!_disposed) AssessError = "The quality check could not run: " + ex.Message; }
        finally { if (!_disposed) IsAssessing = false; }
    }

    private GroupAssessment? _assessment;

    private void ApplyAssessment(GroupAssessment a)
    {
        _assessment = a;
        var rec = a.Recommendation;
        Decision.RecommendedPath = rec.KeepPath;
        foreach (var q in a.Files)
        {
            var vm = _all.FirstOrDefault(m => string.Equals(m.FullPath, q.Path, StringComparison.OrdinalIgnoreCase));
            _facts[q.Path] = MemberFacts.FromQuality(q, vm?.File);
        }
        foreach (var w in rec.Others)
        {
            var vm = _all.FirstOrDefault(m => string.Equals(m.FullPath, w.Path, StringComparison.OrdinalIgnoreCase));
            if (vm != null) vm.WhyNot = w.Reasons.ToList();
        }
        Reasons = rec.Reasons.ToList(); Caveats = rec.Caveats.ToList();
        (ConfidenceText, ConfidenceKind) = rec.Confidence switch
        {
            KeeperConfidence.Clear => ("Clear winner", BadgeKind.Success),
            KeeperConfidence.Slight => ("Slight edge", BadgeKind.Info),
            _ => ("Too close to call", BadgeKind.Caution),
        };
        RecHeadline = rec.Headline;
        Table = QualityTable.Build(a.Files.Take(6).ToList(), rec.KeepPath);
        Rebuild();
    }

    // ---------------- layout of the cards ----------------
    private static bool Same(string? a, string? b) => a != null && b != null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    public IReadOnlyList<MemberViewModel> Cards => Hero == null ? Others.ToList() : new[] { Hero }.Concat(Others).ToList();

    private void Rebuild()
    {
        var keeperPath = Decision.EffectiveKeeper;
        var recPath = Decision.RecommendedPath ?? Decision.SuggestedPath;
        var heroVm = _all.FirstOrDefault(m => Same(m.FullPath, keeperPath ?? recPath)) ?? _all.FirstOrDefault();
        var rank = _assessment?.Files.Select((f, i) => (f.Path, i)).ToDictionary(x => x.Path, x => x.i, StringComparer.OrdinalIgnoreCase);
        var rest = _all.Where(m => !ReferenceEquals(m, heroVm))
            .OrderBy(m => !m.Exists).ThenBy(m => rank != null && rank.TryGetValue(m.FullPath, out var r) ? r : int.MaxValue).ToList();

        var facts = _all.Select(m => _facts[m.FullPath]).ToList();
        foreach (var m in _all)
        {
            m.IsKeeper = Decision.IsKeeper(m.FullPath);
            m.IsRecommended = Same(m.FullPath, recPath);
            m.IsUserChoice = Decision.IsUserChoice(m.FullPath);
            var badges = MemberBadges.Derive(facts, _facts[m.FullPath], recPath, Decision.UserKeeper != null && !Decision.KeepAll ? Decision.UserKeeper : null);
            if (Decision.IsProtected(m.FullPath) || Decision.KeepAll)
                badges = badges.Prepend(new MemberBadge("You keep this too", BadgeKind.Accent, "You decided to keep this copy as well. It is not offered for the review folder.", "")).ToList();
            m.Badges = badges;
        }
        Hero = heroVm;
        _visibleOthers = Math.Max(_visibleOthers, PageOfCards);
        Others.Clear();
        foreach (var m in rest.Take(_visibleOthers)) Others.Add(m);
        HiddenOthers = Math.Max(0, rest.Count - Others.Count);
        KeepAll = Decision.KeepAll;
        OverrideNote = BuildOverrideNote(heroVm);
        FocusedIndex = Math.Clamp(FocusedIndex, 0, Math.Max(0, Cards.Count - 1));
        UpdateFocusFlags();
        // the keeper is never ticked
        _syncing = true;
        try { GroupSelection.AfterKeeperChanged(_selection, Decision); foreach (var m in _all) m.SyncSelected(_selection.Contains(m.FullPath)); }
        finally { _syncing = false; }
        UpdateTexts();
    }

    private string BuildOverrideNote(MemberViewModel? heroVm)
    {
        if (Decision.KeepAll) return "";
        var rec = Decision.RecommendedPath;
        if (Decision.UserKeeper == null || rec == null || Same(Decision.UserKeeper, rec) || heroVm == null) return "";
        var recVm = _all.FirstOrDefault(m => Same(m.FullPath, rec));
        return $"You chose to keep {heroVm.Name}. DupScout recommended {recVm?.Name ?? "another copy"}; that suggestion is still shown below. Your choice wins.";
    }

    public void ShowMore() { _visibleOthers += PageOfCards; Rebuild(); }

    // ---------------- selection (explicit clicks only) ----------------
    internal void OnMemberChecked(MemberViewModel m, bool on)
    {
        if (_syncing) return;
        _syncing = true;
        try { if (on) _selection.Add(GroupSelection.ToSelected(Decision, Group.Kind, m.FullPath, m.File.Size)); else _selection.Remove(m.FullPath); }
        finally { _syncing = false; }
        UpdateTexts();
    }

    private void OnSelectionChanged()
    {
        if (_syncing) return;
        _syncing = true;
        try { foreach (var m in _all) m.SyncSelected(_selection.Contains(m.FullPath)); }
        finally { _syncing = false; }
        UpdateTexts();
    }

    /// <summary>The explicit "Select the others for the review folder" click (and Ctrl+A inside the group). The keeper is never included.</summary>
    public int SelectOthers()
    {
        _syncing = true; int n;
        try
        {
            n = GroupSelection.SelectOthers(_selection, Decision, Group.Kind, p => _all.First(m => Same(m.FullPath, p)).File.Size);
            foreach (var m in _all) m.SyncSelected(_selection.Contains(m.FullPath));
        }
        finally { _syncing = false; }
        UpdateTexts();
        return n;
    }

    public void ClearSelectionHere()
    {
        _syncing = true;
        try { GroupSelection.ClearGroup(_selection, Decision); foreach (var m in _all) m.SyncSelected(false); }
        finally { _syncing = false; }
        UpdateTexts();
    }

    public void ToggleSelect(MemberViewModel m)
    {
        _syncing = true;
        try { GroupSelection.Toggle(_selection, Decision, Group.Kind, m.FullPath, m.File.Size); foreach (var x in _all) x.SyncSelected(_selection.Contains(x.FullPath)); }
        finally { _syncing = false; }
        UpdateTexts();
    }

    private void UpdateTexts()
    {
        int n = _all.Count(m => m.IsSelected);
        long bytes = _all.Where(m => m.IsSelected).Sum(m => m.File.Size);
        SelectedText = n == 0 ? "Nothing ticked yet" : $"{n} of {_all.Count} ticked · {UiFormat.Bytes(bytes)}";
        var others = Decision.OthersToSelect().Select(p => _all.First(m => Same(m.FullPath, p)).File.Size).ToList();
        StorageText = Decision.KeepAll ? "Nothing to recover: you keep every copy."
            : others.Count == 0 ? "No other existing copy to move."
            : $"Moving the other {others.Count} cop{(others.Count == 1 ? "y" : "ies")} would free {UiFormat.Bytes(others.Sum())}.";
    }

    // ---------------- user decisions ----------------
    /// <summary>"Keep this one instead". Changes which copy is the keeper; selects nothing.</summary>
    public void OverrideKeeper(MemberViewModel m)
    {
        Decision.OverrideKeeper(m.FullPath);
        _store.Set(Group.Id, Decision.ToChoice()!);
        Rebuild();
    }

    public void KeepEverything()
    {
        Decision.KeepEverything();
        _store.Set(Group.Id, Decision.ToChoice()!);
        Rebuild();
    }

    public void ResetChoice()
    {
        Decision.ClearChoice(); _store.Remove(Group.Id); Rebuild();
    }

    /// <summary>From the compare window: the path the user decided to keep, or null for "keep both".</summary>
    public void ApplyCompareDecision(string? keepPath, string otherPath)
    {
        if (keepPath == null)
        {
            // keep both: with only two copies nothing is left to move; with more, the other copy is protected too
            if (_all.Count <= 2) KeepEverything();
            else { Decision.Protect(otherPath); _store.Set(Group.Id, Decision.ToChoice()!); Rebuild(); }
        }
        else if (_all.FirstOrDefault(m => Same(m.FullPath, keepPath)) is { } m) OverrideKeeper(m);
    }

    // ---------------- keyboard focus between cards ----------------
    public MemberViewModel? FocusedCard => Cards.ElementAtOrDefault(FocusedIndex);

    public void MoveFocus(int delta)
    {
        var cards = Cards; if (cards.Count == 0) return;
        FocusedIndex = Math.Clamp(FocusedIndex + delta, 0, cards.Count - 1);
        UpdateFocusFlags();
    }

    public void FocusCard(MemberViewModel m)
    {
        var i = Cards.ToList().IndexOf(m); if (i < 0) return;
        FocusedIndex = i; UpdateFocusFlags();
    }

    private void UpdateFocusFlags()
    {
        var cards = Cards;
        for (int i = 0; i < cards.Count; i++) cards[i].IsFocusedCard = i == FocusedIndex;
    }

    // ---------------- why matched (on demand, cached) ----------------
    public async Task LoadWhyAsync(MemberViewModel card)
    {
        var hero = Hero;
        if (hero == null || ReferenceEquals(hero, card) || card.WhyItems.Count > 0 || card.WhyLoading) return;
        card.WhyLoading = true;
        try
        {
            var items = new List<EvidenceItem>(WhyMatched.FromScan(Group.Kind, hero.File, card.Member, Group.NeedsReview));
            card.WhyItems = items;
            if (Group.Kind != GroupKind.Exact && hero.Category == FileCategory.Image && card.Category == FileCategory.Image && card.Exists && hero.Exists)
            {
                var f = await WhyCache.GetAsync(hero.FullPath, card.FullPath, _cts.Token);
                if (_disposed) return;
                if (f != null)
                {
                    card.WhyItems = f.Evidence.Concat(items.Where(i => !f.Evidence.Any(e => e.Text == i.Text))).ToList();
                    card.WhyStrength = $"{f.StrengthWord}. {f.StrengthSummary}".Trim();
                    card.WhyWeak = f.WeakExplanation;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { card.WhyItems = card.WhyItems.Concat(new[] { new EvidenceItem("Estimate", false, "The pixel comparison could not run: " + ex.Message, BadgeKind.Caution, "") }).ToList(); }
        finally { card.WhyLoading = false; }
    }

    public void Dispose()
    {
        _disposed = true;
        try { _cts.Cancel(); } catch { }
        _selection.Changed -= OnSelectionChanged;
    }
}

/// <summary>Per-group quality assessments (small LRU, off the UI thread, never recomputed while the results are open).</summary>
public static class AssessmentCache
{
    private const int Capacity = 64;
    private static readonly object Lock = new();
    private static readonly Dictionary<long, LinkedListNode<(long Id, GroupAssessment A)>> Map = new();
    private static readonly LinkedList<(long Id, GroupAssessment A)> Order = new();
    private static readonly SemaphoreSlim Gate = new(1);

    public static void Clear() { lock (Lock) { Map.Clear(); Order.Clear(); } }

    public static async Task<GroupAssessment> GetOrAssessAsync(long groupId, IReadOnlyList<FileRecord> members, bool headerOnly, CancellationToken ct)
    {
        lock (Lock) { if (Map.TryGetValue(groupId, out var n)) { Order.Remove(n); Order.AddFirst(n); return n.Value.A; } }
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (Lock) { if (Map.TryGetValue(groupId, out var n)) return n.Value.A; }
            var a = await Task.Run(() => QualityAssessor.Assess(members, new QualityOptions { ReadPixels = !headerOnly }, ct), ct).ConfigureAwait(false);
            lock (Lock)
            {
                Map[groupId] = Order.AddFirst((groupId, a));
                while (Map.Count > Capacity) { var last = Order.Last!; Order.RemoveLast(); Map.Remove(last.Value.Id); }
            }
            return a;
        }
        finally { Gate.Release(); }
    }
}

/// <summary>Pixel-evidence summaries of picture pairs, computed once. Only the summary is kept (the comparison itself holds about 30 MB and is dropped).</summary>
public static class WhyCache
{
    private static readonly Dictionary<string, FindingsModel> Map = new();
    private static readonly SemaphoreSlim Gate = new(1);

    public static async Task<FindingsModel?> GetAsync(string a, string b, CancellationToken ct)
    {
        var key = a + "\n" + b;
        lock (Map) { if (Map.TryGetValue(key, out var f)) return f; }
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (Map) { if (Map.TryGetValue(key, out var f)) return f; }
            var model = await Task.Run(() =>
            {
                var c = ImageComparer.Compare(a, b, new CompareOptions { MaxWorkSide = 1024, MaxSsimSide = 640, MaxMatchesShown = 10 }, ct);
                return c.Ok ? Findings.Describe(c) : null;
            }, ct).ConfigureAwait(false);
            if (model != null) lock (Map) { if (Map.Count > 300) Map.Clear(); Map[key] = model; }
            return model;
        }
        finally { Gate.Release(); }
    }
}
