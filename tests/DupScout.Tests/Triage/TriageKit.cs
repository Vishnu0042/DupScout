using DupScout.Core.Triage;
using DupScout.Tests.Engine;

namespace DupScout.Tests.Triage;

/// <summary>Scratch source + destinations + database for one triage test. Everything lives under the test's own temp folder.</summary>
public sealed class TriageKit : IDisposable
{
    public TestEnv Env { get; } = new();
    public TriageStore Store { get; }
    public string Source => Env.Files;
    public string Out => Path.Combine(Env.Root, "sorted");
    private readonly List<TriageSession> _open = new();
    public List<string> Notices { get; } = new();
    public List<UndoBlocked> Blocked { get; } = new();

    public TriageKit() => Store = new TriageStore(Env.Db);

    public TriageConfig Config(params string[] folders)
    {
        var c = new TriageConfig();
        foreach (var f in folders.Length == 0 ? new[] { "A", "B" } : folders)
            c.Destinations.Add(new TriageDestination { Id = Path.GetFileName(f), Name = Path.GetFileName(f), Folder = Path.IsPathFullyQualified(f) ? f : Path.Combine(Out, f), Key = Bindings.NextFreeKey(c) });
        return c;
    }

    public string Dest(string name, string? file = null) => file == null ? Path.Combine(Out, name) : Path.Combine(Out, name, file);

    public async Task<TriageSession> Start(TriageConfig? config = null)
    {
        var id = TriageSession.Create(Store, Source, config ?? Config());
        return await Open(id);
    }

    public async Task<TriageSession> Open(long id)
    {
        var s = new TriageSession(Store, () => Env.Quarantine, id, leaseKey: Env.Root);
        s.Notice += n => { lock (Notices) Notices.Add(n); };
        s.UndoNeedsAnswer += b => { lock (Blocked) Blocked.Add(b); };
        _open.Add(s);
        await s.Ready;
        return s;
    }

    public void Close(TriageSession s) { s.Dispose(); _open.Remove(s); }

    public void Dispose()
    {
        foreach (var s in _open) s.Dispose();
        Env.Dispose();
    }
}

internal static class TriageExtensions
{
    public static TriageItem Item(this TriageSession s, string name) => s.Items.Single(i => i.Name == name);
    public static async Task Sort(this TriageSession s, string name, string dest, ConflictPolicy? conflict = null)
    {
        Assert.True(s.Sort(s.Item(name).Id, dest, conflict), $"sort of {name} was refused");
        await s.DrainAsync();
    }
}

/// <summary>
/// The same temp folder reached through the loopback administrative share (\\localhost\C$\...): Windows treats it as another device, so a rename is
/// refused with ERROR_NOT_SAME_DEVICE and the real copy-verify-remove path runs (and, at the same time, the network-share path). A subst drive would not do
/// that: it is the same volume underneath.
/// </summary>
internal sealed class OtherVolume : IDisposable
{
    public string Folder { get; }
    private OtherVolume(string folder) => Folder = folder;
    public static OtherVolume Require(string root)
    {
        var full = Path.GetFullPath(root);
        var unc = $@"\\localhost\{full[0]}$" + full[2..];
        Skip.IfNot(Directory.Exists(unc), "the administrative share is not reachable on this machine");
        var folder = Path.Combine(unc, "other"); Directory.CreateDirectory(folder);
        return new OtherVolume(folder);
    }
    public void Dispose() { }
}
