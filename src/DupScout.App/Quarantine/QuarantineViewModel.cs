using System.Collections;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using DupScout.App.Controls;
using DupScout.App.Quarantine.Logic;
using DupScout.App.Results.Logic;
using DupScout.App.Services;
using DupScout.Core.Analysis;
using DupScout.Core.Models;
using DupScout.Core.Quarantine;

namespace DupScout.App.Quarantine;

/// <summary>One move (a "batch") shown as a group header in the list.</summary>
public sealed partial class BatchRow : ObservableObject
{
    public QuarantineOp Op { get; }
    public BatchRow(QuarantineOp op) { Op = op; Title = ReviewLogic.BatchTitle(op.Label, op.Id); DateText = UiFormat.Date(op.CreatedUtc); }
    public long Id => Op.Id;
    public override string ToString() => $"{Title}, {Subtitle}, {Waiting}";
    public string Title { get; }
    public string DateText { get; }
    [ObservableProperty] private int _inFolder;
    [ObservableProperty] private long _bytesInFolder;
    public string Subtitle => $"{DateText}  ·  {ReviewLogic.Plural(Op.Items, "file", "files")}" + (InFolder < Op.Items ? $"  ·  {InFolder:N0} still in the folder" : "");
    public string Waiting => InFolder > 0 ? $"{UiFormat.Bytes(BytesInFolder)} waiting" : "all put back";
    public bool CanRestore => InFolder > 0;
    partial void OnInFolderChanged(int value) { OnPropertyChanged(nameof(Subtitle)); OnPropertyChanged(nameof(Waiting)); OnPropertyChanged(nameof(CanRestore)); }
    partial void OnBytesInFolderChanged(long value) => OnPropertyChanged(nameof(Waiting));
}

public sealed class ItemRow
{
    public QuarantineItem Item { get; }
    public BatchRow Batch { get; }
    public ReviewEntry Entry { get; }
    public ItemRow(QuarantineItem i, BatchRow batch, bool reviewFileExists)
    {
        Item = i; Batch = batch;
        var state = ReviewLogic.StateOf(i.State, reviewFileExists);
        Entry = new ReviewEntry(Path.GetFileName(i.OriginalPath), i.OriginalPath, i.Size, batch.Op.CreatedUtc, state, batch.Id);
        Category = FileTypes.Classify(Path.GetExtension(i.OriginalPath).ToLowerInvariant());
        ThumbPath = state == ReviewState.InFolder ? i.QuarantinePath : state == ReviewState.Restored && !string.IsNullOrEmpty(i.RestoredPath) && !DupScout.Core.Scanning.ProtectedPaths.IsNetworkPath(i.RestoredPath) ? i.RestoredPath : null;
    }
    public long Id => Item.Id;
    public string Name => Entry.Name;
    public string OriginalPath => Item.OriginalPath;
    public string OriginalFolder => Path.GetDirectoryName(Item.OriginalPath) ?? "";
    public string ReviewPath => Item.QuarantinePath;
    public string RestoredPath => Item.RestoredPath ?? "";
    public string SizeText => UiFormat.Bytes(Item.Size);
    public string DateText => UiFormat.Date(Batch.Op.CreatedUtc);
    public FileCategory Category { get; }
    public string? ThumbPath { get; }
    public ReviewState State => Entry.State;
    public string StateText => ReviewLogic.StateText(State);
    public Severity StateKind => State switch { ReviewState.InFolder => Severity.Accent, ReviewState.Restored => Severity.Success, ReviewState.Missing => Severity.Caution, _ => Severity.Danger };
    public string StateGlyph => State switch { ReviewState.InFolder => "", ReviewState.Restored => "", ReviewState.Missing => "", _ => "" };
    public bool Restorable => State == ReviewState.InFolder;
    public string Detail => State switch
    {
        ReviewState.Restored when RestoredPath.Length > 0 => "Put back at " + RestoredPath,
        ReviewState.Missing => "This file is no longer in the review folder (it was removed there), so it cannot be put back.",
        ReviewState.NotMoved => (Item.Error ?? "The move did not finish.") + " The original stayed where it was.",
        _ => "",
    };
    public bool HasDetail => Detail.Length > 0;
    public string Automation => $"{Name}, {SizeText}, {StateText}, from {OriginalFolder}";
    public override string ToString() => Automation;        // what a screen reader calls the list row
}

