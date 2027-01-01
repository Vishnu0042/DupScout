using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using DupScout.App.Results.Logic;
using DupScout.Core.Models;
using DupScout.Core.Storage;

namespace DupScout.App.Results;

public sealed record Option<T>(string Label, T Value) { public override string ToString() => Label; }

/// <summary>One entry of the category navigation (the overview or one of the seven categories) with its count and recoverable size.</summary>
public sealed record CategoryTab(ResultCategory? Category, string Key, string Title, string Glyph, string CountText, string SizeText, string Description, int Groups)
{
    public bool IsOverview => Category == null;
    public string AutomationName => Category == null ? "Overview" : $"{Title}: {CountText} groups, {SizeText}";
}

public sealed record OverviewCard(CategoryTab Tab, int Files, bool HasGroups)
{
    public string FilesText => HasGroups ? $"{Files:N0} files" : "Nothing found";
}

/// <summary>State and logic of the Results hub: overview, the seven category pages, filters, view mode, group detail, selection and the move flow. Dialogs live in the page.</summary>
public sealed partial class ResultsHubViewModel : ObservableObject, IDisposable
{
    private CancellationTokenSource _loadCts = new(), _filterCts = new();
    private CancellationTokenSource? _debounce;
    private int _gen, _filterGen, _detailGen;
    private List<GroupSummary> _filtered = new();
    private bool _initialised;

    public SelectionState Selection { get; } = new();
    public DecisionStore Decisions => DecisionStore.Shared;
    public ResultsCatalog? Catalog { get; private set; }
    public ObservableCollection<CategoryTab> Tabs { get; } = new();
    public ObservableCollection<OverviewCard> Cards { get; } = new();

    public static Option<FileCategory?>[] TypeOptions { get; } =
        new[] { new Option<FileCategory?>("All types", null) }.Concat(new[] { FileCategory.Image, FileCategory.Video, FileCategory.Audio, FileCategory.Document, FileCategory.Archive, FileCategory.Other }
            .Select(c => new Option<FileCategory?>(UiFormat.CategoryName(c) == "Images" ? "Photos" : UiFormat.CategoryName(c), c))).ToArray();
    public static Option<RelationClass?>[] RelationOptions { get; } =
        new[] { new Option<RelationClass?>("Any relation", null) }.Concat(new[] { RelationClass.Resized, RelationClass.Recompressed, RelationClass.Cropped, RelationClass.Rotated, RelationClass.Mirrored, RelationClass.Similar }
            .Select(r => new Option<RelationClass?>(RelationInfo.FilterLabel(r), r))).ToArray();
    public static Option<long>[] SizeOptions { get; } = GroupFiltering.SizeSteps.Select(s => new Option<long>(s.Label, s.Bytes)).ToArray();
    public Option<GroupSortKey>[] SortOptions { get; private set; } = Array.Empty<Option<GroupSortKey>>();

    // ---------------- observable state ----------------
    [ObservableProperty] private bool _hasScan;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private string? _error;
    [ObservableProperty] private CategoryTab? _selectedTab;
    [ObservableProperty] private bool _isComfortable = true;

    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private string _folderText = "";
    [ObservableProperty] private Option<FileCategory?> _selectedType = TypeOptions[0];
    [ObservableProperty] private Option<RelationClass?> _selectedRelation = RelationOptions[0];
    [ObservableProperty] private Option<long> _selectedSize = SizeOptions[0];
    [ObservableProperty] private Option<GroupSortKey>? _selectedSort;
    [ObservableProperty] private bool _sortDescending = true;

    [ObservableProperty] private IReadOnlyList<GroupRowViewModel> _rows = Array.Empty<GroupRowViewModel>();
    [ObservableProperty] private GroupRowViewModel? _selectedRow;
    [ObservableProperty] private bool _isFiltering;
    [ObservableProperty] private string _listSummary = "";

