using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using DupScout.Core.Quarantine;

namespace DupScout.Tests.Engine;

/// <summary>
/// A temporary drive letter (Windows <c>subst</c>) for the folder of a test: same disk, different path root, so the cross-volume branch runs.
///
/// Why this class exists (root cause of the intermittent QuarantineTests.Cross_volume failure, see docs\history\V5_1_1_QUARANTINE_REPORT.md):
/// three tests in three xUnit collections (and test runs of other worktrees / processes) each picked "the first letter of XYZWVUT that does not
/// exist", ignored the exit code of <c>subst</c>, and later ran <c>subst X: /D</c>. Two tests choosing the same letter at the same moment: the second
/// <c>subst</c> printed "Drive already SUBSTed" (exit code 1, ignored), so X:\ led to the OTHER test's folder; when the first test finished, its
/// <c>/D</c> removed the mapping under the second one mid-test (restore: "Could not find a part of the path 'X:\big.bin'").
///
/// The fix: a machine-wide lock (an exclusively opened file) is held for the whole life of a mapping (one mapping at a time, across collections and processes),
/// the exit code of <c>subst</c> is checked, the letter must really be free (checked under the lock, including existing <c>subst</c> mappings),
/// and the mapping is proven usable (a probe file written in the folder is visible through the drive) before the test continues.
/// </summary>
public sealed class SubstDrive : IDisposable
{
    // The lock is an exclusively opened file: the operating system releases it when the holder dies (a killed test run cannot leave it locked), it works across processes
    // and, unlike a Mutex, does not care which thread releases it (async tests continue on other threads).
    private static readonly string LockPath = Path.Combine(Path.GetTempPath(), "dupscout-tests-subst.lock");
    private static FileStream AcquireGate()
    {
        var give_up = DateTime.UtcNow.AddMinutes(3);
        while (true)
        {
            try { return new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (DateTime.UtcNow < give_up) { Thread.Sleep(25); }
            catch (UnauthorizedAccessException) when (DateTime.UtcNow < give_up) { Thread.Sleep(25); }
            catch (IOException) { throw new TimeoutException("Another test (or test run) has held the subst drive lock for 3 minutes: " + LockPath); }
        }
    }

    private FileStream? _gate;
    private bool _released;
    public string Drive { get; }          // "X:"
    public string Root => Drive + "\\";   // "X:\"
    public string Folder { get; }
    private SubstDrive(string drive, string folder, FileStream gate) { Drive = drive; Folder = folder; _gate = gate; }

    /// <summary>Maps <paramref name="folder"/> to a free letter; null when no letter could be used (callers skip the test then).</summary>
    public static SubstDrive? TryMap(string folder)
    {
        folder = Path.GetFullPath(folder);
        var gate = AcquireGate();
        bool keep = false;
        try
        {
            var mapped = Mappings();
            foreach (char c in "XYZWVUT")
            {
                var drive = c + ":";
                if (mapped.Contains(c) || Directory.Exists(drive + "\\") || DriveInfo.GetDrives().Any(d => char.ToUpperInvariant(d.Name[0]) == c)) continue;
                var (exit, text) = Run("subst", $"{drive} \"{folder}\"");
                if (exit != 0) continue;                                    // lost the letter to something outside our control: try the next one
                if (!Usable(drive, folder)) { Run("subst", $"{drive} /D"); continue; }
                keep = true;
                return new SubstDrive(drive, folder, gate);
            }
            return null;
        }
        finally { if (!keep) gate.Dispose(); }
    }

    /// <summary>The mapped drive, or a skipped test when none was available.</summary>
    public static SubstDrive Map(string folder)
    {
        var d = TryMap(folder);
        Skip.If(d == null, "no free drive letter for subst");
        return d!;
    }

    private static bool Usable(string drive, string folder)
    {
        var probe = ".subst-probe-" + Guid.NewGuid().ToString("N");
        var real = Path.Combine(folder, probe);
        try
        {
            File.WriteAllText(real, "x");
            for (int i = 0; i < 100; i++)               // up to 5 s for the mapping to become visible
            {
                if (File.Exists(drive + "\\" + probe)) return true;
                Thread.Sleep(50);
            }
            return false;
        }
        catch { return false; }
        finally { try { File.Delete(real); } catch { } }
    }

    public void Dispose()
    {
        if (_released) return;
        _released = true;
        try
        {
            for (int i = 0; i < 20; i++)
            {
                Run("subst", $"{Drive} /D");
                if (!Mappings().Contains(Drive[0])) break;
                Thread.Sleep(100);
            }
        }
        finally { _gate?.Dispose(); _gate = null; }
    }

    /// <summary>Letters currently mapped by subst (any process in this session).</summary>
    public static HashSet<char> Mappings()
    {
        var set = new HashSet<char>();
        foreach (Match m in Regex.Matches(Run("subst", "").Text, @"^([A-Za-z]):\\: =>", RegexOptions.Multiline)) set.Add(char.ToUpperInvariant(m.Groups[1].Value[0]));
        return set;
    }

    private static (int Exit, string Text) Run(string exe, string args)
    {
        var psi = new ProcessStartInfo(exe, args) { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEndAsync(); var er = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(30_000)) { try { p.Kill(); } catch { } return (-1, "timeout"); }
        return (p.ExitCode, o.Result + er.Result);
    }
}

/// <summary>Turns a failed quarantine step into a message that explains itself (what the service reported, per item, plus the subst state).</summary>
public static class QuarantineDiag
{
    public static string Explain(QuarantineService q, OpResult r, string step)
    {
        var sb = new StringBuilder();
        sb.Append(step).Append(": succeeded=").Append(r.Succeeded).Append(" failed=").Append(r.Failed).Append(" op=").Append(r.OpId);
        foreach (var m in r.Messages) sb.Append("\n  message: ").Append(m);
        foreach (var o in r.Files) sb.Append("\n  outcome: ").Append(o.Kind).Append(" | ").Append(o.Path).Append(" | ").Append(o.Headline).Append(" | ").Append(o.Guidance);
        foreach (var op in q.ListOps())
            foreach (var it in q.GetItems(op.Id)) sb.Append("\n  journal op ").Append(op.Id).Append(' ').Append(op.Kind).Append('/').Append(op.State).Append(": ").Append(it.OriginalPath).Append(" -> ").Append(it.QuarantinePath).Append(" state=").Append(it.State).Append(" error=").Append(it.Error);
        sb.Append("\n  subst letters now: ").Append(string.Concat(SubstDrive.Mappings().OrderBy(c => c)));
        return sb.ToString();
    }
}
