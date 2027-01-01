using DupScout.Core.Models;

namespace DupScout.App.Results.Logic;

public sealed record SelectedFile(string Path, GroupKind Kind, long Size, long GroupId, int GroupMemberCount);

/// <summary>
/// The user's checkbox selection across groups. Starts empty and only ever changes through explicit user actions
/// (checkboxes or the helper buttons). UI-thread use only. Nothing here touches the file system.
/// </summary>
public sealed class SelectionState
{
    private readonly Dictionary<string, SelectedFile> _items = new(StringComparer.OrdinalIgnoreCase);

    public event Action? Changed;
    public int Count => _items.Count;
    public long TotalBytes { get; private set; }
    public IEnumerable<SelectedFile> Items => _items.Values;

    public bool Contains(string path) => _items.ContainsKey(path);

    public bool Add(SelectedFile f)
    {
        if (!_items.TryAdd(f.Path, f)) return false;
        TotalBytes += f.Size; Changed?.Invoke(); return true;
    }

    public void AddRange(IEnumerable<SelectedFile> files)
    {
        bool any = false;
        foreach (var f in files) if (_items.TryAdd(f.Path, f)) { TotalBytes += f.Size; any = true; }
        if (any) Changed?.Invoke();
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

    /// <summary>Selection in the shape QuarantineService.Plan expects.</summary>
    public List<(string Path, GroupKind Kind)> ToPlanInput() => _items.Values.Select(f => (f.Path, f.Kind)).ToList();

    /// <summary>Groups where every member is selected (nothing would stay in place). Shown as a warning, never blocked.</summary>
    public List<long> FullySelectedGroups()
    {
        return _items.Values.GroupBy(f => f.GroupId)
            .Where(g => g.Count() >= g.First().GroupMemberCount && g.First().GroupMemberCount > 0)
            .Select(g => g.Key).ToList();
    }

    /// <summary>
    /// Items to check for "select all except the keeper": every member except the keeper (the first flagged one,
    /// or the first member when none is flagged). Members that cannot be selected (e.g. missing on disk) are skipped.
    /// </summary>
    public static List<T> AllExceptKeeper<T>(IReadOnlyList<T> members, Func<T, bool> isKeeper, Func<T, bool>? selectable = null)
    {
        var result = new List<T>();
        if (members.Count == 0) return result;
        int keeper = -1;
        for (int i = 0; i < members.Count; i++) if (isKeeper(members[i])) { keeper = i; break; }
        if (keeper < 0) keeper = 0;
        for (int i = 0; i < members.Count; i++)
        {
            if (i == keeper) continue;
            if (selectable != null && !selectable(members[i])) continue;
            result.Add(members[i]);
        }
        return result;
    }
}
