using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using DupScout.App.Controls;
using DupScout.App.Services;
using DupScout.App.Shell;
using DupScout.Core.Ai;
using CoreHw = DupScout.Core.Hardware.HardwareInfo;
using Microsoft.Win32;

namespace DupScout.App.Photos;

/// <summary>
/// AI models (optional): a card per model with what it is for in plain words, status, size, licence, the device it uses and Install / Verify / Remove / Import.
/// Also a hardware card (CPU, memory, graphics card, video memory) and where the user picks Automatic, CPU only, or a specific graphics card.
/// Built in code to keep the many small cards simple. Presentation only: the catalogue and the model store decide what a model is.
/// </summary>
public sealed class ModelsPage : UserControl, IPageLifecycle
{
    private static DupScout.Core.AppServices Svc => AppState.Services;
    private readonly StackPanel _root = new() { MaxWidth = 980, Margin = new Thickness(32, 24, 32, 32) };

    private sealed class ModelUi
    {
        public Badge Status = null!;
        public TextBlock Message = null!;
        public ProgressBar Bar = null!;
        public Button Install = null!, Remove = null!, Verify = null!, Import = null!, Cancel = null!;
        public bool Verified;
        public CancellationTokenSource? Cts;
    }
    private readonly Dictionary<string, ModelUi> _ui = new();
    private TextBlock _deviceInfo = new();
    private StackPanel _hardware = new();
    private bool _building;

    public ModelsPage()
    {
        var sv = new ScrollViewer { Content = _root }; sv.SetResourceReference(StyleProperty, "PageScroll");
        Content = sv; AutomationProperties.SetName(this, "AI models");
        Build();
    }

    private static bool _autoChecked;
    public void OnShown()
    {
        Refresh();
        if (_autoChecked || Svc.Models.NeedingVerification().Count == 0) return;
        _autoChecked = true;      // once per session: installed models without a current checksum check are verified in the background (damage is reported here and in the log)
        _ = Task.Run(() => Svc.Photos.VerifyPendingModels()).ContinueWith(t => Dispatcher.BeginInvoke(() =>
        {
            Refresh();
            if (t.IsCompletedSuccessfully) foreach (var bad in t.Result) if (_ui.TryGetValue(bad.ModelId, out var u)) SetMessage(u, bad.Summary + " It will not be used until it is installed again.", true);
        }));
    }

