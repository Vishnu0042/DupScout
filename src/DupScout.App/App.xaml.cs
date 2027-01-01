#pragma warning disable WPF0001 // Application.ThemeMode (built-in Fluent theme) is marked experimental in .NET 10
using System.Windows;
using DupScout.App.Pages;
using DupScout.App.Services;
using DupScout.Core;
using DupScout.Core.Infrastructure;

namespace DupScout.App;

/// <summary>
/// Startup switches (debugging / automation):
///   --scheduled "name"  run that saved schedule with no window, then exit
///   --page key          start on a page (dashboard, newscan, refsearch, results, exact, images, videos, documents, audio, allfiles, review, photos, models, quarantine, history, performance, settings, progress)
///   --drop folder       (QA aid) as if that folder was dropped on the window: opens Scan with it pre-selected (repeatable)
///   --size WxH          (QA aid) open the window at that size, e.g. 900x600
///   --scan folder       start a scan of that folder immediately and show progress
///   --ref file          (with --page refsearch) pre-fill the reference file of "Find similar to file"
///   --search-in folder  (with --ref) folder to search in; the search starts automatically when both are given
///   --theme light|dark|system   override the theme for this run only (not saved)
///   --group id|first    (QA aid, with --page exact|modified|...) open that group's decision view once the results have loaded
///   --compare a b [--mode sbs|overlay|heatmap|regions|pixels|ssim|matches|alignment]   (QA aid) open the compare window for two files
///   --screenshot file.png [--screenshot-delay ms]   render the main window to a PNG and exit (QA aid)
///   --keys "focus,Down,Enter,..." [--keys-at ms] [--keys-log file]   (QA aid) raise those plain key presses on the focused element and log where focus went (see Services/QaKeys.cs)
///   --dpi N             (QA aid, EMULATION) pretend the screen is N percent (100-300): --size then means physical pixels, the window gets size/scale DIPs and the screenshot is rendered at 96*N/100 dpi
/// </summary>
public partial class App : Application
{
    /// <summary>True while the QA screenshot switch is closing the app: skips the "scan is still running" prompt.</summary>
    public static bool ForceExit { get; private set; }
    public static string? StartPage { get; private set; }
    /// <summary>--drop folder (repeatable): behaves as if the folder was dropped on the window (opens Scan with it pre-selected).</summary>
    public static List<string> DropFolders { get; } = new();
    public static string? AutoScanFolder { get; private set; }
    /// <summary>--triage &lt;folder&gt;: open "Sort files" and start a session on the folder with the saved destinations.</summary>
    public static string? TriageFolder { get; private set; }
    public static string? StartRefFile { get; private set; }
    public static string? StartSearchIn { get; private set; }
    /// <summary>--group id|first (QA aid): open that group's decision view as soon as the results have loaded.</summary>
    public static string? QaGroup { get; private set; }
    /// <summary>--compare a b [--mode m] (QA aid): open the compare window for two files; the mode is one of sbs, overlay, heatmap, regions, pixels, ssim, matches, alignment.</summary>
    public static (string A, string B)? QaCompare { get; private set; }
    public static string? QaMode { get; private set; }
    private static (int W, int H)? _size;
    /// <summary>Exit code of a headless <c>--scheduled</c> run that could not open its database (busy, too new, read-only): distinct from 1 (scan failed) and 2 (schedule not found).</summary>
    public const int ScheduledDatabaseFailureExitCode = 3;
    private static double _qaScale = 1.0;
    private static bool _showingCrash;
    private static DateTime _lastCrashShown = DateTime.MinValue;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        DispatcherUnhandledException += (_, a) => { a.Handled = true; ReportCrash("UI", a.Exception); };
        AppDomain.CurrentDomain.UnhandledException += (_, a) => ReportCrash("AppDomain", a.ExceptionObject as Exception, terminating: a.IsTerminating);
        TaskScheduler.UnobservedTaskException += (_, a) => { a.SetObserved(); ReportCrash("Task", a.Exception, silent: true); };