internal sealed class ItemComparer : IComparer
{
    private readonly IComparer<ReviewEntry> _inner;
    public ItemComparer(ReviewSort sort) => _inner = ReviewLogic.Comparer(sort);
    public int Compare(object? x, object? y)
    {
        var a = (ItemRow)x!; var b = (ItemRow)y!;
        int c = b.Batch.Id.CompareTo(a.Batch.Id);      // newest batch first
        return c != 0 ? c : _inner.Compare(a.Entry, b.Entry);
    }
}

public sealed record SortChoice(ReviewSort Sort, string Label);

/// <summary>State of the Review folder page: batches and files with search / sort / filter, storage use and the restore flow.</summary>
public sealed partial class QuarantineViewModel : ObservableObject
{
    public List<ItemRow> Items { get; private set; } = new();
    /// <summary>Replaced (never mutated) on every reload: avoids per-item collection notifications and selection glitches.</summary>
    [ObservableProperty] private ListCollectionView _view;
    public IReadOnlyList<SortChoice> SortChoices { get; } = new[]
    {
        new SortChoice(ReviewSort.Newest, "Newest first"), new SortChoice(ReviewSort.Oldest, "Oldest first"),
        new SortChoice(ReviewSort.Largest, "Largest first"), new SortChoice(ReviewSort.Name, "Name"),
    };

    [ObservableProperty] private SortChoice _selectedSort;
    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private ReviewFilter _filter = ReviewFilter.InFolder;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _busyText = "";
    [ObservableProperty] private string _folderPath = "";
    [ObservableProperty] private string _diskUseText = "";
    [ObservableProperty] private string? _statusText;
    [ObservableProperty] private string? _statusTitle;
    [ObservableProperty] private Severity _statusSeverity = Severity.Success;
    [ObservableProperty] private int _selectedCount;
    [ObservableProperty] private int _waitingFiles;
    [ObservableProperty] private string _waitingBytesText = "0 B";
    [ObservableProperty] private int _batchCount;
    [ObservableProperty] private bool _loaded;
    [ObservableProperty] private bool _scanMissing;
    [ObservableProperty] private int _shownCount;

    public bool NotBusy => !IsBusy;
    public bool HasAny => Items.Count > 0;
    public bool ShowEmpty => Loaded && Items.Count == 0;
    public bool ShowList => Items.Count > 0;
    public bool FilteredEmpty => Loaded && Items.Count > 0 && ShownCount == 0;
    public bool HasStatus => !string.IsNullOrEmpty(StatusText);
    public bool CanRestoreSelected => SelectedCount > 0;
    public string SelectedText => $"{SelectedCount:N0} selected";
    public string FilterEmptyHint => Filter == ReviewFilter.InFolder && !string.IsNullOrWhiteSpace(SearchText) ? "No file in the review folder matches your search."
        : Filter == ReviewFilter.InFolder ? "Nothing is waiting in the review folder right now. Choose \"All\" to see files you already put back."
        : "Nothing matches this view.";

    public bool FilterInFolder { get => Filter == ReviewFilter.InFolder; set { if (value) Filter = ReviewFilter.InFolder; } }
    public bool FilterRestored { get => Filter == ReviewFilter.Restored; set { if (value) Filter = ReviewFilter.Restored; } }
    public bool FilterProblems { get => Filter == ReviewFilter.Problems; set { if (value) Filter = ReviewFilter.Problems; } }
    public bool FilterAll { get => Filter == ReviewFilter.All; set { if (value) Filter = ReviewFilter.All; } }