    [ObservableProperty] private GroupDetailViewModel? _detail;
    [ObservableProperty] private bool _isDetailLoading;
    [ObservableProperty] private string _detailPosition = "";

    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _busyText = "";
    [ObservableProperty] private string? _toastText;
    [ObservableProperty] private bool _toastIsError;
    [ObservableProperty] private long? _undoOpId;
    [ObservableProperty] private int _selectedCount;
    [ObservableProperty] private string _selectionText = "Nothing selected";
    [ObservableProperty] private string _selectionWarning = "";

    [ObservableProperty] private string _totalRecoverText = "";
    [ObservableProperty] private string _overviewHeadline = "";
    [ObservableProperty] private string _overviewSub = "";
    [ObservableProperty] private string _scanLine = "";
    [ObservableProperty] private string _reportText = "";
    [ObservableProperty] private bool _reportOpen;
    [ObservableProperty] private bool _isCompact;

    // ---------------- derived ----------------
    public bool IsOverview => SelectedTab?.IsOverview ?? true;
    public bool IsCategory => !IsOverview;
    public bool IsDetailOpen => Detail != null || IsDetailLoading;
    public bool ShowOverview => HasScan && IsOverview && !IsDetailOpen;
    public bool ShowList => HasScan && IsCategory && !IsDetailOpen;
    public bool ShowDetail => HasScan && IsDetailOpen;
    public bool NoScan => !HasScan && !IsLoading;
    public bool ShowSkeleton => IsLoading && Catalog == null;
    public bool ShowNav => HasScan;
    /// <summary>Title and category tabs are hidden while a group is open so the decision view gets the whole height.</summary>
    public bool ShowChrome => HasScan && !IsDetailOpen;
    /// <summary>Compact windows (about 600 px high) drop the page title and descriptions so the list keeps its room.</summary>
    public bool ShowHeader => ShowChrome && !IsCompact;
    public bool ShowDescription => !IsCompact;
    public bool ShowSelectionBar => HasSelection && !IsDetailOpen;
    public bool IsDetailed => !IsComfortable;
    public ResultCategory? Category => SelectedTab?.Category;
    public string PageTitle => SelectedTab?.Title ?? "Overview";
    public string PageDescription => SelectedTab?.Description ?? "";
    public bool ShowRelationFilter => Category is { } c && ResultCategories.ShowsRelationFilter(c);
    public bool ShowTypeFilter => Category is { } c && ResultCategories.ShowsTypeFilter(c);
    public bool ShowPhotosPointer => IsOverview || Category == ResultCategory.Modified || Category == ResultCategory.Possible;
    public bool HasRows => Rows.Count > 0;
    public bool ShowBulkSelect => Category is { } c && c != ResultCategory.Possible && Rows.Count > 0;
    public bool IsPossible => Category == ResultCategory.Possible;
    public bool HasFilters => Filter().HasFilters;
    public bool IsEmptyResult => HasScan && IsCategory && !IsFiltering && !IsLoading && Rows.Count == 0;
    public string EmptyTitle => HasFilters ? "No groups match your filters" : Category switch
    {
        ResultCategory.Exact => "No exact duplicates found",
        ResultCategory.Modified => "No modified copies found",
        ResultCategory.Possible => "No possible matches to check",
        ResultCategory.Documents => "No similar documents found",
        ResultCategory.Videos => "No similar videos found",
        ResultCategory.Audio => "No similar audio found",
        _ => "No other duplicate files found",
    };
    public string EmptyHint => HasFilters ? "Try a shorter search, or clear the filters to see everything in this category." : Category switch
    {
        ResultCategory.Exact => "Nothing in the scanned folders has identical content. That is a good result.",
        ResultCategory.Modified => "No resized, cropped, rotated or re-compressed copies of the same photo were confirmed. Run a scan with similar pictures turned on to look for them.",
        ResultCategory.Possible => "Nothing needed a second look in this scan.",
        ResultCategory.Documents => "No documents with largely the same text were found.",
        ResultCategory.Videos => "No videos that appear to show the same footage were found.",
        ResultCategory.Audio => "No recordings that sound alike were found.",
        _ => "No archives or other file types that are copies of each other were found.",
    };
    public bool HasToast => !string.IsNullOrEmpty(ToastText);
    public bool CanUndo => UndoOpId != null;
    public bool HasSelection => SelectedCount > 0;
    public bool HasSelectionWarning => SelectionWarning.Length > 0;
    public bool NotBusy => !IsBusy;
    public bool HasError => Error != null;
    public bool HasDetailPrev => _detailIndex > 0;
    public bool HasDetailNext => _detailIndex >= 0 && _detailIndex < Rows.Count - 1;
    private int _detailIndex = -1;

