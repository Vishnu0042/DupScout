using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using DupScout.App.Controls;

namespace DupScout.App.Results;

/// <summary>
/// QA aid (<c>DUPSCOUT_QA_PERF=&lt;log file&gt;</c>): scrolls the group list through its whole length in big steps, types a search, and writes frame times,
/// the longest UI stall and memory to the log, then exits. Never active in normal use.
/// </summary>
internal static class ResultsPerfProbe
{
    public static async Task RunAsync(ResultsHubViewModel vm, ListBox list, double loadMs)
    {
        var path = Environment.GetEnvironmentVariable("DUPSCOUT_QA_PERF");
        if (string.IsNullOrEmpty(path)) return;
        var sb = new System.Text.StringBuilder();
        var proc = Process.GetCurrentProcess();
        double Mb(long b) => b / 1048576.0;
        try
        {
            await Task.Delay(2500);
            sb.AppendLine($"groups in list: {vm.Rows.Count:N0}; catalog load + first filter: {loadMs:0} ms");
            sb.AppendLine($"start: working set {Mb(proc.WorkingSet64):0} MB, managed heap {Mb(GC.GetTotalMemory(false)):0} MB");

            var sv = FindScroll(list) ?? throw new InvalidOperationException("no scroll viewer");
            long maxGap = 0; var last = Stopwatch.GetTimestamp();
            var timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(8) };
            timer.Tick += (_, _) => { var now = Stopwatch.GetTimestamp(); var gap = (now - last) * 1000 / Stopwatch.Frequency; if (gap > maxGap) maxGap = gap; last = now; };
            timer.Start();

            var frames = new List<double>(); int steps = 0; double off = 0; var total = Stopwatch.StartNew();
            double step = Math.Max(200, sv.ViewportHeight * 0.8);
            while (off < sv.ExtentHeight && steps < 600)
            {
                off += step; steps++;
                var t = Stopwatch.StartNew();
                sv.ScrollToVerticalOffset(off);
                await list.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
                await list.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
                frames.Add(t.Elapsed.TotalMilliseconds);
            }
            total.Stop();
            frames.Sort();
            sb.AppendLine($"scroll: {steps} steps over {sv.ExtentHeight:N0} px of list ({steps * step / Math.Max(1, sv.ExtentHeight) * 100:0}% of the extent), {total.Elapsed.TotalSeconds:0.0} s");
            sb.AppendLine($"  frame per step: avg {frames.Average():0.0} ms, median {frames[frames.Count / 2]:0.0}, p95 {frames[(int)(frames.Count * 0.95)]:0.0}, max {frames[^1]:0.0}");
            sb.AppendLine($"  longest UI stall (8 ms timer gap): {maxGap} ms");
            sb.AppendLine($"after scroll: working set {Mb(proc.WorkingSet64):0} MB, managed heap {Mb(GC.GetTotalMemory(false)):0} MB, thumbnail cache {Mb(ThumbnailService.CachedBytes):0.0} MB");
            await Task.Delay(1500);
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            proc.Refresh();
            sb.AppendLine($"after settle + GC: working set {Mb(proc.WorkingSet64):0} MB, managed heap {Mb(GC.GetTotalMemory(true)):0} MB");

            var f = Stopwatch.StartNew();
            vm.SearchText = "a";
            await Task.Delay(700);
            sb.AppendLine($"search \"a\" -> {vm.Rows.Count:N0} groups ({vm.ListSummary}) within {f.ElapsedMilliseconds} ms incl. 300 ms debounce");
            f.Restart(); vm.SearchText = ""; vm.SelectedSize = ResultsHubViewModel.SizeOptions[2]; await Task.Delay(500);
            sb.AppendLine($"size filter >= 10 MB -> {vm.Rows.Count:N0} groups within {f.ElapsedMilliseconds} ms");
            timer.Stop();
        }
        catch (Exception ex) { sb.AppendLine("PROBE FAILED: " + ex); }
        File.WriteAllText(path, sb.ToString());
        Environment.Exit(0);
    }

    private static ScrollViewer? FindScroll(DependencyObject d)
    {
        if (d is ScrollViewer s) return s;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++) { var r = FindScroll(VisualTreeHelper.GetChild(d, i)); if (r != null) return r; }
        return null;
    }
}
