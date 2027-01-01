using DupScout.Core.Models;

namespace DupScout.App.RefSearch.Logic;

public sealed record RefSelected(string Path, GroupKind Kind, long Size);

/// <summary>
/// The user's ticked matches. Starts empty and changes only through explicit user actions (checkbox, "tick all in this group").
/// UI-thread use only. Nothing here touches the file system.
/// </summary>
public sealed class RefSelection
{
    private readonly Dictionary<string, RefSelected> _items = new(StringComparer.OrdinalIgnoreCase);
    public event Action? Changed;
    public int Count => _items.Count;
    public long TotalBytes { get; private set; }
    public IEnumerable<RefSelected> Items => _items.Values;
    public bool Contains(string path) => _items.ContainsKey(path);

    public bool Add(RefSelected f)
    {
        if (!_items.TryAdd(f.Path, f)) return false;
        TotalBytes += f.Size; Changed?.Invoke(); return true;
    }

    public bool Remove(string path)
    {
        if (!_items.Remove(path, out var f)) return false;
        TotalBytes -= f.Size; Changed?.Invoke(); return true;
    }

    public void RemoveRange(IEnumerable<string> paths)
    {
        bool any = false;
        foreach (var p in paths) if (_items.Remove(p, out var f)) { TotalBytes -= f.Size; any = true; }
        if (any) Changed?.Invoke();
    }

    public void Clear()
    {
        if (_items.Count == 0) return;
        _items.Clear(); TotalBytes = 0; Changed?.Invoke();
    }
}