    public ResultsHubViewModel()
    {
        RebuildSortOptions(null);
        Selection.Changed += UpdateSelectionBar;
        DecisionStore.Shared.GroupChanged += OnDecisionChanged;
        if (Environment.GetEnvironmentVariable("DUPSCOUT_QA_VIEW") == "detailed") IsComfortable = false;      // QA aid for screenshots
        _initialised = true;
    }

    // ---------------- change plumbing ----------------
    partial void OnHasScanChanged(bool value) { NotifyView(); OnPropertyChanged(nameof(ShowChrome)); OnPropertyChanged(nameof(NoScan)); OnPropertyChanged(nameof(ShowNav)); }
    partial void OnIsLoadingChanged(bool value) { NotifyView(); OnPropertyChanged(nameof(NoScan)); OnPropertyChanged(nameof(ShowSkeleton)); OnPropertyChanged(nameof(IsEmptyResult)); }
    partial void OnDetailChanged(GroupDetailViewModel? value) => NotifyView();
    partial void OnIsDetailLoadingChanged(bool value) => NotifyView();
    partial void OnIsCompactChanged(bool value) { OnPropertyChanged(nameof(ShowHeader)); OnPropertyChanged(nameof(ShowDescription)); }
    partial void OnIsComfortableChanged(bool value) => OnPropertyChanged(nameof(IsDetailed));
    partial void OnIsBusyChanged(bool value) => OnPropertyChanged(nameof(NotBusy));
    partial void OnToastTextChanged(string? value) => OnPropertyChanged(nameof(HasToast));
    partial void OnUndoOpIdChanged(long? value) => OnPropertyChanged(nameof(CanUndo));
    partial void OnErrorChanged(string? value) => OnPropertyChanged(nameof(HasError));
    partial void OnIsFilteringChanged(bool value) => OnPropertyChanged(nameof(IsEmptyResult));
    partial void OnRowsChanged(IReadOnlyList<GroupRowViewModel> value) { OnPropertyChanged(nameof(IsEmptyResult)); OnPropertyChanged(nameof(HasRows)); OnPropertyChanged(nameof(ShowBulkSelect)); OnPropertyChanged(nameof(HasDetailNext)); }

    partial void OnSelectedTabChanged(CategoryTab? value)
    {
        foreach (var p in new[] { nameof(IsOverview), nameof(IsCategory), nameof(Category), nameof(PageTitle), nameof(PageDescription), nameof(ShowRelationFilter), nameof(ShowTypeFilter),
                     nameof(ShowPhotosPointer), nameof(ShowBulkSelect), nameof(IsPossible), nameof(EmptyTitle), nameof(EmptyHint) }) OnPropertyChanged(p);
        NotifyView();
        if (!_initialised) return;
        CloseDetail();
        ResetFilters();
        RebuildSortOptions(value?.Category);
        _ = ApplyFiltersAsync();
    }

