using System.Diagnostics;
using System.Windows.Threading;

namespace DupScout.App.Services;

/// <summary>Samples this process' CPU and memory every 500 ms (UI thread) and keeps a rolling 2-minute history.</summary>
public sealed class SystemMonitor
{
    public const int MaxSamples = 240;   // 2 minutes at 500 ms
    public static SystemMonitor Instance { get; } = new();

    private readonly Process _proc = Process.GetCurrentProcess();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private TimeSpan _lastCpu;
    private DateTime _lastAt;
    private bool _started;

    public List<double> Cpu { get; } = new();          // percent of whole machine (0-100)
    public List<double> RamMb { get; } = new();        // working set in MB
    public List<double> FilesPerSec { get; } = new();
    public double CpuNow { get; private set; }
    public double RamMbNow { get; private set; }

    public event Action? Sampled;

    public void Start()
    {
        if (_started) return;
        _started = true;
        _proc.Refresh(); _lastCpu = _proc.TotalProcessorTime; _lastAt = DateTime.UtcNow;
        _timer.Tick += (_, _) => Sample();
        _timer.Start();
    }

    private void Sample()
    {
        try
        {
            _proc.Refresh();
            var now = DateTime.UtcNow; var cpu = _proc.TotalProcessorTime;
            double wall = (now - _lastAt).TotalMilliseconds;
            if (wall > 0)
                CpuNow = Math.Clamp((cpu - _lastCpu).TotalMilliseconds / wall / Environment.ProcessorCount * 100.0, 0, 100);
            _lastCpu = cpu; _lastAt = now;
            RamMbNow = _proc.WorkingSet64 / 1048576.0;
            var p = ScanRunner.Instance.IsRunning ? ScanRunner.Instance.Latest : null;
            Push(Cpu, CpuNow); Push(RamMb, RamMbNow); Push(FilesPerSec, p?.FilesPerSec ?? 0);
        }
        catch { /* monitoring must never break the UI */ }
        Sampled?.Invoke();
    }

    private static void Push(List<double> l, double v)
    {
        l.Add(v);
        if (l.Count > MaxSamples) l.RemoveAt(0);
    }
}
