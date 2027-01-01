using System.Diagnostics;
using System.Text;

namespace DupScout.Accuracy;

/// <summary>
/// Disk budget guard for the shared test-data tree: the whole tree must stay under <see cref="HardLimitBytes"/> and
/// the harness' own directories under <c>maxAddGb</c>. Sizes are measured at start and tracked as files are added.
/// </summary>
public sealed class Budget
{
    public const long HardLimitBytes = 10L * 1024 * 1024 * 1024;
    public const long SoftTotalBytes = (long)(8.6 * 1024 * 1024 * 1024);   // never plan past this, leaves a margin below the hard limit

    private long _owned, _total;
    private readonly long _maxOwned;
    private readonly object _gate = new();
    public DataRoot Root { get; }
    public long OwnedBytes => Interlocked.Read(ref _owned);
    public long TotalBytes => Interlocked.Read(ref _total);
    public long MaxOwnedBytes => _maxOwned;
    public int Refused;

    public Budget(DataRoot root, double maxAddGb)
    {
        Root = root;
        _maxOwned = (long)(maxAddGb * 1024 * 1024 * 1024);
        Refresh();
    }

    public static string[] OwnedDirs(DataRoot r) => new[] { r.Variants, r.Generated, r.Manifests, r.Haystacks, r.Reports, r.Db };

    public void Refresh()
    {
        long owned = OwnedDirs(Root).Sum(DirSize);
        long total = DirSize(Root.Root);
        lock (_gate) { _owned = owned; _total = Math.Max(total, owned); }
    }

    public static long DirSize(string dir)
    {
        if (!Directory.Exists(dir)) return 0;
        long sum = 0;
        var opt = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*", opt)) { try { sum += f.Length; } catch { } }
        return sum;
    }

    /// <summary>True when adding <paramref name="bytes"/> stays within both limits.</summary>
    public bool CanAdd(long bytes)
    {
        lock (_gate) return _owned + bytes <= _maxOwned && _total + bytes <= SoftTotalBytes;
    }

    /// <summary>Reserve-and-account: returns false (and counts a refusal) when over budget.</summary>
    public bool TryReserve(long bytes)
    {
        lock (_gate)
        {
            if (_owned + bytes > _maxOwned || _total + bytes > SoftTotalBytes) { Refused++; return false; }
            _owned += bytes; _total += bytes; return true;
        }
    }

    public void Release(long bytes) { lock (_gate) { _owned -= bytes; _total -= bytes; } }

    /// <summary>Same table as tools\check-budget.ps1 (size per top-level folder, total); null when PowerShell is unavailable.</summary>
    public string Report()
    {
        var sb = new StringBuilder();
        var script = Path.Combine(Root.Root, "tools", "check-budget.ps1");
        if (File.Exists(script))
        {
            try
            {
                var psi = new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\"")
                { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
                using var p = Process.Start(psi)!;
                var o = p.StandardOutput.ReadToEnd();
                if (!p.WaitForExit(120_000)) { try { p.Kill(true); } catch { } }
                return o.Trim();
            }
            catch (Exception e) { sb.AppendLine("(check-budget.ps1 failed: " + e.Message + ")"); }
        }
        Refresh();
        foreach (var d in new DirectoryInfo(Root.Root).EnumerateDirectories())
            sb.AppendLine($"{d.Name,-20} {DirSize(d.FullName) / 1073741824.0,10:N3} GB");
        sb.AppendLine($"{"TOTAL",-20} {TotalBytes / 1073741824.0,10:N3} GB (limit 10)");
        sb.AppendLine($"{"OWNED (harness)",-20} {OwnedBytes / 1073741824.0,10:N3} GB (limit {_maxOwned / 1073741824.0:N1})");
        return sb.ToString().Trim();
    }
}