    partial void OnSearchTextChanged(string value) { FilterChanged(); Debounce(); }
    partial void OnFolderTextChanged(string value) { FilterChanged(); Debounce(); }
    partial void OnSelectedTypeChanged(Option<FileCategory?> value) { FilterChanged(); _ = ApplyFiltersAsync(); }
    partial void OnSelectedRelationChanged(Option<RelationClass?> value) { FilterChanged(); _ = ApplyFiltersAsync(); }
    partial void OnSelectedSizeChanged(Option<long> value) { FilterChanged(); _ = ApplyFiltersAsync(); }
    partial void OnSelectedSortChanged(Option<GroupSortKey>? value)
    {
        if (value == null || _suppressSort) return;
        _suppressSort = true; SortDescending = GroupFilterState.DefaultDescending(value.Value); _suppressSort = false;
        _ = ApplyFiltersAsync();
    }
    partial void OnSortDescendingChanged(bool value) { if (!_suppressSort) _ = ApplyFiltersAsync(); }
    private bool _suppressSort;

    private void FilterChanged() { OnPropertyChanged(nameof(HasFilters)); OnPropertyChanged(nameof(EmptyTitle)); OnPropertyChanged(nameof(EmptyHint)); }

    private void NotifyView()
    {
        foreach (var p in new[] { nameof(IsDetailOpen), nameof(ShowOverview), nameof(ShowList), nameof(ShowDetail), nameof(ShowChrome), nameof(ShowSelectionBar), nameof(ShowHeader) }) OnPropertyChanged(p);
    }

    private void Debounce()
    {
        _debounce?.Cancel();
        var cts = _debounce = new CancellationTokenSource();
        _ = Task.Delay(300, cts.Token).ContinueWith(t =>
        {
            if (t.IsCanceled) return;
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(new Action(() => _ = ApplyFiltersAsync()));
        }, TaskScheduler.Default);
    }

    private void RebuildSortOptions(ResultCategory? c)
    {
        var keys = new List<GroupSortKey> { GroupSortKey.Recoverable, GroupSortKey.FileCount, GroupSortKey.Name };
        if (c == null || ResultCategories.ShowsScoreSort(c.Value)) keys.Add(GroupSortKey.BestScore);
        SortOptions = keys.Select(k => new Option<GroupSortKey>(GroupFilterState.SortLabel(k), k)).ToArray();
        OnPropertyChanged(nameof(SortOptions));
        _suppressSort = true;
        SelectedSort = SortOptions[0]; SortDescending = true;
        _suppressSort = false;
    }

    private void ResetFilters()
    {
        _suppressSort = true;
        SearchText = ""; FolderText = ""; SelectedType = TypeOptions[0]; SelectedRelation = RelationOptions[0]; SelectedSize = SizeOptions[0];
        _suppressSort = false;
        _debounce?.Cancel();
    }

    public void ClearFilters()
    {
        ResetFilters(); FilterChanged(); _ = ApplyFiltersAsync();
    }

    public GroupFilterState Filter() => new()
    {
        Search = SearchText ?? "", Folder = FolderText ?? "", FileType = SelectedType?.Value, Relation = ShowRelationFilter ? SelectedRelation?.Value : null,
        MinRecoverableBytes = SelectedSize?.Value ?? 0, Sort = SelectedSort?.Value ?? GroupSortKey.Recoverable, Descending = SortDescending
    };

    // ---------------- loading ----------------
    public async Task ReloadAsync()
    {
        _loadCts.Cancel();
        var cts = _loadCts = new CancellationTokenSource();
        int gen = ++_gen;
        long scan = AppState.CurrentScanId;
        if (scan == 0 || AppState.Services == null)
        {
            Catalog = null; HasScan = false; Tabs.Clear(); Cards.Clear(); Rows = Array.Empty<GroupRowViewModel>(); IsLoading = false; return;
        }
        IsLoading = true; Error = null;
        try
        {
            var cat = await ResultsCatalog.LoadAsync(scan, cts.Token);
            if (gen != _gen) return;
            Catalog = cat; HasScan = true;
            BuildTabs(cat);
            BuildOverview(cat);
            await ApplyFiltersAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (gen == _gen) Error = "Could not load the results: " + ex.Message; }
        finally { if (gen == _gen) IsLoading = false; }
    }