    // ---------- small builders ----------
    private static TextBlock T(string text, string style, Thickness? m = null)
    {
        var t = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }; t.SetResourceReference(StyleProperty, style); if (m != null) t.Margin = m.Value; return t;
    }
    private static Border Card(UIElement child, Thickness? margin = null, Thickness? padding = null)
    {
        var b = new Border { Child = child, Margin = margin ?? new Thickness(0, 12, 0, 0), Padding = padding ?? new Thickness(24, 20, 24, 20) };
        b.SetResourceReference(StyleProperty, "Card"); return b;
    }
    private static Button Btn(string text, string style, double padH = 16)
    {
        var b = new Button { Content = text, Padding = new Thickness(padH, 6, padH, 6), Margin = new Thickness(0, 0, 8, 0) };
        b.SetResourceReference(StyleProperty, style); AutomationProperties.SetName(b, text); return b;
    }
    private static TextBlock Glyph(string g, double size = 18, string? fg = "AccentTextFillColorPrimaryBrush")
    {
        var t = new TextBlock { Text = g, FontSize = size, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        t.SetResourceReference(TextBlock.FontFamilyProperty, "IconFont"); if (fg != null) t.SetResourceReference(TextBlock.ForegroundProperty, fg); return t;
    }
    private static FrameworkElement RoundIcon(string glyph)
    {
        var g = new Grid { Width = 44, Height = 44, VerticalAlignment = VerticalAlignment.Top };
        var e = new System.Windows.Shapes.Ellipse { Opacity = 0.12 }; e.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "AccentFillColorDefaultBrush");
        g.Children.Add(e); g.Children.Add(Glyph(glyph, 20)); return g;
    }
    private static Badge MakeBadge(string text, Severity kind, string glyph = "") => new() { Content = text, Kind = kind, Glyph = glyph, Margin = new Thickness(0, 0, 8, 0) };
    private static (string Purpose, string Glyph) Plain(ModelRole r) => r switch
    {
        ModelRole.SimilarPhotos => ("Find look-alike photos", ""),
        ModelRole.TextSearch => ("Search photos by description", ""),
        ModelRole.Objects => ("Spot people, pets and things in photos", ""),
        _ => ("Find where faces are (no recognition)", ""),
    };

    private void Build()
    {
        _building = true;
        _root.Children.Add(new PageHeader { Title = "AI models", Description = "Optional extras for the Photos page. DupScout finds exact and edited copies without any of them." });
        _root.Children.Add(new InfoBarControl
        {
            Severity = Severity.Info, Margin = new Thickness(0, -4, 0, 0),
            Message = "Install only what you want, remove any model at any time. Downloads start only when you press Install, fetch exactly the listed files over HTTPS, send nothing about you or your photos, and are checked against a checksum. Offline? Import the files from a folder instead.",
        });

        // ---- hardware card ----
        _hardware = new StackPanel();
        _root.Children.Add(Card(_hardware));

        // ---- where models run: one shared control (also in Settings) so there is a single saved choice ----
        _deviceInfo = new TextBlock();   // legacy label, no longer shown
        _root.Children.Add(new DupScout.App.Controls.GpuSettingsPanel());

        _root.Children.Add(new SectionHeader { Title = "Models", Description = "Each model is independent. Nothing here changes your files." });
        foreach (var m in ModelCatalog.All) _root.Children.Add(ModelCard(m));
        _building = false; Refresh();
    }

    private Border ModelCard(ModelInfo m)
    {
        var (purpose, glyph) = Plain(m.Role);
        var ui = new ModelUi();
        _ui[m.Id] = ui;

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(60) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var icon = RoundIcon(glyph); grid.Children.Add(icon);

        var p = new StackPanel(); Grid.SetColumn(p, 1); grid.Children.Add(p);

        // title row: purpose + status badge
        var head = new Grid();
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var titles = new StackPanel();
        titles.Children.Add(T(purpose, "SubtitleText"));
        titles.Children.Add(T(m.Name, "Caption", new Thickness(0, 1, 0, 0)));
        head.Children.Add(titles);
        ui.Status = MakeBadge("Not installed", Severity.Neutral); ui.Status.Margin = new Thickness(12, 2, 0, 0); ui.Status.VerticalAlignment = VerticalAlignment.Top;
        Grid.SetColumn(ui.Status, 1); head.Children.Add(ui.Status);
        p.Children.Add(head);

        var what = T(m.WhatItDoes, "BodySecondary", new Thickness(0, 8, 0, 0)); what.FontSize = 13;
        p.Children.Add(what);

        // facts: size, licence, device, memory
        string deviceText = m.VramMb > 0 ? "CPU or graphics card" : "CPU";
        var facts = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        facts.Children.Add(MakeBadge($"{m.TotalBytes / 1048576.0:N0} MB download", Severity.Neutral, ""));
        facts.Children.Add(MakeBadge($"Licence: {m.License}", Severity.Neutral, ""));
        facts.Children.Add(MakeBadge($"Runs on: {deviceText}", Severity.Neutral, ""));
        facts.Children.Add(MakeBadge($"About {m.RamMb} MB memory while running", Severity.Neutral, ""));
        p.Children.Add(facts);
        p.Children.Add(T(m.Needs, "Caption", new Thickness(0, 8, 0, 0)));

        var exp = new Expander { Header = "Details: version, licence note, source, speed", Margin = new Thickness(-8, 8, 0, 0) };
        AutomationProperties.SetName(exp, "Details of " + m.Name);
        exp.Content = T($"Version: {m.Version}\nLicence: {m.License}. {m.LicenseNote}\nSource: {m.Source}\nSpeed: {m.Speed}\nFiles: {string.Join(", ", m.Files.Select(f => $"{f.Name} ({f.Bytes / 1048576.0:N1} MB, SHA-256 {f.Sha256[..12]}...)"))}\nWorks offline once installed. Runs on this computer only.", "Caption", new Thickness(8, 6, 0, 0));
        p.Children.Add(exp);

        ui.Message = T("", "BodySecondary", new Thickness(0, 10, 0, 0)); ui.Message.FontSize = 13;
        ui.Message.SetValue(AutomationProperties.LiveSettingProperty, AutomationLiveSetting.Polite);
        ui.Bar = new ProgressBar { Height = 6, Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed, Maximum = 1 };
        ui.Bar.SetResourceReference(StyleProperty, "BarProgress");
        AutomationProperties.SetName(ui.Bar, "Download progress of " + m.Name);
        var row = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
        ui.Install = Btn("Install", "PrimaryButton", 20);
        ui.Import = Btn("Import from folder...", "SecondaryButton");
        ui.Verify = Btn("Verify files", "SecondaryButton");
        ui.Remove = Btn("Remove", "DangerButton");
        ui.Cancel = Btn("Cancel download", "SecondaryButton"); ui.Cancel.Visibility = Visibility.Collapsed;
        foreach (var b in new[] { ui.Install, ui.Cancel, ui.Import, ui.Verify, ui.Remove }) row.Children.Add(b);
        p.Children.Add(ui.Message); p.Children.Add(ui.Bar); p.Children.Add(row);

        ui.Install.Click += async (_, _) =>
        {
            long partial = Svc.Models.PartialBytes(m.Id); var st0 = Svc.Models.State(m.Id);
            string verb = st0.Outdated ? "Update" : partial > 0 ? "Resume the download of" : "Download";
            string size = partial > 0 ? $"{(m.TotalBytes - Math.Min(partial, m.TotalBytes)) / 1048576.0:N1} MB are left to download ({partial / 1048576.0:N1} MB were saved earlier)" : $"{m.TotalBytes / 1048576.0:N1} MB";
            if (!Dialogs.Confirm($"{verb} {m.Name}?", $"DupScout will download {size} from {new Uri(m.Files[0].Url).Host} ({m.Files.Count} file{(m.Files.Count == 1 ? "" : "s")}). It needs that much free disk space plus 20 %. Nothing about you or your photos is sent. A dropped connection is retried and resumed, and the files are verified before use." + (st0.Outdated ? " Photos analysed with the old version of this model will be analysed again with the new one." : "") + " Continue?")) return;
            ui.Install.IsEnabled = false; ui.Import.IsEnabled = false; ui.Verify.IsEnabled = false; ui.Remove.IsEnabled = false;
            ui.Cancel.Visibility = Visibility.Visible; ui.Cancel.IsEnabled = true; ui.Bar.Visibility = Visibility.Visible; ui.Bar.Value = 0; ui.Verified = false;
            SetMessage(ui, "Starting download...", false);
            ui.Cts = new CancellationTokenSource();
            try
            {
                await new ModelDownloader(Svc.Models).InstallAsync(m, new Progress<DownloadProgress>(p => { ui.Bar.Value = p.Fraction; ui.Message.Text = Describe(p); }), ui.Cts.Token);
                Svc.Photos.ReleaseEngines();
                var dropped = Svc.Photos.ReconcileModels();       // results made by a different version of this model are removed, never mixed with the new ones
                ui.Cts = null; ui.Bar.Visibility = Visibility.Collapsed; ui.Cancel.Visibility = Visibility.Collapsed; Refresh();
                SetMessage(ui, "Installed and verified." + (dropped.Count > 0 ? " Results made by the previous version of this model were removed; analyse your photos again to use the new one." : ""), false);
                return;
            }
            catch (OperationCanceledException)
            {
                ui.Cts = null; ui.Bar.Visibility = Visibility.Collapsed; ui.Cancel.Visibility = Visibility.Collapsed; Refresh(keepMessage: true);
                long saved = Svc.Models.PartialBytes(m.Id);
                SetMessage(ui, saved > 0 ? $"Download paused. Nothing was installed; {saved / 1048576.0:N1} MB are saved, press Resume download to continue." : "Download cancelled. Nothing was installed.", false);
                return;
            }
            catch (Exception ex)
            {
                var kind = (ex as ModelDownloadException)?.Kind.ToString() ?? "Unexpected";
                Svc.Log.Error("Model download failed (" + kind + ")", ex);
                ui.Cts = null; ui.Bar.Visibility = Visibility.Collapsed; ui.Cancel.Visibility = Visibility.Collapsed; Refresh(keepMessage: true);
                long saved = Svc.Models.PartialBytes(m.Id);
                bool offline = (ex as ModelDownloadException)?.Kind == DownloadFailure.Offline;
                SetMessage(ui, (ex is ModelDownloadException ? ex.Message : "The download did not finish: " + ex.Message) + " Nothing was installed." + (saved > 0 && !(ex is ModelDownloadException { Kind: DownloadFailure.Checksum }) ? $" Your progress ({saved / 1048576.0:N1} MB) is saved: press Resume download to continue." : "") + (offline ? "" : " You can also import the files from a folder."), true);
            }
        };
        ui.Cancel.Click += (_, _) => { try { ui.Cts?.Cancel(); } catch { } ui.Cancel.IsEnabled = false; };
        ui.Import.Click += (_, _) =>
        {
            var dlg = new OpenFolderDialog { Title = $"Choose the folder that contains: {string.Join(", ", m.Files.Select(f => f.Name))}" };
            if (dlg.ShowDialog() != true) return;
            try { Svc.Models.Import(m.Id, dlg.FolderName); Svc.Photos.ReleaseEngines(); var dropped = Svc.Photos.ReconcileModels(); ui.Verified = true; Refresh(); if (dropped.Count > 0) SetMessage(ui, "Imported and verified. Results made by the previous version of this model were removed; analyse your photos again to use the new one.", false); }
            catch (Exception ex) { Refresh(keepMessage: true); SetMessage(ui, "Import failed: " + ex.Message, true); }
        };
        ui.Verify.Click += async (_, _) =>
        {
            ui.Verify.IsEnabled = false; ui.Install.IsEnabled = false; ui.Remove.IsEnabled = false; ui.Import.IsEnabled = false;
            ui.Bar.Visibility = Visibility.Visible; ui.Bar.Value = 0; SetMessage(ui, "Checking every file against its published SHA-256...", false);
            var prog = new Progress<double>(f => ui.Bar.Value = f);
            VerifyResult res;
            try { res = await Task.Run(() => Svc.Models.Verify(m, prog)); }
            catch (Exception ex) { Svc.Log.Error("Model verification failed", ex); ui.Bar.Visibility = Visibility.Collapsed; Refresh(keepMessage: true); SetMessage(ui, "The check could not be completed: " + ex.Message, true); return; }
            ui.Bar.Visibility = Visibility.Collapsed;
            Svc.Photos.NoteVerification(res); ui.Verified = res.Ok;
            Refresh(keepMessage: true);
            SetMessage(ui, res.Summary + (res.Ok ? "" : " It will not be used until it is installed again."), !res.Ok);
        };
        ui.Remove.Click += (_, _) =>
        {
            if (!Dialogs.Confirm($"Remove {m.Name}?", "The model files and everything this model produced for your photos (its index entries, face templates and automatic groups) will be deleted. Names and corrections you made stay. Your photos and albums are not touched. You can install it again later.")) return;
            Svc.Photos.ReleaseEngines(); Svc.Models.Remove(m.Id); ui.Verified = false;
            Svc.Photos.RemoveResultsOf(m.Role);      // index entries, face templates and automatic groups of this model go; names and your corrections stay for a reinstall
            Refresh();
        };
        return Card(grid);
    }

    private static string Describe(DownloadProgress p)
    {
        switch (p.Phase)
        {
            case "Downloading":
                var eta = p.Remaining is { } r ? (r.TotalMinutes >= 1 ? $", about {Math.Ceiling(r.TotalMinutes):0} min left" : ", under a minute left") : "";
                var speed = p.BytesPerSecond > 1 ? $", {p.BytesPerSecond / 1048576.0:0.0} MB/s" : "";
                return $"Downloading {p.File}: {p.DoneBytes / 1048576.0:N0} of {p.TotalBytes / 1048576.0:N0} MB ({p.Fraction:P0}){speed}{eta}" + (p.Attempt > 1 ? $" (attempt {p.Attempt})" : "");
            case "Waiting to retry": return p.Note ?? "Connection problem; trying again...";
            case "Verifying": return p.Note ?? "Checking the downloaded files...";
            case "Installing": return "Installing...";
            default: return p.Phase;
        }
    }

    private static void SetMessage(ModelUi ui, string text, bool error)
    {
        ui.Message.Text = text; ui.Message.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        ui.Message.SetResourceReference(TextBlock.ForegroundProperty, error ? "SystemFillColorCriticalBrush" : "TextFillColorSecondaryBrush");
    }

    private void Refresh(bool keepMessage = false)
    {
        foreach (var m in ModelCatalog.All)
        {
            if (!_ui.TryGetValue(m.Id, out var u)) continue;
            var st = Svc.Models.State(m.Id);
            bool busy = u.Cts != null; long partial = Svc.Models.PartialBytes(m.Id);
            bool damaged = Svc.Photos.DamagedModels().Contains(m.Id);
            bool checkedOk = u.Verified || (!st.Unverified && st.LastVerifiedUtc != null);
            if (st.Installed && damaged)
            {
                u.Status.Kind = Severity.Danger; u.Status.Glyph = ""; u.Status.Content = "Damaged: not used";
                if (!keepMessage) SetMessage(u, "The files did not match their checksum, so DupScout does not use this model. Remove it and install it again.", true);
            }
            else if (st.Installed)
            {
                u.Status.Kind = st.Outdated ? Severity.Caution : checkedOk ? Severity.Success : Severity.Info; u.Status.Glyph = "";
                u.Status.Content = st.Outdated ? "Update available" : checkedOk ? "Installed, files verified" : "Installed";
                if (!keepMessage) SetMessage(u, $"Installed ({st.BytesOnDisk / 1048576.0:N1} MB). Ready to use." + (st.Outdated ? " A newer version of this model is available: press Update." : "") + (st.LastVerifiedUtc is { } lv && !st.Unverified ? $" Files last verified {lv.ToLocalTime():d MMM yyyy}." : " Files not verified yet (checked automatically before the next analysis, or press Verify files)."), false);
            }
            else if (st.Outdated)
            {
                u.Status.Kind = Severity.Caution; u.Status.Glyph = ""; u.Status.Content = "Update needed";
                if (!keepMessage) SetMessage(u, $"The installed files are an older version than this DupScout expects. Press Update to download the current version (about {m.TotalBytes / 1048576.0:N0} MB). Results made by the old version are analysed again afterwards.", false);
            }
            else if (st.Problem != null)
            {
                u.Status.Kind = Severity.Danger; u.Status.Glyph = ""; u.Status.Content = "Needs repair";
                if (!keepMessage) SetMessage(u, "Problem: " + st.Problem + ". Remove it and install again.", true);
            }
            else if (partial > 0)
            {
                u.Status.Kind = Severity.Neutral; u.Status.Glyph = ""; u.Status.Content = "Download paused";
                if (!keepMessage) SetMessage(u, $"An earlier download was interrupted: {partial / 1048576.0:N1} of {m.TotalBytes / 1048576.0:N0} MB are saved. Press Resume download to continue (nothing is installed yet).", false);
            }
            else
            {
                u.Status.Kind = Severity.Neutral; u.Status.Glyph = ""; u.Status.Content = "Not installed";
                if (!keepMessage) SetMessage(u, "", false);
            }
            u.Install.Content = st.Installed && !st.Outdated ? "Reinstall" : st.Outdated ? "Update" : partial > 0 ? "Resume download" : "Install";
            if (!busy) { u.Install.IsEnabled = true; u.Import.IsEnabled = true; u.Remove.IsEnabled = st.Installed || st.Problem != null || partial > 0; u.Verify.IsEnabled = st.Installed; }
            u.Install.SetResourceReference(StyleProperty, st.Installed && !st.Outdated ? "SecondaryButton" : "PrimaryButton");
        }
        FillHardware();
        var rep = Svc.Photos.EngineReport();
        var gp = CoreHw.GetGpus().Where(g => !g.IsSoftware).Select(g => g.Name).ToList();
        _deviceInfo.Text = (gp.Count == 0 ? "Graphics cards found: none usable for AI.  " : "Graphics cards found: " + string.Join("; ", gp) + ".  ") + (rep.Count == 0 ? "No model is loaded right now." : "Running now: " + string.Join("; ", rep) + ".");
    }

    private void FillHardware()
    {
        _hardware.Children.Clear();
        var cpu = CoreHw.GetCpu(); long ram = CoreHw.GetTotalRamBytes();
        var gpus = CoreHw.GetGpus().Where(g => !g.IsSoftware).ToList();
        var best = CoreHw.PickBestGpu();
        _hardware.Children.Add(T("This computer", "SubtitleText"));
        _hardware.Children.Add(T("What the models have to work with. Read from Windows; nothing is sent anywhere.", "Caption", new Thickness(0, 2, 0, 12)));
        var g = new UniformGrid { Columns = 4 };
        StackPanel Cell(string label, string value, string? sub = null)
        {
            var sp = new StackPanel { Margin = new Thickness(0, 0, 12, 0) };
            sp.Children.Add(T(label, "Caption"));
            var v = T(value, "BodyStrong", new Thickness(0, 2, 0, 0)); v.ToolTip = value; sp.Children.Add(v);
            if (sub != null) sp.Children.Add(T(sub, "Caption", new Thickness(0, 1, 0, 0)));
            return sp;
        }
        g.Children.Add(Cell("Processor", cpu.Name, $"{cpu.LogicalCores} threads"));
        g.Children.Add(Cell("Memory", ram > 0 ? Fmt.Bytes(ram) : "unknown"));
        g.Children.Add(Cell("Graphics card", best?.Name ?? (gpus.FirstOrDefault()?.Name ?? "none found"), gpus.Count > 1 ? $"+{gpus.Count - 1} more" : best?.Vendor));
        g.Children.Add(Cell("Video memory", best != null && best.DedicatedVramBytes > 0 ? Fmt.Bytes(best.DedicatedVramBytes) : "unknown", best != null ? "dedicated" : null));
        _hardware.Children.Add(g);
    }
}
