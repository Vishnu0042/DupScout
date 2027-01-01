using DupScout.Core.Models;

namespace DupScout.App.Results.Logic;

/// <summary>What the user decided about a group in this session. Only ever marks a choice: nothing here touches a file.</summary>
public sealed record GroupChoice(string? KeeperPath, bool KeepAll, IReadOnlyList<string>? Protected = null);

/// <summary>Remembers the user's decisions while the results are open (cleared when the results change).</summary>
public sealed class DecisionStore
{
    public static DecisionStore Shared { get; } = new();
    private readonly Dictionary<long, GroupChoice> _map = new();
    public event Action? Changed;
    /// <summary>Raised with the id of the group whose decision changed (0 = all of them).</summary>
    public event Action<long>? GroupChanged;
    public int Count => _map.Count;
    public GroupChoice? Get(long groupId) => _map.TryGetValue(groupId, out var c) ? c : null;
    public bool IsDecided(long groupId) => _map.ContainsKey(groupId);
    public void Set(long groupId, GroupChoice c) { _map[groupId] = c; Changed?.Invoke(); GroupChanged?.Invoke(groupId); }
    public void Remove(long groupId) { if (_map.Remove(groupId)) { Changed?.Invoke(); GroupChanged?.Invoke(groupId); } }
    public void Clear() { if (_map.Count == 0) return; _map.Clear(); Changed?.Invoke(); GroupChanged?.Invoke(0); }
}

/// <summary>
/// Who keeps what inside one group. The keeper is the user's choice, else DupScout's recommendation, else the scan's suggestion, else the first copy.
/// Nothing is ever selected for removal by this class on its own; callers select only after an explicit click.
/// The keeper can never be selected (that is what makes "select all in group" safe).
/// </summary>
public sealed class GroupDecision
{
    private readonly List<string> _paths;
    private readonly HashSet<string> _missing = new(StringComparer.OrdinalIgnoreCase);

    public long GroupId { get; }
    public string? RecommendedPath { get; set; }
    public string? SuggestedPath { get; }
    public string? UserKeeper { get; private set; }
    public bool KeepAll { get; private set; }

    public GroupDecision(long groupId, IEnumerable<string> memberPaths, string? suggestedPath, string? recommendedPath = null, GroupChoice? restored = null)
    {
        GroupId = groupId; _paths = memberPaths.ToList(); SuggestedPath = suggestedPath; RecommendedPath = recommendedPath;
        if (restored != null)
        {
            UserKeeper = restored.KeeperPath; KeepAll = restored.KeepAll;
            foreach (var p in restored.Protected ?? Array.Empty<string>()) _protected.Add(p);
        }
    }

    private readonly HashSet<string> _protected = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Copies the user said to keep as well ("keep both"): they are never offered for the review folder.</summary>
    public IReadOnlyCollection<string> Protected => _protected;
    public bool IsProtected(string path) => _protected.Contains(path);
    public void Protect(string path) { _protected.Add(path); }

    public IReadOnlyList<string> Paths => _paths;
    public void MarkMissing(string path) => _missing.Add(path);
    public bool Exists(string path) => !_missing.Contains(path);

    private static bool Same(string? a, string? b) => a != null && b != null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>Null when the user keeps everything.</summary>
    public string? EffectiveKeeper
    {
        get
        {
            if (KeepAll) return null;
            foreach (var cand in new[] { UserKeeper, RecommendedPath, SuggestedPath })
                if (cand != null && _paths.Any(p => Same(p, cand))) return _paths.First(p => Same(p, cand));
            return _paths.FirstOrDefault();
        }
    }

    public bool IsKeeper(string path) => Same(EffectiveKeeper, path);
    public bool IsUserChoice(string path) => Same(UserKeeper, path) && !KeepAll;
    public bool IsDecided => UserKeeper != null || KeepAll || _protected.Count > 0;

    /// <summary>"Keep this one instead": changes the keeper. Does not select anything.</summary>
    public void OverrideKeeper(string path) { UserKeeper = path; KeepAll = false; _protected.Remove(path); }

    /// <summary>"Keep all": no copy in this group is offered for removal.</summary>
    public void KeepEverything() { KeepAll = true; UserKeeper = null; _protected.Clear(); }

    public void ClearChoice() { UserKeeper = null; KeepAll = false; _protected.Clear(); }

    public GroupChoice? ToChoice() => IsDecided ? new GroupChoice(UserKeeper, KeepAll, _protected.ToList()) : null;

    /// <summary>A copy may be ticked for the review folder only if it exists, is not the keeper and was not marked "keep both".</summary>
    public bool CanSelect(string path) => Exists(path) && !IsKeeper(path) && !IsProtected(path);

    /// <summary>The paths "Select the others" ticks: every existing copy except the keeper. Empty when the user keeps everything.</summary>
    public List<string> OthersToSelect() =>
        KeepAll ? new List<string>() : _paths.Where(CanSelect).ToList();
}

/// <summary>Selection helpers that enforce the keeper rule. Used by the decision view and its keyboard handling.</summary>
public static class GroupSelection
{
    public static SelectedFile ToSelected(GroupDecision d, GroupKind kind, string path, long size) =>
        new(path, kind, size, d.GroupId, d.Paths.Count(d.Exists));

    /// <summary>Space: toggles one copy. The keeper cannot be ticked. Returns whether it is now selected.</summary>
    public static bool Toggle(SelectionState sel, GroupDecision d, GroupKind kind, string path, long size)
    {
        if (sel.Contains(path)) { sel.Remove(path); return false; }
        if (!d.CanSelect(path)) return false;
        sel.Add(ToSelected(d, kind, path, size)); return true;
    }

    /// <summary>The explicit "Select the others for the review folder" click (also Ctrl+A inside a group): ticks everything except the keeper.</summary>
    public static int SelectOthers(SelectionState sel, GroupDecision d, GroupKind kind, Func<string, long> sizeOf)
    {
        var keeper = d.EffectiveKeeper;
        if (keeper != null) sel.Remove(keeper);
        var add = d.OthersToSelect().Select(p => ToSelected(d, kind, p, sizeOf(p))).ToList();
        sel.AddRange(add);
        return add.Count;
    }

    /// <summary>After the keeper changes: the new keeper is un-ticked; nothing else is ticked or un-ticked.</summary>
    public static void AfterKeeperChanged(SelectionState sel, GroupDecision d)
    {
        var k = d.EffectiveKeeper;
        if (k != null) sel.Remove(k);
        if (d.KeepAll) sel.RemoveRange(d.Paths);
        sel.RemoveRange(d.Protected);
    }

    public static void ClearGroup(SelectionState sel, GroupDecision d) => sel.RemoveRange(d.Paths);
}
