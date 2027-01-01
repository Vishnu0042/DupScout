using CommunityToolkit.Mvvm.ComponentModel;
using DupScout.App.Controls;
using DupScout.App.Results.Logic;
using DupScout.Core.Models;
using DupScout.Core.Storage;

namespace DupScout.App.Results;

/// <summary>One group in the (virtualised) results list. Cheap to create: the thumbnails are looked up only when the row is first shown.</summary>
public sealed partial class GroupRowViewModel : ObservableObject
{
    public GroupSummary Summary { get; }
    public long Id => Summary.Id;
    public FileCategory Category => Summary.Category;
    public GroupKind Kind => Summary.Kind;
    public bool NeedsReview => Summary.NeedsReview;
    public string Title => string.IsNullOrWhiteSpace(Summary.Title) ? $"Group {Summary.Id}" : Summary.Title;
    public string FilesText => $"{Summary.MemberCount} files";
    public string RecoverText => Summary.ReclaimableBytes <= 0 ? "Nothing to recover" : UiFormat.Bytes(Summary.ReclaimableBytes);
    public string TypeText => UiFormat.CategoryName(Summary.Category) switch { "Images" => "Photos", var s => s };
    public string TypeGlyph => ThumbnailImage.GlyphFor(Summary.Category);
    public IReadOnlyList<string> Chips { get; }
    public bool HasChips => Chips.Count > 0;
    public string AutomationName =>
        $"{Title}, {Summary.MemberCount} files, {RecoverText} recoverable{(NeedsReview ? ", possible match, not confirmed" : "")}{(IsDecided ? ", you decided" : "")}";

    private string? _thumbPath;
    [ObservableProperty] private long? _thumbDurationMs;
    [ObservableProperty] private IReadOnlyList<string> _otherThumbs = Array.Empty<string>();
    [ObservableProperty] private string _totalText = "";
    [ObservableProperty] private bool _isDecided;
    [ObservableProperty] private bool _isChecked;

    private bool _requested;

    public GroupRowViewModel(GroupSummary s)
    {
        Summary = s;
        Chips = RelationInfo.Chips(s.Summary);
        IsDecided = DecisionStore.Shared.IsDecided(s.Id);
    }

    /// <summary>Path of the keeper's file for the thumbnail. The first read (the template binding) queues the lookup.</summary>
    public string? ThumbPath
    {
        get
        {
            if (!_requested) { _requested = true; RowPreviewLoader.Request(this); }
            return _thumbPath;
        }
    }

    internal void CancelRequest() => _requested = false;

    internal void Fill(DuplicateGroup g)
    {
        var keeper = g.Members.FirstOrDefault(m => m.IsSuggestedKeeper) ?? g.Members.FirstOrDefault();
        if (keeper == null) return;
        _thumbPath = keeper.File.Path; ThumbDurationMs = keeper.File.Meta?.DurationMs;
        OnPropertyChanged(nameof(ThumbPath));
        OtherThumbs = g.Members.Where(m => !ReferenceEquals(m, keeper)).Take(3).Select(m => m.File.Path).ToList();
        TotalText = UiFormat.Bytes(g.Members.Sum(m => m.File.Size)) + " total";
    }
}

/// <summary>
/// Looks up the keeper thumbnail path and a few other members for rows that scrolled into view. Newest request first (what the user
/// is looking at now), at most 80 waiting; a row that scrolled away before its turn is dropped and simply asks again if it comes back.
/// </summary>
internal static class RowPreviewLoader
{
    private const int MaxPending = 80;
    private static readonly object Lock = new();
    private static readonly LinkedList<GroupRowViewModel> Pending = new();
    private static int _workers;

    public static void Request(GroupRowViewModel row)
    {
        lock (Lock)
        {
            Pending.AddFirst(row);
            while (Pending.Count > MaxPending) { Pending.Last!.Value.CancelRequest(); Pending.RemoveLast(); }
            while (_workers < 2) { _workers++; _ = Task.Run(Work); }
        }
    }

    public static void Reset() { lock (Lock) { foreach (var r in Pending) r.CancelRequest(); Pending.Clear(); } }

    private static async Task Work()
    {
        try
        {
            while (true)
            {
                GroupRowViewModel? row;
                lock (Lock) { row = Pending.First?.Value; if (row != null) Pending.RemoveFirst(); else { _workers--; return; } }
                try
                {
                    var g = await GroupCache.GetAsync(row.Id).ConfigureAwait(false);
                    if (g != null) System.Windows.Application.Current?.Dispatcher.BeginInvoke(new Action(() => row.Fill(g)), System.Windows.Threading.DispatcherPriority.Background);
                }
                catch { row.CancelRequest(); }
            }
        }
        catch { lock (Lock) _workers = Math.Max(0, _workers - 1); }
    }
}
