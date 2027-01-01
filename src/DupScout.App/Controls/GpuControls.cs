using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using CoreHw = DupScout.Core.Hardware.HardwareInfo;
using DupScout.App.Photos;
using DupScout.Core.Ai;
using DupScout.Core.Hardware;
using DupScout.Core.Models;

namespace DupScout.App.Controls;

/// <summary>A one-line pointer used where an old per-page graphics-card picker used to be: the card is chosen once, for all AI work, in Settings.</summary>
public sealed class GraphicsSettingsNote : StackPanel
{
    public GraphicsSettingsNote()
    {
        Orientation = Orientation.Vertical; Margin = new Thickness(0, 14, 0, 0);
        var t = new TextBlock { Text = "Graphics card for AI: chosen once in Settings > AI and graphics (Automatic, CPU only or Dedicated GPU only). The optional AI picture comparison follows that choice.", TextWrapping = TextWrapping.Wrap };
        t.SetResourceReference(StyleProperty, "Caption");
        var b = new Button { Content = "Open AI and graphics settings", Margin = new Thickness(0, 8, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        b.SetResourceReference(StyleProperty, "SecondaryButton");
        b.Click += (_, _) => AppState.Navigate?.Invoke("settings");
        System.Windows.Automation.AutomationProperties.SetName(b, "Open AI and graphics settings");
        Children.Add(t); Children.Add(b);
    }
}

/// <summary>
/// The one place where the graphics card for AI is chosen (Automatic / CPU only / Dedicated GPU only), saved as a stable card id, plus the diagnostics:
/// what is selected, what the loaded models are verified to run on, and a test that loads every model on the selected card and measures where it ran.
/// Statuses are shown only when something was actually measured; a selection alone is labelled as a selection.
/// </summary>
public sealed class GpuSettingsPanel : Border
{
    private readonly StackPanel _facts = new(), _live = new(), _results = new();
    private readonly TextBlock _error = new(), _testStatus = new(), _lockNote = new();
    private readonly ComboBox _combo = new();
    private readonly RadioButton _auto = new() { Content = "Automatic", GroupName = "aigpu" }, _cpu = new() { Content = "CPU only", GroupName = "aigpu" }, _ded = new() { Content = "Dedicated GPU only", GroupName = "aigpu", Margin = new Thickness(0) };
    private readonly Button _run = new() { Content = "Run GPU test" }, _copy = new() { Content = "Copy report", Margin = new Thickness(8, 0, 0, 0), IsEnabled = false };
    private readonly ProgressBar _bar = new() { IsIndeterminate = true, Height = 3, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 10, 0, 0) };
    private GpuTestReport? _last; private bool _building = true, _testing;
    private System.Windows.Threading.DispatcherTimer? _timer;

    public GpuSettingsPanel()
    {
        this.SetResourceReference(StyleProperty, "Card");
        Margin = new Thickness(0, 0, 0, 24);
        var root = new StackPanel(); Child = root;
        root.Children.Add(Text("Graphics card for AI analysis", "SubtitleText"));
        root.Children.Add(Text("Used by Photos (similar photos, search by description, objects and people) and the optional AI picture comparison. Saved for next time. Copying, reading and decoding pictures always happens on the CPU; only the model inference moves.", "Caption", new Thickness(0, 2, 0, 12)));

        foreach (var rb in new[] { _auto, _cpu, _ded }) rb.SetResourceReference(StyleProperty, "SegmentedItem");
        var host = new Border { Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { _auto, _cpu, _ded } }, HorizontalAlignment = HorizontalAlignment.Left };
        host.SetResourceReference(StyleProperty, "SegmentedHost"); root.Children.Add(host);
        _combo.MinWidth = 380; _combo.HorizontalAlignment = HorizontalAlignment.Left; _combo.Margin = new Thickness(0, 10, 0, 0);
        System.Windows.Automation.AutomationProperties.SetName(_combo, "Dedicated graphics card");
        root.Children.Add(_combo);
        _lockNote.Style = (Style)FindResource("Caption"); _lockNote.Margin = new Thickness(0, 8, 0, 0); _lockNote.Visibility = Visibility.Collapsed;
        _lockNote.Text = "A photo analysis is running. Change this after it finishes."; root.Children.Add(_lockNote);

        _error.TextWrapping = TextWrapping.Wrap; _error.Margin = new Thickness(0, 10, 0, 0); _error.SetResourceReference(TextBlock.ForegroundProperty, "SystemFillColorCriticalBrush"); _error.Visibility = Visibility.Collapsed;
        System.Windows.Automation.AutomationProperties.SetLiveSetting(_error, System.Windows.Automation.AutomationLiveSetting.Assertive);
        root.Children.Add(_error);

        root.Children.Add(Text("What is selected", "BodyStrong", new Thickness(0, 16, 0, 4))); root.Children.Add(_facts);
        root.Children.Add(Text("Models loaded right now (verified when they were loaded)", "BodyStrong", new Thickness(0, 14, 0, 4))); root.Children.Add(_live);

        root.Children.Add(Text("GPU test", "BodyStrong", new Thickness(0, 16, 0, 4)));
        root.Children.Add(Text("Loads every installed model on the selected card, runs it for real and measures where it ran (the session's own record, the execution provider of every operation, this program's video memory on each card, and the NVIDIA driver when present). Takes about 30 seconds. Your photos are not used.", "Caption", new Thickness(0, 0, 0, 8)));
        _run.SetResourceReference(StyleProperty, "PrimaryButton"); _copy.SetResourceReference(StyleProperty, "SecondaryButton");
        System.Windows.Automation.AutomationProperties.SetName(_run, "Run the graphics card test"); System.Windows.Automation.AutomationProperties.SetName(_copy, "Copy the graphics card test report");
        root.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Children = { _run, _copy } });
        root.Children.Add(_bar);
        _testStatus.TextWrapping = TextWrapping.Wrap; _testStatus.Margin = new Thickness(0, 8, 0, 0); _testStatus.SetResourceReference(StyleProperty, "Caption");
        System.Windows.Automation.AutomationProperties.SetLiveSetting(_testStatus, System.Windows.Automation.AutomationLiveSetting.Polite);
        root.Children.Add(_testStatus); _results.Margin = new Thickness(0, 6, 0, 0); root.Children.Add(_results);

        _auto.Checked += (_, _) => Save(); _cpu.Checked += (_, _) => Save(); _ded.Checked += (_, _) => Save(); _combo.SelectionChanged += (_, _) => Save();
        _run.Click += async (_, _) => await RunTestAsync(); _copy.Click += (_, _) => { if (_last != null) try { Clipboard.SetText(ReportText(_last)); _testStatus.Text = "Report copied to the clipboard."; } catch { } };
        Loaded += (_, _) => { Load(); _timer ??= new(System.Windows.Threading.DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) }; _timer.Tick -= Tick; _timer.Tick += Tick; _timer.Start(); };
        Unloaded += (_, _) => _timer?.Stop();
    }

    private void Tick(object? s, EventArgs e) { if (!_testing) { RefreshLive(); _lockNote.Visibility = PhotoIndexJob.IsRunning ? Visibility.Visible : Visibility.Collapsed; SetEnabled(!PhotoIndexJob.IsRunning); } }
    private void SetEnabled(bool on) { _auto.IsEnabled = _cpu.IsEnabled = on; _ded.IsEnabled = on && DiscreteCards().Count > 0 || _ded.IsChecked == true && on; _combo.IsEnabled = on; }

    private static List<GpuAdapter> DiscreteCards() => CoreHw.GetGpus(true).Where(g => g.IsDiscrete).OrderByDescending(g => g.DedicatedVramBytes).ToList();
    private static string Gb(long bytes) => (bytes / 1073741824.0).ToString("0.0") + " GB";

    private void Load()
    {
        _building = true;
        var s = AppState.Services.Settings;
        _combo.Items.Clear();
        _combo.Items.Add(new ComboBoxItem { Content = "Best dedicated card (recommended)", Tag = "" });
        foreach (var g in DiscreteCards()) _combo.Items.Add(new ComboBoxItem { Content = $"{g.Name}  ({Gb(g.DedicatedVramBytes)} video memory)", Tag = g.StableId });
        string id = s.AiAdapterId ?? "";
        var idx = _combo.Items.Cast<ComboBoxItem>().ToList().FindIndex(i => (string)i.Tag == id);
        _combo.SelectedIndex = idx >= 0 ? idx : 0;
        (s.AiDevice == "Cpu" ? _cpu : s.AiDevice is "Dedicated" or "Gpu" ? _ded : _auto).IsChecked = true;
        _combo.Visibility = _ded.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        _building = false;
        RefreshFacts(); RefreshLive(); SetEnabled(!PhotoIndexJob.IsRunning);
    }

    private void Save()
    {
        if (_building) return;
        var s = AppState.Services.Settings;
        s.AiDevice = _cpu.IsChecked == true ? "Cpu" : _ded.IsChecked == true ? "Dedicated" : "Auto";
        s.AiAdapterId = _combo.SelectedItem is ComboBoxItem it && it.Tag is string t && t.Length > 0 ? t : null;
        _combo.Visibility = _ded.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        s.Save();
        AppState.Services.Photos.Device = DupScout.Core.AppServices.DeviceFromSettings(s);
        AppState.Services.Photos.ReleaseEngines();       // models reload on the newly chosen device
        _last = null; _results.Children.Clear(); _testStatus.Text = ""; _copy.IsEnabled = false;
        RefreshFacts(); RefreshLive();
    }

    private void RefreshFacts()
    {
        _facts.Children.Clear(); _error.Visibility = Visibility.Collapsed;
        var dev = DupScout.Core.AppServices.DeviceFromSettings(AppState.Services.Settings);
        var all = CoreHw.GetGpus(true).Where(g => !g.IsSoftware).ToList();
        var sel = GpuSelector.Resolve(dev, all);
        string mode = dev.Mode == GpuMode.Off ? "CPU only" : dev.IsDedicated ? "Dedicated GPU only" : "Automatic";
        Fact("Mode", mode + (dev.IsDedicated ? " (never falls back to the CPU or another card; an error is shown instead)" : dev.Mode == GpuMode.Auto ? " (best card, CPU if none works)" : ""));
        if (dev.Mode == GpuMode.Off) Fact("Graphics card", "not used for AI");
        else if (sel.Adapter != null) Fact("Selected card", $"{sel.Adapter.Name} ({sel.Adapter.Vendor}, {Gb(sel.Adapter.DedicatedVramBytes)} dedicated video memory, driver id {sel.Adapter.StableId}). This is the selection; the test and the loaded-model list below show what was verified.");
        else if (sel.Error != null) { _error.Text = sel.Error; _error.Visibility = Visibility.Visible; Fact("Selected card", "none available"); }
        var others = all.Where(g => sel.Adapter == null || g.StableId != sel.Adapter.StableId).ToList();
        if (others.Count > 0) Fact(dev.Mode == GpuMode.Off ? "Graphics cards in this computer" : "Not used for AI", string.Join("; ", others.Select(g => $"{g.Name}" + (g.IsDiscrete ? "" : " (integrated)"))));
        Fact("Backend", "DirectML through ONNX Runtime " + typeof(Microsoft.ML.OnnxRuntime.OrtEnv).Assembly.GetName().Version?.ToString(3) + ". CUDA is not installed (see the test report for why).");
        if (NvidiaSmi.Available) Fact("NVIDIA driver", "nvidia-smi found: the test cross-checks against the driver's own numbers.");
    }

    private void RefreshLive()
    {
        _live.Children.Clear();
        var engines = AppState.Services.Photos.EngineStatuses();
        if (engines.Count == 0) { _live.Children.Add(Text("None. Models load when you analyse photos or search; they are released afterwards.", "Caption")); return; }
        foreach (var e in engines)
        {
            string line = e.CpuByDesign ? $"{e.Task}: CPU ({e.Reason})"
                : e.OnGpu ? $"{e.Task}: running on {e.AdapterName} via DirectML. " + (e.Binding == BindingState.Verified ? "Verified: " + e.BindingDetail + "." : "Not verified: " + (e.BindingDetail ?? "no measurement") + ".")
                : $"{e.Task}: CPU" + (e.Reason != null ? $" ({e.Reason})" : "");
            _live.Children.Add(StatusLine(e.OnGpu && e.Binding == BindingState.Verified ? "ok" : e.CpuByDesign ? "info" : e.OnGpu ? "warn" : "bad", line));
        }
    }

    private async Task RunTestAsync()
    {
        if (_testing) return;
        if (PhotoIndexJob.IsRunning) { _testStatus.Text = "A photo analysis is running; run the test after it finishes."; return; }
        _testing = true; _run.IsEnabled = false; _bar.Visibility = Visibility.Visible; _results.Children.Clear(); _testStatus.Text = "Preparing...";
        var svc = AppState.Services; var dev = DupScout.Core.AppServices.DeviceFromSettings(svc.Settings);
        svc.Photos.ReleaseEngines();
        try
        {
            var rep = await Task.Run(() => GpuTest.Run(svc.Models, dev, svc.Log, m => Dispatcher.BeginInvoke(() => _testStatus.Text = m)));
            _last = rep; ShowReport(rep); _copy.IsEnabled = true;
        }
        catch (Exception ex) { _testStatus.Text = "The test could not finish: " + ex.Message; }
        finally { _testing = false; _run.IsEnabled = true; _bar.Visibility = Visibility.Collapsed; RefreshLive(); }
    }

    private void ShowReport(GpuTestReport r)
    {
        _results.Children.Clear();
        if (r.ModeError != null) { _testStatus.Text = "Not run: " + r.ModeError; _results.Children.Add(StatusLine("bad", r.ModeError)); return; }
        var gpuModels = r.Models.Where(m => m.Limitation == null).ToList();
        bool cpuMode = r.Mode == "CPU only";
        if (cpuMode)
        {
            _testStatus.Text = "CPU only: models ran on the CPU as chosen (no graphics card was used).";
            foreach (var m in gpuModels) _results.Children.Add(StatusLine("info", $"{m.Task}: CPU, {m.MsPerRunGpu:0.0} ms per picture"));
        }
        else
        {
            bool ok = r.AllVerified && gpuModels.Count > 0;
            _testStatus.Text = (ok ? $"Verified: {r.SelectedAdapter} ran every model that can use a graphics card." : r.AnyOnWrongCard ? "A model ran on a different card than the one selected." : "Not everything could be verified. Details below.") + (r.NvidiaSmi != null ? "  Driver: " + r.NvidiaSmi + "." : "");
            if (ok)
            {
                _results.Children.Add(StatusLine("ok", $"{r.SelectedAdapter}: active (selected card, verified by video-memory measurement)"));
                _results.Children.Add(StatusLine("ok", "DirectML: active"));
                _results.Children.Add(StatusLine("ok", "CPU fallback: not used for model inference"));
            }
            foreach (var m in r.Models)
            {
                if (m.Limitation != null) { _results.Children.Add(StatusLine("info", $"{m.Task}: CPU. {m.Limitation}")); continue; }
                if (m.Error != null) { _results.Children.Add(StatusLine("bad", $"{m.Task}: {m.Error}")); continue; }
                string detail = $"{m.Task}: {(m.RanOnGpu ? "running on " + m.AdapterName : m.Device)}. {m.BindingDetail}. {m.NodesGpu} operation groups on DirectML, {m.NodesCpu} on the CPU ({m.GpuTimeShare:P0} of kernel time on DirectML). {m.MsPerRunGpu:0.0} ms per picture on the card vs {m.MsPerRunCpu:0.0} ms on the CPU. Video memory +{m.VramChosenMb} MB on the selected card, +{m.VramOtherMb} MB on any other. {m.RepeatNote}. {m.CleanupNote}.";
                _results.Children.Add(StatusLine(m.RanOnGpu && m.Binding == BindingState.Verified ? "ok" : "warn", detail));
            }
        }
    }

    internal static string ReportText(GpuTestReport r)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"DupScout GPU test {r.AtUtc:u}");
        sb.AppendLine($"Mode: {r.Mode}; selected card: {r.SelectedAdapter ?? "none"} {r.SelectedAdapterId} ({r.SelectedVramMb} MB); backend: {r.Backend}; error: {r.ModeError ?? "none"}; driver: {r.NvidiaSmi ?? "n/a"}");
        foreach (var g in r.Adapters) sb.AppendLine($"  adapter #{g.Index}: {g.Name} [{g.Vendor}] {g.StableId} luid_0x{(g.Luid >> 32):X8}_0x{(g.Luid & 0xFFFFFFFF):X8} dedicated {g.DedicatedVramBytes / 1048576} MB software={g.IsSoftware}");
        foreach (var m in r.Models)
            sb.AppendLine($"* {m.Task} [{m.ModelId}]: {m.Device}; binding {m.Binding}: {m.BindingDetail}; DirectML ops {m.NodesGpu}, CPU ops {m.NodesCpu}, DirectML time share {m.GpuTimeShare:P0}; VRAM selected +{m.VramChosenMb} MB, other +{m.VramOtherMb} MB; {m.MsPerRunGpu:0.0} ms vs CPU {m.MsPerRunCpu:0.0} ms; NVIDIA peak {m.NvidiaPeakUtilPercent:0}%; {m.RepeatNote}; {m.BatchNote}; {m.CleanupNote}{(m.Limitation != null ? "; LIMITATION: " + m.Limitation : "")}{(m.Error != null ? "; ERROR: " + m.Error : "")}");
        sb.AppendLine("All verified: " + r.AllVerified);
        return sb.ToString();
    }

    // ---- small builders ----
    private TextBlock Text(string t, string style, Thickness? margin = null)
    {
        var tb = new TextBlock { Text = t, TextWrapping = TextWrapping.Wrap, Margin = margin ?? new Thickness(0) };
        tb.SetResourceReference(StyleProperty, style); return tb;
    }

    private void Fact(string label, string value)
    {
        var tb = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 2) };
        tb.Inlines.Add(new Run(label + ": ") { FontWeight = FontWeights.SemiBold }); tb.Inlines.Add(new Run(value));
        tb.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush"); _facts.Children.Add(tb);
    }

    private UIElement StatusLine(string kind, string text)
    {
        var g = new Grid { Margin = new Thickness(0, 3, 0, 3) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) }); g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var glyph = new TextBlock { Text = kind switch { "ok" => "", "warn" => "", "bad" => "", _ => "" }, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) };
        glyph.SetResourceReference(TextBlock.ForegroundProperty, kind switch { "ok" => "SystemFillColorSuccessBrush", "warn" => "SystemFillColorCautionBrush", "bad" => "SystemFillColorCriticalBrush", _ => "TextFillColorSecondaryBrush" });
        var tb = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }; Grid.SetColumn(tb, 1);
        System.Windows.Automation.AutomationProperties.SetName(g, (kind == "ok" ? "Verified. " : kind == "bad" ? "Problem. " : kind == "warn" ? "Not fully verified. " : "") + text);
        g.Children.Add(glyph); g.Children.Add(tb); return g;
    }
}
