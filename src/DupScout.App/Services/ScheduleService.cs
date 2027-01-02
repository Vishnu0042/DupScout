using System.Diagnostics;
using System.Windows.Threading;
using DupScout.Core;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;

namespace DupScout.App.Services;

/// <summary>
/// Manages AppSettings.Schedules: an in-app timer that runs due schedules while the app is open, optional per-user
/// Windows Task Scheduler registration (schtasks.exe, no admin needed), and the headless "--scheduled name" run.
/// </summary>
public sealed class ScheduleService
{
    public static ScheduleService Instance { get; } = new();

    private const string TaskFolder = "DupScout";
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(60) };
    private readonly Dictionary<string, DateTime> _firstSeen = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _registered = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _lastQuery = DateTime.MinValue;
    private bool _started;

    public event Action? Changed;

    private static AppServices Svc => AppState.Services;
    public IReadOnlyList<ScheduledScan> Schedules => Svc.Settings.Schedules;

    public void Start()
    {
        if (_started) return;
        _started = true;
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
        _ = RefreshRegisteredAsync();
    }

    // ---------- model ----------
    public string Add(string name, int everyHours, ScanOptions options)
    {
        name = CleanName(name);
        var existing = Svc.Settings.Schedules.Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unique = name; int i = 2;
        while (existing.Contains(unique)) unique = $"{name} ({i++})";
        var clone = Clone(options);
        Svc.Settings.Schedules.Add(new ScheduledScan { Name = unique, EveryHours = Math.Clamp(everyHours, 1, 24 * 365), Enabled = true, Options = clone });
        Svc.Settings.Save();
        Changed?.Invoke();
        return unique;
    }

    public async Task RemoveAsync(ScheduledScan s)
    {
        if (_registered.Contains(s.Name)) await UnregisterTaskAsync(s.Name);
        Svc.Settings.Schedules.Remove(s);
        Svc.Settings.Save();
        Changed?.Invoke();
    }

    public void Save() { Svc.Settings.Save(); Changed?.Invoke(); }

    public DateTime? NextDueUtc(ScheduledScan s)
    {
        var basis = s.LastRunUtc ?? (_firstSeen.TryGetValue(s.Name, out var f) ? f : (DateTime?)null);
        return basis?.AddHours(Math.Max(1, s.EveryHours));
    }

    public bool IsInTaskScheduler(string name) => _registered.Contains(name);

    public static string CleanName(string name)
    {
        var bad = new[] { '\\', '/', ':', '*', '?', '"', '<', '>', '|' };
        var n = new string((name ?? "").Where(c => !bad.Contains(c) && !char.IsControl(c)).ToArray()).Trim();
        return n.Length == 0 ? "Scheduled scan" : n.Length > 60 ? n[..60] : n;
    }

    public static ScanOptions Clone(ScanOptions o) =>
        System.Text.Json.JsonSerializer.Deserialize<ScanOptions>(System.Text.Json.JsonSerializer.Serialize(o)) ?? new ScanOptions();

    // ---------- in-app timer ----------
    private void Tick()
    {
        try
        {
            foreach (var s in Svc.Settings.Schedules) _firstSeen.TryAdd(s.Name, DateTime.UtcNow);
            if ((DateTime.UtcNow - _lastQuery).TotalMinutes > 10) _ = RefreshRegisteredAsync();
            var runner = ScanRunner.Instance;
            if (runner.IsRunning) return;
            foreach (var s in Svc.Settings.Schedules.ToList())
            {
                if (!s.Enabled || _registered.Contains(s.Name) || s.Options.Roots.Count == 0) continue;
                var due = NextDueUtc(s);
                if (due == null || due > DateTime.UtcNow) continue;
                s.LastRunUtc = DateTime.UtcNow;
                try { Svc.Settings.Save(); } catch { }
                Changed?.Invoke();
                if (runner.Start(Clone(s.Options), "Scheduled: " + s.Name)) break;
            }
        }
        catch (Exception ex) { Svc.Log.Error("Schedule tick failed", ex); }
    }

    // ---------- headless run (--scheduled "name") ----------
    /// <summary>Runs the named schedule without any window. Returns a process exit code.</summary>
    public static async Task<int> RunHeadlessAsync(string name)
    {
        var svc = AppState.Services;
        var s = svc.Settings.Schedules.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (s == null) { svc.Log.Warn($"Scheduled scan '{name}' not found"); return 2; }
        if (!s.Enabled) { svc.Log.Info($"Scheduled scan '{name}' is disabled; skipping"); return 0; }
        svc.Log.Info($"Scheduled scan '{name}' starting (headless)");
        try
        {
            var summary = await Task.Run(() => svc.Engine.RunAsync(Clone(s.Options)));
            svc.Log.Info($"Scheduled scan '{name}' finished: {summary.FilesIndexed} files, {summary.ExactGroups} exact groups, {summary.SimilarGroups} similar groups, {summary.Errors} errors");
            try
            {
                // reload so edits made in the UI meanwhile are not overwritten
                var fresh = AppSettings.Load();
                var f = fresh.Schedules.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (f != null) { f.LastRunUtc = DateTime.UtcNow; fresh.Save(); }
            }
            catch (Exception ex) { svc.Log.Warn("Could not record last run time: " + ex.Message); }
            return 0;
        }
        catch (Exception ex) { svc.Log.Error($"Scheduled scan '{name}' failed", ex); return 1; }
    }

    // ---------- Windows Task Scheduler (per-user, no admin) ----------
    private static string TaskName(string name) => $"{TaskFolder}\\{name}";

    public async Task<(bool Ok, string Message)> RegisterTaskAsync(ScheduledScan s)
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe)) return (false, "Could not determine the program path.");
        DriveType drive;
        try { drive = new DriveInfo(System.IO.Path.GetPathRoot(exe)!).DriveType; } catch { drive = DriveType.Unknown; }      // a network path has no drive letter
        var refusal = Shell.Logic.ScheduleRules.TaskRefusal(exe, AppPaths.IsPortable, drive, System.IO.Path.GetPathRoot(Environment.SystemDirectory)!);
        if (refusal != null) return (false, refusal);
        // the name ends up inside a command line stored in Task Scheduler: a quote or a path character in it could add arguments or create sub-folders of tasks
        if (string.IsNullOrWhiteSpace(s.Name) || s.Name.IndexOfAny(new[] { '"', '\\', '/', ':', '*', '?', '<', '>', '|', '%', '\r', '\n' }) >= 0)
            return (false, "The name of a scheduled scan cannot contain any of these characters: \" \\ / : * ? < > | %  Please rename it.");
        var tr = $"\"{exe}\" --scheduled \"{s.Name}\"";
        int hours = Math.Max(1, s.EveryHours);
        string[] schedule = hours <= 23
            ? new[] { "/SC", "HOURLY", "/MO", hours.ToString() }
            : new[] { "/SC", "DAILY", "/MO", Math.Max(1, (int)Math.Round(hours / 24.0)).ToString() };
        var args = new List<string> { "/Create", "/TN", TaskName(s.Name), "/TR", tr };
        args.AddRange(schedule);
        args.Add("/F");
        var (code, output) = await RunSchtasks(args);
        await RefreshRegisteredAsync();
        return code == 0 ? (true, "Registered with Windows Task Scheduler for your account.") : (false, output.Trim());
    }

    public async Task<(bool Ok, string Message)> UnregisterTaskAsync(string name)
    {
        var (code, output) = await RunSchtasks(new[] { "/Delete", "/TN", TaskName(name), "/F" });
        await RefreshRegisteredAsync();
        return code == 0 ? (true, "Removed from Windows Task Scheduler.") : (false, output.Trim());
    }

    public async Task RefreshRegisteredAsync()
    {
        _lastQuery = DateTime.UtcNow;
        var (code, output) = await RunSchtasks(new[] { "/Query", "/FO", "CSV", "/NH" });
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (code == 0)
        {
            var prefix = "\\" + TaskFolder + "\\";
            foreach (var line in output.Split('\n'))
            {
                var t = line.Trim();
                if (!t.StartsWith('"')) continue;
                var first = t.Split("\",\"")[0].Trim('"');
                if (first.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) set.Add(first[prefix.Length..]);
            }
        }
        _registered = set;
        Changed?.Invoke();
    }

    private static async Task<(int Code, string Output)> RunSchtasks(IEnumerable<string> args)
    {
        try
        {
            var psi = new ProcessStartInfo(System.IO.Path.Combine(Environment.SystemDirectory, "schtasks.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            var so = p.StandardOutput.ReadToEndAsync(); var se = p.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await p.WaitForExitAsync(cts.Token);
            return (p.ExitCode, (await so) + (await se));
        }
        catch (Exception ex) { return (-1, ex.Message); }
    }
}
