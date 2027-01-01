using CommunityToolkit.Mvvm.ComponentModel;

namespace DupScout.App.Photos;

/// <summary>The photos the user has ticked, across every section of the page (by path). Selecting never changes a photo; it only feeds "show in Explorer", "find similar" and "add to album".</summary>
public sealed class PhotoSelection
{
    private readonly HashSet<string> _paths = new(StringComparer.OrdinalIgnoreCase);
    public event Action? Changed;
    public int Count => _paths.Count;
    public IReadOnlyCollection<string> Paths => _paths;
    public bool Contains(string path) => _paths.Contains(path);
    public void Set(string path, bool on) { if (on ? _paths.Add(path) : _paths.Remove(path)) Changed?.Invoke(); }
    public void Toggle(string path) => Set(path, !_paths.Contains(path));
    public void Only(string path) { _paths.Clear(); _paths.Add(path); Changed?.Invoke(); }
    public void Clear() { if (_paths.Count == 0) return; _paths.Clear(); Changed?.Invoke(); }
}

/// <summary>One tile of a photo grid.</summary>
public sealed partial class PhotoCard : ObservableObject
{
    public PhotoCard(string path, string caption = "", string badge = "", long id = 0, string qualityBadge = "", string qualityTip = "") { Path = path; Caption = caption; Badge = badge; Id = id; QualityBadge = qualityBadge; QualityTip = qualityTip; }
    /// <summary>Why the photo is listed by the quality filter ("Blurry", "Too dark, Over-exposed", "Marked fine"), and the numbers behind it for the tooltip. Empty = no badge.</summary>
    public string QualityBadge { get; }
    public string QualityTip { get; }
    public bool HasQualityBadge => QualityBadge.Length > 0;
    public long Id { get; }
    public string Path { get; }
    public string Caption { get; }
    public string Badge { get; }
    public string Name => System.IO.Path.GetFileName(Path);
    public bool HasBadge => Badge.Length > 0;
    public bool HasCaption => Caption.Length > 0;
    public string Automation => (Caption.Length > 0 ? Name + ", " + Caption : Name) + (QualityBadge.Length > 0 ? ", " + QualityBadge : "");
    public PhotoSelection? Selection { get; set; }
    [ObservableProperty] private bool _isSelected;

    partial void OnIsSelectedChanged(bool value) => Selection?.Set(Path, value);
    /// <summary>Follows the shared selection without writing back to it.</summary>
    public void Sync(bool on) { var s = Selection; Selection = null; IsSelected = on; Selection = s; }
}

/// <summary>A grid row: the tiles that sit side by side (rows are what the list virtualises).</summary>
public sealed record PhotoRow(IReadOnlyList<PhotoCard> Items);

public sealed record CollectionVm(long Id, string Name, string Kind, int Items)
{
    public string Count => Items == 1 ? "1 photo" : $"{Items:N0} photos";
    public string Glyph => Kind == "album" ? "" : "";
    public string KindText => Kind == "album" ? "Album" : "Label";
}