        string? scheduled = null, themeOverride = null, shotFile = null, qaKeys = null, qaKeysLog = null; int shotDelayMs = 4000, qaKeysAt = 1800;
        var args = e.Args;
        // diagnostic: run the adapter probe inside THIS executable's process (DXGI adapter order differs between processes) and exit
        for (int i = 0; i + 1 < args.Length; i++)
            if (args[i].Equals("--gpu-diag", StringComparison.OrdinalIgnoreCase))
            {
                var model = System.IO.Path.Combine(DupScout.Core.Infrastructure.AppPaths.ModelDir, "dinov2-small", "model.onnx");
                try { System.IO.File.WriteAllLines(args[i + 1], DupScout.Core.Hardware.GpuDiagnostics.ProbeOrdinals(model)); }
                catch (Exception ex) { System.IO.File.WriteAllText(args[i + 1], "FAILED: " + ex); }
                Shutdown(); return;
            }
        for (int i = 0; i < args.Length; i++)
        {
            bool Has() => i + 1 < args.Length;
            switch (args[i].ToLowerInvariant())
            {
                case "--scheduled" when Has(): scheduled = args[++i]; break;
                case "--page" when Has(): StartPage = args[++i]; break;
                case "--scan" when Has(): AutoScanFolder = args[++i]; break;
                case "--ref" when Has(): StartRefFile = args[++i]; break;
                case "--triage" when Has(): TriageFolder = args[++i]; break;
                case "--search-in" when Has(): StartSearchIn = args[++i]; break;
                case "--group" when Has(): QaGroup = args[++i]; break;
                case "--mode" when Has(): QaMode = args[++i]; break;
                case "--compare" when i + 2 < args.Length: QaCompare = (args[i + 1], args[i + 2]); i += 2; break;
                case "--theme" when Has(): themeOverride = args[++i]; break;
                case "--drop" when Has(): DropFolders.Add(args[++i]); break;
                case "--size" when Has():
                    { var parts = args[++i].ToLowerInvariant().Split('x'); if (parts.Length == 2 && int.TryParse(parts[0], out var sw) && int.TryParse(parts[1], out var sh)) _size = (sw, sh); }
                    break;
                case "--keys" when Has(): qaKeys = args[++i]; break;
                case "--keys-at" when Has(): int.TryParse(args[++i], out qaKeysAt); break;
                case "--keys-log" when Has(): qaKeysLog = args[++i]; break;
                case "--dpi" when Has(): if (double.TryParse(args[++i], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var pct) && pct is >= 100 and <= 300) _qaScale = pct / 100.0; break;
                case "--screenshot" when Has(): shotFile = args[++i]; break;
                case "--screenshot-delay" when Has(): int.TryParse(args[++i], out shotDelayMs); break;
            }
        }

        try { AppState.Services = new AppServices(); AppState.CurrentScanId = AppState.Services.Store.ListScans().FirstOrDefault(s => s.Status == "Completed")?.Id ?? 0; }
        catch (Exception ex)
        {
            LogFallback("Startup failed", ex);
            // A scheduled run has nobody to click a dialog: an invisible modal box would hang the Task Scheduler instance forever. Log it and leave with a distinct exit code.
            if (scheduled != null) { Shutdown(ScheduledDatabaseFailureExitCode); return; }
            // the "profile folder is writable" advice only fits a folder problem, not a database that is busy, too new or read-only (its own message already says what to do)
            var tail = ex is DupScout.Core.Storage.DatabaseOpenException
                ? "\n\nNothing on your drives was changed."
                : "\n\nNothing on your drives was changed. Check that your user profile folder is writable (the app stores its data in %LOCALAPPDATA%\\DupScout) and try again.";
            MessageBox.Show("DupScout could not open its data folder or index database, so it cannot start.\n\n" + ex.Message + tail,
                "DupScout cannot start", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        if (scheduled != null)
        {
            int code = await ScheduleService.RunHeadlessAsync(scheduled);
            Shutdown(code);
            return;
        }

        DupScout.App.Services.A11yDefaults.Register();
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((s, _) => { if (s is Window w) DupScout.App.Services.HighContrastTheme.ApplyTo(w); }));
        ApplyTheme(themeOverride ?? AppState.Services.Settings.Theme);
        SystemParameters.StaticPropertyChanged += (_, a) => { if (a.PropertyName == nameof(SystemParameters.HighContrast)) Current.Dispatcher.BeginInvoke(() => ApplyTheme(_themeName)); };
        var win = new MainWindow();
        if (_size is { } sz) { win.Width = sz.W / _qaScale; win.Height = sz.H / _qaScale; }
        MainWindow = win;
        win.Show();
        if (QaCompare is { } qc) win.Dispatcher.BeginInvoke(new Action(() => DupScout.App.Compare.CompareQa.Open(win, qc.A, qc.B, QaMode)), System.Windows.Threading.DispatcherPriority.ContextIdle);
        if (qaKeys != null) DupScout.App.Services.QaKeys.Start(win, qaKeys, qaKeysAt, qaKeysLog);
        if (shotFile != null) ScheduleScreenshot(win, shotFile, shotDelayMs);
        if (!AppState.Services.Settings.HasSeenWelcome)
        {
            var w = new WelcomeWindow { Owner = win };
            w.ShowDialog();
            AppState.Services.Settings.HasSeenWelcome = true;
            try { AppState.Services.Settings.Save(); } catch (Exception ex) { AppState.Services.Log.Warn("Saving settings failed: " + ex.Message); }
        }
    }