    private int _gen;
    private CancellationTokenSource? _sizeCts;
    private readonly System.Windows.Threading.DispatcherTimer _searchTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };

    public QuarantineViewModel()
    {
        _selectedSort = SortChoices[0];
        _view = MakeView(Items);
        _searchTimer.Tick += (_, _) => { _searchTimer.Stop(); Refilter(); };
    }

    partial void OnIsBusyChanged(bool value) => OnPropertyChanged(nameof(NotBusy));
    partial void OnStatusTextChanged(string? value) => OnPropertyChanged(nameof(HasStatus));
    partial void OnSelectedCountChanged(int value) { OnPropertyChanged(nameof(CanRestoreSelected)); OnPropertyChanged(nameof(SelectedText)); }
    private ListCollectionView MakeView(List<ItemRow> items)
    {
        var v = new ListCollectionView(items) { Filter = o => o is ItemRow r && ReviewLogic.Passes(r.Entry, Filter, SearchText), CustomSort = new ItemComparer(SelectedSort.Sort) };
        v.GroupDescriptions.Add(new PropertyGroupDescription(nameof(ItemRow.Batch)));
        return v;
    }

    partial void OnSelectedSortChanged(SortChoice value) { View.CustomSort = new ItemComparer(value.Sort); }
    partial void OnSearchTextChanged(string value) { _searchTimer.Stop(); _searchTimer.Start(); }
    partial void OnLoadedChanged(bool value) { OnPropertyChanged(nameof(ShowEmpty)); OnPropertyChanged(nameof(FilteredEmpty)); }
    partial void OnShownCountChanged(int value) => OnPropertyChanged(nameof(FilteredEmpty));
    partial void OnFilterChanged(ReviewFilter value)
    {
        foreach (var n in new[] { nameof(FilterInFolder), nameof(FilterRestored), nameof(FilterProblems), nameof(FilterAll), nameof(FilterEmptyHint) }) OnPropertyChanged(n);
        Refilter();
    }

    private void Refilter()
    {
        View.Refresh();
        ShownCount = Items.Count(r => ReviewLogic.Passes(r.Entry, Filter, SearchText));
        OnPropertyChanged(nameof(FilterEmptyHint));
    }

    public void SetStatus(string text, Severity severity = Severity.Success, string? title = null) { StatusSeverity = severity; StatusTitle = title ?? ""; StatusText = text; }
    public void DismissStatus() => StatusText = null;

    public async Task ReloadAsync()
    {
        var svc = AppState.Services?.Quarantine;
        ScanMissing = AppState.CurrentScanId == 0;
        if (svc == null) return;
        int gen = ++_gen;
        FolderPath = svc.Root;
        try
        {
            var (batches, rows) = await Task.Run(() =>
            {
                var ops = svc.ListOps().Where(o => o.Kind == "Move").ToList();
                var bl = new List<BatchRow>(); var il = new List<ItemRow>();
                foreach (var op in ops)
                {
                    var b = new BatchRow(op); bl.Add(b);
                    foreach (var it in svc.GetItems(op.Id).Where(i => i.State != "Pending"))
                        il.Add(new ItemRow(it, b, it.State != "Moved" || svc.Holds(it.QuarantinePath)));
                }
                foreach (var b in bl) { var mine = il.Where(r => r.Batch == b && r.State == ReviewState.InFolder).ToList(); b.InFolder = mine.Count; b.BytesInFolder = mine.Sum(r => r.Item.Size); }
                return (bl, il);
            });
            if (gen != _gen) return;
            Items = rows; View = MakeView(rows);
            var waiting = rows.Where(r => r.State == ReviewState.InFolder).ToList();
            WaitingFiles = waiting.Count; WaitingBytesText = UiFormat.Bytes(waiting.Sum(r => r.Item.Size)); BatchCount = batches.Count(b => b.InFolder > 0);
            foreach (var n in new[] { nameof(HasAny), nameof(ShowEmpty), nameof(ShowList) }) OnPropertyChanged(n);
            SelectedCount = 0;
            Loaded = true;
            Refilter();
        }
        catch (Exception ex) { SetStatus("Could not read the history of moves: " + ex.Message, Severity.Caution, "Something went wrong"); Loaded = true; }
        _ = ComputeFolderSizeAsync(svc.Root);
    }

    private async Task ComputeFolderSizeAsync(string root)
    {
        _sizeCts?.Cancel();
        var cts = _sizeCts = new CancellationTokenSource();
        try
        {
            var (bytes, count) = await Task.Run(() =>
            {
                long b = 0; int n = 0;
                if (!Directory.Exists(root)) return (0L, 0);
                foreach (var f in new DirectoryInfo(root).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                {
                    cts.Token.ThrowIfCancellationRequested();
                    if (f.DirectoryName?.EndsWith("_manifests", StringComparison.OrdinalIgnoreCase) == true) continue;
                    b += f.Length; n++;
                }
                return (b, n);
            }, cts.Token);
            if (!cts.IsCancellationRequested)
                DiskUseText = Directory.Exists(root) ? $"{UiFormat.Bytes(bytes)} on disk in {ReviewLogic.Plural(count, "file", "files")}" : "The folder is created with the first move";
        }
        catch (OperationCanceledException) { }
        catch (Exception) { DiskUseText = ""; }
    }

    // ---------------- restore ----------------
    public async Task RestoreAsync(IReadOnlyList<QuarantineItem> items, string? alternateFolder)
    {
        var svc = AppState.Services.Quarantine;
        IsBusy = true; BusyText = "Putting files back and verifying them...";
        try
        {
            var results = new List<OpResult>();
            foreach (var g in items.GroupBy(i => i.OpId)) results.Add(await Dialogs.RestoreAsking(svc, g.Key, g.Select(i => i.Id).ToList(), alternateFolder));
            int ok = results.Sum(r => r.Succeeded), fail = results.Sum(r => r.Failed);
            var problems = results.SelectMany(r => r.Files).Where(f => f.Kind != OutcomeKind.Moved).ToList();
            // a file edited in the review folder is put back as it is now: say so, not that it matched the original
            int changed = results.SelectMany(r => r.Files).Count(f => f.Kind == OutcomeKind.Moved && f.Headline.Contains("changed"));
            string back = $"{ReviewLogic.Plural(ok, "file is", "files are")} back {(alternateFolder == null ? "in the original folders" : "in " + alternateFolder)}.";
            if (fail == 0 && changed > 0) SetStatus($"{back} {ReviewLogic.Plural(changed, "file had", "files had")} been changed in the review folder after the move, and the changed content is what was put back. Check before opening.", Severity.Caution, "Put back, with changes");
            else if (fail == 0) SetStatus(back + " Each one was checked against the original.", Severity.Success, "Put back");
            else SetStatus($"{ok:N0} put back, {fail:N0} could not be restored. " + string.Join("  ", problems.Take(2).Select(p => $"{Path.GetFileName(p.Path)}: {p.Headline}.")) + (problems.Count > 2 ? " Open the Problems view for the rest." : ""),
                Severity.Caution, "Some files could not be put back");
            AppState.RaiseResultsChanged();
            await ReloadAsync();
        }
        catch (Exception ex) { SetStatus("Restore failed: " + ex.Message, Severity.Danger, "Could not restore"); }
        finally { IsBusy = false; BusyText = ""; }
    }

    public async Task ReimportAsync()
    {
        var svc = AppState.Services.Quarantine;
        IsBusy = true; BusyText = "Reading the move records in the review folder...";
        try
        {
            int n = await Task.Run(() => svc.ReimportManifests());
            SetStatus(n == 0 ? "No new move records were found: the history is already complete." : $"Brought back the history of {ReviewLogic.Plural(n, "move", "moves")}.", Severity.Info, "History rebuilt");
            await ReloadAsync();
        }
        catch (Exception ex) { SetStatus("Could not rebuild the history: " + ex.Message, Severity.Caution, "Something went wrong"); }
        finally { IsBusy = false; BusyText = ""; }
    }
}