    private void BuildTabs(ResultsCatalog cat)
    {
        var keep = SelectedTab?.Category;
        if (_pendingKey != null) { keep = ResultCategories.FromKey(_pendingKey); _pendingKey = null; }
        Tabs.Clear();
        Tabs.Add(new CategoryTab(null, "results", "Overview", "", cat.TotalGroups.ToString("N0"), UiFormat.Bytes(cat.TotalReclaim), "What this scan found.", cat.TotalGroups));
        foreach (var c in ResultCategories.All)
        {
            var s = cat.Stat(c);
            Tabs.Add(new CategoryTab(c, ResultCategories.Key(c), ResultCategories.Title(c), ResultCategories.Glyph(c), s.Groups.ToString("N0"),
                s.Groups == 0 ? "none" : UiFormat.Bytes(s.ReclaimBytes), ResultCategories.Description(c), s.Groups));
        }
        SelectedTab = Tabs.FirstOrDefault(t => t.Category == keep) ?? Tabs[0];
    }

    private void BuildOverview(ResultsCatalog cat)
    {
        Cards.Clear();
        foreach (var t in Tabs.Where(t => t.Category != null)) Cards.Add(new OverviewCard(t, cat.Stat(t.Category!.Value).Files, t.Groups > 0));
        TotalRecoverText = cat.TotalGroups == 0 ? "Nothing to recover" : UiFormat.Bytes(cat.TotalReclaim);
        OverviewHeadline = cat.TotalGroups == 0 ? "No duplicates were found" : $"You could recover {UiFormat.Bytes(cat.TotalReclaim)}";
        OverviewSub = cat.TotalGroups == 0
            ? "Nothing in the scanned folders was a copy of something else. Nothing is selected and nothing was changed."
            : $"{cat.TotalGroups:N0} group{(cat.TotalGroups == 1 ? "" : "s")} of related files, {cat.TotalFiles:N0} files in all. Recoverable space is what the other copies take up if you keep one copy per group. Nothing is selected and nothing has been changed.";
        var scan = cat.Scan;
        ScanLine = scan == null ? "" : $"Scan of {scan.Files:N0} files ({UiFormat.Bytes(scan.Bytes)}) · {UiFormat.Date(scan.FinishedUtc ?? scan.StartedUtc)}";
        ReportText = cat.Report == null ? "" : Pages.ScanReportText.Build(cat.Report);
    }

    public async Task ApplyFiltersAsync()
    {
        if (Catalog == null || Category == null) { Rows = Array.Empty<GroupRowViewModel>(); ListSummary = ""; return; }
        _filterCts.Cancel();
        var cts = _filterCts = new CancellationTokenSource();
        int gen = ++_filterGen; var ct = cts.Token;
        var f = Filter(); var cat = Catalog; var category = Category.Value;
        IsFiltering = true;
        try
        {
            var (list, rows) = await Task.Run(async () =>
            {
                HashSet<long>? ids = null;
                if (f.NeedsPathLookup)
                {
                    ids = new HashSet<long>();
                    var s = f.Search.Trim(); var fo = f.Folder.Trim();
                    HashSet<long>? a = s.Length > 0 ? await ResultsCatalog.PathMatchesAsync(cat.ScanId, s, ct) : null;
                    HashSet<long>? b = fo.Length > 0 ? await ResultsCatalog.PathMatchesAsync(cat.ScanId, fo, ct) : null;
                    if (a != null && b != null) { a.IntersectWith(b); ids = a; }
                    else ids = a ?? b ?? ids;
                    // search text may also match a group title: the folder text must match a path, so intersect only when both are set
                }
                var l = GroupFiltering.Apply(cat.All, category, f, ids);
                ct.ThrowIfCancellationRequested();
                return (l, l.Select(g => new GroupRowViewModel(g)).ToList());
            }, ct);
            if (gen != _filterGen) return;
            _filtered = list;
            RowPreviewLoader.Reset();
            Rows = rows;
            SelectedRow = null;
            long rec = list.Sum(g => g.ReclaimableBytes);
            ListSummary = list.Count == 0 ? "No groups" : $"{list.Count:N0} group{(list.Count == 1 ? "" : "s")} · {UiFormat.Bytes(rec)} recoverable";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (gen == _filterGen) Error = "Could not filter the results: " + ex.Message; }
        finally { if (gen == _filterGen) IsFiltering = false; }
    }

