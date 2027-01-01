using DupScout.Core.Models;

namespace DupScout.App.Results;

/// <summary>Small LRU of fully loaded groups so rows (thumbnails) and the detail pane share one database read.</summary>
internal static class GroupCache
{
    private const int Capacity = 400;
    private static readonly object Lock = new();
    private static readonly Dictionary<long, LinkedListNode<(long Id, DuplicateGroup G)>> Map = new();
    private static readonly LinkedList<(long Id, DuplicateGroup G)> Order = new();

    public static void Clear() { lock (Lock) { Map.Clear(); Order.Clear(); } }

    public static async Task<DuplicateGroup?> GetAsync(long id)
    {
        lock (Lock)
        {
            if (Map.TryGetValue(id, out var n)) { Order.Remove(n); Order.AddFirst(n); return n.Value.G; }
        }
        var store = AppState.Services?.Store;
        if (store == null) return null;
        var g = await Task.Run(() => store.LoadGroup(id)).ConfigureAwait(false);
        if (g == null) return null;
        lock (Lock)
        {
            if (!Map.ContainsKey(id))
            {
                Map[id] = Order.AddFirst((id, g));
                while (Map.Count > Capacity) { var last = Order.Last!; Order.RemoveLast(); Map.Remove(last.Value.Id); }
            }
        }
        return g;
    }
}
