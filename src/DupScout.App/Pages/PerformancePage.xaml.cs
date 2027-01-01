using System.Windows;
using System.Windows.Controls;
using DupScout.App.Services;
using DupScout.App.Shell;
using DupScout.Core.Models;

namespace DupScout.App.Pages;

public partial class PerformancePage : UserControl, IPageLifecycle
{
    public PerformancePage()
    {
        InitializeComponent();
        var m = SystemMonitor.Instance;
        CpuChart.Values = m.Cpu; RamChart.Values = m.RamMb; SpeedChart.Values = m.FilesPerSec;
        m.Sampled += OnSampled;
        FillHardware();
    }

    public void OnShown() { OnSampled(); UpdateMode(); UpdateThroughput(); }

    private void OnSampled()
    {
        if (!IsLoaded) return;
        var m = SystemMonitor.Instance;
        CpuText.Text = $"{m.CpuNow:0}%";
        RamText.Text = Fmt.Bytes((long)(m.RamMbNow * 1048576));
        var p = ScanRunner.Instance.IsRunning ? ScanRunner.Instance.Latest : null;
        SpeedText.Text = p != null && p.FilesPerSec > 0 && p.FilesTotal > 0 ? $"{p.FilesPerSec:N0} files/s  -  {p.MbPerSec:N1} MB/s" : "Idle";
        CpuChart.Refresh(); RamChart.Refresh(); SpeedChart.Refresh();
    }

    private void FillHardware()
    {
        var h = HardwareInfo.Get();
        HwCpu.Text = h.CpuName;
        HwCores.Text = h.LogicalCores.ToString();
        HwRam.Text = h.TotalRamBytes > 0 ? Fmt.Bytes(h.TotalRamBytes) : "unknown";
        HwGpu.Text = h.GpuAdapters.Count == 0 ? "none detected" : string.Join("\n", h.GpuAdapters);
    }

    private void UpdateMode()
    {
        var runner = ScanRunner.Instance;
        var perf = runner.IsRunning && runner.Options != null ? runner.Options.Performance : AppState.Services.Settings.LastScan.Performance;
        var r = perf.Resolve();
        ModeText.Text = perf.Mode switch
        {
            PerformanceMode.PowerSaver => "Power saver", PerformanceMode.Balanced => "Balanced",
            PerformanceMode.HighPerformance => "High performance", _ => "Custom",
        };
        ModeSource.Text = runner.IsRunning ? "Used by the scan that is running now." : "Used by your next scan.";
        LimThreads.Text = r.Threads.ToString();
        LimMem.Text = Fmt.Bytes(r.MemoryLimitMb * 1048576L);
        LimFiles.Text = r.MaxConcurrentFiles.ToString();
        LimExt.Text = r.MaxExternalProcesses.ToString();
    }

    private void UpdateThroughput()
    {
        try
        {
            var last = AppState.Services.Store.ListScans().FirstOrDefault(s => s.FinishedUtc != null && s.Status != "Running");
            if (last?.FinishedUtc == null) { ThroughputText.Text = "No finished scan yet."; return; }
            var secs = Math.Max(0.001, (last.FinishedUtc.Value - last.StartedUtc).TotalSeconds);
            ThroughputText.Text = $"{Fmt.Absolute(last.StartedUtc)}: {Fmt.Number(last.Files)} files ({Fmt.Bytes(last.Bytes)}) in {Fmt.Duration(TimeSpan.FromSeconds(secs))}  -  " +
                                  $"about {last.Files / secs:N0} files per second and {last.Bytes / 1048576.0 / secs:N1} MB per second of the data found.\n" +
                                  "Repeat scans are faster because files that did not change are not read again.";
        }
        catch { ThroughputText.Text = "Not available."; }
    }

    private void ChangeMode_Click(object sender, RoutedEventArgs e) => AppState.Navigate?.Invoke("settings");
    private void Back_Click(object sender, RoutedEventArgs e) => AppState.Navigate?.Invoke("settings");
}