    // ---------------- navigation ----------------
    public void Select(string? key)
    {
        if (Tabs.Count == 0) { _pendingKey = key; return; }        // the scan is still loading: remembered by BuildTabs
        var c = ResultCategories.FromKey(key);
        var tab = Tabs.FirstOrDefault(t => t.Category == c);
        if (tab != null && !ReferenceEquals(tab, SelectedTab)) SelectedTab = tab;
        else if (tab != null) CloseDetail();
    }
    private string? _pendingKey;

    public async Task OpenGroupAsync(GroupRowViewModel row)
    {
        int gen = ++_detailGen;
        _detailIndex = Rows.ToList().IndexOf(row);
        UpdateDetailPosition();
        var old = Detail; IsDetailLoading = true;
        try
        {
            var g = await GroupCache.GetAsync(row.Id);
            if (gen != _detailGen) return;
            if (g == null) { IsDetailLoading = false; return; }
            var d = new GroupDetailViewModel(g, Selection, DecisionStore.Shared);
            Detail = d; old?.Dispose(); SelectedRow = row;
            IsDetailLoading = false;
            _ = d.InitAsync();
        }
        catch (Exception ex) { if (gen == _detailGen) { Error = "Could not open the group: " + ex.Message; IsDetailLoading = false; } }
    }

    private void UpdateDetailPosition()
    {
        DetailPosition = _detailIndex < 0 ? "" : $"Group {_detailIndex + 1:N0} of {Rows.Count:N0}";
        OnPropertyChanged(nameof(HasDetailPrev)); OnPropertyChanged(nameof(HasDetailNext));
    }

    public Task OpenNextAsync(int delta)
    {
        int i = _detailIndex + delta;
        if (i < 0 || i >= Rows.Count) return Task.CompletedTask;
        return OpenGroupAsync(Rows[i]);
    }

    public void CloseDetail()
    {
        _detailGen++;
        var d = Detail; Detail = null; IsDetailLoading = false; d?.Dispose();
        _detailIndex = -1;
    }