    /// <summary>QA aid: render the window to a PNG after a delay, then exit (works without an interactive desktop).</summary>
    private static void ScheduleScreenshot(Window win, string file, int delayMs)
    {
        var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(delayMs) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            try
            {
                double dpi = 96 * _qaScale;
                var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap((int)Math.Round(win.ActualWidth * _qaScale), (int)Math.Round(win.ActualHeight * _qaScale), dpi, dpi, System.Windows.Media.PixelFormats.Pbgra32);
                rtb.Render(win);
                var enc = new System.Windows.Media.Imaging.PngBitmapEncoder(); enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
                using (var fs = System.IO.File.Create(file)) enc.Save(fs);
                // dialogs that are open (for example the first-run welcome) are saved next to it as <name>-<window type>.png
                foreach (Window other in Current.Windows)
                {
                    if (other == win || !other.IsVisible || other.ActualWidth < 10) continue;
                    var r2 = new System.Windows.Media.Imaging.RenderTargetBitmap((int)Math.Round(other.ActualWidth * _qaScale), (int)Math.Round(other.ActualHeight * _qaScale), dpi, dpi, System.Windows.Media.PixelFormats.Pbgra32);
                    r2.Render(other);
                    var e2 = new System.Windows.Media.Imaging.PngBitmapEncoder(); e2.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(r2));
                    using var f2 = System.IO.File.Create(System.IO.Path.ChangeExtension(file, null) + "-" + other.GetType().Name + ".png"); e2.Save(f2);
                }
            }
            catch (Exception ex) { LogFallback("Screenshot failed", ex); }
            ForceExit = true;
            Current.Shutdown();
        };
        t.Start();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { ScanRunner.Instance.Cancel(); } catch { }
        try { AppState.Services?.Dispose(); } catch { }
        base.OnExit(e);                                                              // raises Exit: a running photo analysis is stopped there
        try { DupScout.Core.AppServices.ReleaseForExit(); } catch { }

        // End here, without unloading the DLLs. The PDF renderer built into Windows releases its graphics device while they unload, after the graphics driver's own
        // threads are already gone: on Intel graphics the driver then span for ever in a process that could not be ended (rare: a few exits in a hundred after a PDF preview).
        // Everything of ours is saved and closed by this point.
        TerminateProcess(GetCurrentProcess(), (uint)e.ApplicationExitCode);
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern bool TerminateProcess(IntPtr process, uint exitCode);

    /// <summary>Switches the built-in Fluent theme: "Light", "Dark" or anything else for the Windows setting.</summary>
    private static string? _themeName;
    public static void ApplyTheme(string? name)
    {
        _themeName = name;
        // Windows high contrast always wins: the framework's Fluent theme then supplies its high-contrast dictionary (every brush key DupScout uses exists there, checked by reading), so an explicit Light/Dark choice must not override it
        var mode = SystemParameters.HighContrast ? ThemeMode.System : name?.ToLowerInvariant() switch { "light" => ThemeMode.Light, "dark" => ThemeMode.Dark, _ => ThemeMode.System };
        Current.ThemeMode = mode;
        foreach (Window w in Current.Windows) w.ThemeMode = mode;
        // Windows high contrast: the framework's own high contrast dictionary leaves the accent colours (link text, primary buttons, info glyphs) unreadable; Themes/HighContrast.xaml re-maps them to system colours
        DupScout.App.Services.HighContrastTheme.Apply(Current, Current.Windows.Cast<Window>().ToList());
        // the framework reacts to a system high contrast switch by itself and may re-merge its own dictionary after ours: once everything has settled, put the fallback last again
        if (SystemParameters.HighContrast || DupScout.App.Services.HighContrastTheme.Forced)
            Current.Dispatcher.BeginInvoke(new Action(() => DupScout.App.Services.HighContrastTheme.Apply(Current, Current.Windows.Cast<Window>().ToList())), System.Windows.Threading.DispatcherPriority.ContextIdle);
    }

    private static void LogFallback(string msg, Exception? ex)
    {
        try { (AppState.Services?.Log ?? new FileLog()).Error(msg, ex); } catch { /* nothing else we can do */ }
    }

    private static void ReportCrash(string source, Exception? ex, bool terminating = false, bool silent = false)
    {
        LogFallback($"Unhandled exception ({source})", ex);
        if (silent || _showingCrash || (DateTime.UtcNow - _lastCrashShown).TotalSeconds < 3) return;
        _showingCrash = true;
        try
        {
            var text = "Something unexpected went wrong in DupScout" + (terminating ? " and it has to close" : "") + ".\n\n" +
                "Your files were not touched, and your scan index and settings are saved. " +
                "Details were written to the log folder (Settings > Data locations).\n\n" + (ex?.Message ?? "");
            Current?.Dispatcher.Invoke(() => MessageBox.Show(text, "DupScout", MessageBoxButton.OK, MessageBoxImage.Warning));
        }
        catch { }
        finally { _showingCrash = false; _lastCrashShown = DateTime.UtcNow; }
    }
}