    private void OnDecisionChanged(long id)
    {
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
        {
            foreach (var r in Rows) if (id == 0 || r.Id == id) r.IsDecided = DecisionStore.Shared.IsDecided(r.Id);
        }));
    }

    /// <summary>Called by the page when AppState.ResultsChanged fires (new scan, or files moved or restored).</summary>
    public async Task OnResultsChangedAsync()
    {
        GroupCache.Clear(); AssessmentCache.Clear(); RowPreviewLoader.Reset();
        Selection.Clear(); DecisionStore.Shared.Clear();
        CloseDetail();
        await ReloadAsync();
    }

    // ---------------- selection bar ----------------
    private void UpdateSelectionBar()
    {
        SelectedCount = Selection.Count;
        SelectionText = Selection.Count == 0 ? "Nothing selected"
            : $"{Selection.Count:N0} file{(Selection.Count == 1 ? "" : "s")} selected · {UiFormat.Bytes(Selection.TotalBytes)} to move";
        int full = Selection.FullySelectedGroups().Count;
        SelectionWarning = full == 0 ? "" :
            $"In {full} group{(full == 1 ? "" : "s")} every file is selected, so no copy would stay in place.";
        OnPropertyChanged(nameof(HasSelection)); OnPropertyChanged(nameof(HasSelectionWarning)); OnPropertyChanged(nameof(ShowSelectionBar));
    }

    public void ClearSelection() => Selection.Clear();
    public void ShowToast(string text, bool error = false, long? undoOpId = null) { ToastIsError = error; ToastText = text; UndoOpId = undoOpId; }
    public void DismissToast() { ToastText = null; UndoOpId = null; }

    // ---------------- bulk select (explicit, confirmed in the page) ----------------
    /// <summary>
    /// Ticks every file except the keeper in every group of the current list. The keeper is the user's choice, else the scan's suggestion.
    /// Only fills checkboxes. Not offered for possible matches.
    /// </summary>
    public async Task<(int Files, int Groups)> SelectOthersInAllAsync()
    {
        IsBusy = true; BusyText = "Selecting copies (checkboxes only)...";
        try
        {
            var ids = _filtered.Select(g => g.Id).ToList(); var store = AppState.Services.Store;
            var items = await Task.Run(() =>
            {
                var res = new List<SelectedFile>();
                foreach (var id in ids)
                {
                    var g = store.LoadGroup(id); if (g == null) continue;
                    var choice = DecisionStore.Shared.Get(id);
                    if (choice?.KeepAll == true) continue;
                    var exist = g.Members.Where(m => File.Exists(m.File.Path)).ToList();
                    var d = new GroupDecision(id, g.Members.Select(m => m.File.Path), g.Members.FirstOrDefault(m => m.IsSuggestedKeeper)?.File.Path, null, choice);
                    foreach (var m in g.Members.Where(m => exist.Contains(m) && d.CanSelect(m.File.Path)))
                        res.Add(new SelectedFile(m.File.Path, g.Kind, m.File.Size, g.Id, exist.Count));
                }
                return res;
            });
            Selection.AddRange(items);
            return (items.Count, ids.Count);
        }
        finally { IsBusy = false; BusyText = ""; }
    }

    // ---------------- CSV ----------------
    public async Task<int> ExportCsvAsync(string path)
    {
        IsBusy = true; BusyText = "Exporting...";
        try
        {
            var ids = _filtered.Select(g => g.Id).ToList(); var store = AppState.Services.Store;
            return await Task.Run(() =>
            {
                int rows = 0;
                using var w = CsvWriter.Create(path);
                CsvWriter.WriteRow(w, new[] { "Group", "Kind", "Summary", "Possible match (not confirmed)", "Reclaimable bytes", "Path", "Name", "Folder", "Size bytes", "Extension",
                    "Modified (UTC)", "Created (UTC)", "Width", "Height", "Duration ms", "SHA-256", "Suggested keeper", "Relation", "Method" });
                foreach (var id in ids)
                {
                    var g = store.LoadGroup(id); if (g == null) continue;
                    foreach (var m in g.Members)
                    {
                        var f = m.File;
                        CsvWriter.WriteRow(w, new[]
                        {
                            g.Id.ToString(), g.Kind.ToString(), g.Summary, g.NeedsReview ? "yes" : "no", g.ReclaimableBytes.ToString(),
                            f.Path, f.Name, f.Folder, f.Size.ToString(), f.Extension, f.ModifiedUtc.ToString("yyyy-MM-dd HH:mm:ss"), f.CreatedUtc.ToString("yyyy-MM-dd HH:mm:ss"),
                            f.Meta?.Width?.ToString(), f.Meta?.Height?.ToString(), f.Meta?.DurationMs?.ToString(), f.Sha256, m.IsSuggestedKeeper ? "yes" : "", m.Relation, m.Method
                        });
                        rows++;
                    }
                }
                return rows;
            });
        }
        finally { IsBusy = false; BusyText = ""; }
    }

    public void Dispose()
    {
        _loadCts.Cancel(); _filterCts.Cancel(); _debounce?.Cancel();
        Selection.Changed -= UpdateSelectionBar;
        DecisionStore.Shared.GroupChanged -= OnDecisionChanged;
        Detail?.Dispose();
    }
}
