using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Animation;
using DupScout.App.Pages;
using DupScout.App.RefSearch;
using DupScout.App.Results;
using DupScout.App.Services;
using DupScout.App.Shell;
using DupScout.App.Shell.Logic;

namespace DupScout.App;

public partial class MainWindow : Window
{
    private readonly ShellViewModel _vm = new();
    private readonly Dictionary<string, UserControl> _cache = new();
    private bool _suppress, _userToggledNav;
    private string _currentPageKey = "";

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _vm;
        var wa = SystemParameters.WorkArea;
        double workW = wa.Width, workH = wa.Height;
        // QA aid: DUPSCOUT_QA_WORKAREA=960x500 pretends the usable screen area is that many DIPs (to check small screens at 150 / 200 % scaling)
        var qaWa = Environment.GetEnvironmentVariable("DUPSCOUT_QA_WORKAREA")?.ToLowerInvariant().Split('x');
        if (qaWa is { Length: 2 } && double.TryParse(qaWa[0], out var qw) && double.TryParse(qaWa[1], out var qh)) { workW = qw; workH = qh; }
        // never taller / wider than the usable screen: the nominal minimum (900x600) shrinks to a small work area so the status bar stays reachable
        var fit = WindowFit.Compute(MinWidth, MinHeight, Width, Height, workW, workH);
        MinWidth = fit.MinWidth; MinHeight = fit.MinHeight; Width = fit.Width; Height = fit.Height;
        InputBindings.Add(new KeyBinding(new RelayCommand(() => ToggleNav(true)), Key.B, ModifierKeys.Control));
        // Ctrl+1..7 = rail items in order, Ctrl+8 AI models, Ctrl+9 Settings, Ctrl+N new scan
        var keys = new[] { Key.D1, Key.D2, Key.D3, Key.D4, Key.D5, Key.D6, Key.D7, Key.D8, Key.D9 };
        // "Sort files" has its own Ctrl+T, so the numbers of the other items did not move
        var targets = NavMap.MainKeys.Where(k => k != "triage").Concat(NavMap.FooterKeys).ToArray();
        for (int i = 0; i < keys.Length && i < targets.Length; i++)
        {
            var k = targets[i];
            InputBindings.Add(new KeyBinding(new RelayCommand(() => Show(k)), keys[i], ModifierKeys.Control));
        }
        InputBindings.Add(new KeyBinding(new RelayCommand(() => Show("newscan")), Key.N, ModifierKeys.Control));
        InputBindings.Add(new KeyBinding(new RelayCommand(() => Show("triage")), Key.T, ModifierKeys.Control));
        // the review screen's shortcuts work wherever the focus is in the window
        PreviewKeyDown += (_, e) => { if (CurrentTriage is { } t && t.HandleKey(e)) e.Handled = true; };
        PreviewMouseDown += (_, e) => { if (CurrentTriage is { } t && t.HandleMouse(e.ChangedButton)) e.Handled = true; };

        AppState.Navigate = key => Dispatcher.Invoke(() => Show(key));
        var runner = ScanRunner.Instance;
        runner.Changed += () => _vm.UpdateFromRunner(runner);
        runner.Finished += OnScanFinished;
        _vm.UpdateFromRunner(runner);
        _vm.UpdateTools();
        SystemMonitor.Instance.Start();
        ScheduleService.Instance.Start();

        Loaded += OnLoaded;
        Activated += (_, _) => { if (!ScanRunner.Instance.IsRunning) _vm.UpdateTools(); };
        SizeChanged += (_, _) => AutoCollapse();
        Closing += OnClosing;
        Closed += (_, _) => Application.Current.Shutdown();
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        AutoCollapse();
        if (Environment.GetEnvironmentVariable("DUPSCOUT_QA_OPAQUE") == "1")      // documentation screenshots: the off-screen renderer does not draw Mica, so paint the window background
            Background = (System.Windows.Media.Brush)FindResource("SolidBackgroundFillColorBaseBrush");
        Show(App.StartPage ?? (App.TriageFolder != null ? "triage" : "dashboard"));
        if (App.TriageFolder != null && CurrentTriage is { } triage) _ = triage.StartOn(App.TriageFolder);
        if (App.DropFolders.Count > 0) Navigation.StartNewScanWith(App.DropFolders);
        if (!string.IsNullOrWhiteSpace(App.AutoScanFolder))
        {
            var o = ScheduleService.Clone(AppState.Services.Settings.LastScan);
            o.Roots = new List<string> { App.AutoScanFolder! };
            o.MinSizeBytes = Math.Max(1, o.MinSizeBytes);
            if (ScanRunner.Instance.Start(o, "Command line") && App.StartPage == null) Show("progress");
        }
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (App.ForceExit) return;
        var sorting = _cache.TryGetValue("triage", out var page) ? page as Triage.TriagePage : null;
        if (!MayClose(sorting)) { e.Cancel = true; return; }
        sorting?.CloseForExit();          // only now: a "No" to any question above must leave the session usable
    }

    private static bool MayClose(Triage.TriagePage? sorting)
    {
        if (sorting?.HasPendingMoves == true)
        {
            if (!Dialogs.Confirm("Files are still being moved", "Sorted files are still being moved.\n\nIf you close now, moves that have not started are cancelled and a half-copied file is removed; its original stays where it is.\n\nClose anyway?", "Close"))
                return false;
        }
        else if (DupScout.Core.Quarantine.QuarantineService.AnyOperationRunning)
        {
            // a move or restore ends in a verified state either way (an interrupted one is reconciled at the next start), but waiting is better than relying on that
            return Dialogs.Confirm("Files are being moved", "DupScout is moving or restoring files right now.\n\nIf you close it now, the file it is working on may be left half done (nothing is lost: it is checked and repaired the next time DupScout starts).\n\nClose anyway?");
        }
        return !ScanRunner.Instance.IsRunning || Dialogs.Confirm("A scan is still running",
            "Closing DupScout will stop the scan.\n\nWork finished so far is saved in the index, so your next scan of the same folders continues quickly.\n\nClose anyway?");
    }

    private Triage.TriagePage? CurrentTriage => _currentPageKey == "triage" && PageHost.Children.Count > 0 ? PageHost.Children[0] as Triage.TriagePage : null;

    private (WindowStyle Style, WindowState State)? _beforeFullScreen;

    /// <summary>Full screen for looking at one file: the window chrome, the rail and the status bar go away. Nothing is moved in the visual tree, so a playing video keeps playing.</summary>
    private void SetFullScreen(bool on)
    {
        if (on == (_beforeFullScreen != null)) return;
        if (on)
        {
            _beforeFullScreen = (WindowStyle, WindowState);
            WindowState = WindowState.Normal;          // a maximised window keeps the taskbar uncovered unless it is maximised again without a border
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Maximized;
        }
        else
        {
            var (style, state) = _beforeFullScreen!.Value;
            _beforeFullScreen = null;
            WindowStyle = style;
            WindowState = state;
        }
        NavColumn.BeginAnimation(ColumnDefinition.WidthProperty, null);
        NavColumn.Width = new GridLength(on ? 0 : _vm.NavWidth);
        StatusBar.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnScanFinished(DupScout.Core.Models.ScanSummary? summary) => _vm.UpdateTools();

    // ---------- navigation ----------
    private void NavList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress || e.AddedItems.Count == 0 || e.AddedItems[0] is not NavItem item) return;
        Show(item.Key);
    }

    private void FooterList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress || e.AddedItems.Count == 0 || e.AddedItems[0] is not NavItem item) return;
        Show(item.Key);
    }

    private void Chip_Click(object sender, RoutedEventArgs e) => Show("progress");

    private void ToggleNav_Click(object sender, RoutedEventArgs e) => ToggleNav(true);

    private void ToggleNav(bool user)
    {
        if (user) _userToggledNav = true;
        _vm.IsExpanded = !_vm.IsExpanded;
        AnimateNav();
    }

    private void AnimateNav()
    {
        var from = NavColumn.Width.Value;
        NavColumn.BeginAnimation(ColumnDefinition.WidthProperty, null);
        NavColumn.Width = new GridLength(_vm.NavWidth);
        if (Math.Abs(from - _vm.NavWidth) < 1 || !IsLoaded || !Motion.Enabled) return;
        // brief slide: the column width animates from the previous width to the new one
        var a = new GridLengthAnimation { From = new GridLength(from), To = new GridLength(_vm.NavWidth), Duration = TimeSpan.FromMilliseconds(140), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        a.Completed += (_, _) => { NavColumn.BeginAnimation(ColumnDefinition.WidthProperty, null); NavColumn.Width = new GridLength(_vm.NavWidth); };
        NavColumn.BeginAnimation(ColumnDefinition.WidthProperty, a);
    }

    private void AutoCollapse()
    {
        if (_userToggledNav) return;
        bool wantExpanded = ActualWidth >= 1040;
        if (wantExpanded != _vm.IsExpanded) { _vm.IsExpanded = wantExpanded; NavColumn.Width = new GridLength(_vm.NavWidth); }
    }

    private void Show(string key)
    {
        var target = NavMap.Resolve(key, ScanRunner.Instance.ShowProgressView, ResultsHostPage.Handles);
        key = string.IsNullOrWhiteSpace(key) ? "dashboard" : key.ToLowerInvariant();
        string navKey = target.NavKey, pageKey = target.PageKey;
        // leaving a finished scan's completion card returns "Scan" to its normal form
        if (_currentPageKey == "progress" && key != "progress" && key != "newscan" && !ScanRunner.Instance.IsRunning) ScanRunner.Instance.Dismiss();
        // the unknown-key fallback above sends us home; keep page key consistent with it
        if (!NavMap.IsRailKey(navKey)) { navKey = "dashboard"; pageKey = "dashboard"; }

        _suppress = true;
        NavList.SelectedItem = _vm.Items.FirstOrDefault(i => i.Key == navKey);
        FooterList.SelectedItem = _vm.FooterItems.FirstOrDefault(i => i.Key == navKey);
        _vm.Selected = _vm.Find(navKey);
        _suppress = false;

        if (!_cache.TryGetValue(pageKey, out var page))
        {
            page = Create(pageKey);
            _cache[pageKey] = page;
        }
        if (page is ResultsHostPage rh) rh.Select(key);
        bool changed = pageKey != _currentPageKey || PageHost.Children.Count == 0;
        if (changed)
        {
            PageHost.Children.Clear();
            PageHost.Children.Add(page);
            _currentPageKey = pageKey;
            if (Motion.Enabled) PageHost.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            else PageHost.BeginAnimation(OpacityProperty, null);
        }
        if (page is IPageLifecycle lc) { try { lc.OnShown(); } catch (Exception ex) { AppState.Services.Log.Error("Page refresh failed: " + pageKey, ex); } }
        if (changed) page.Focus();
        if (double.TryParse(Environment.GetEnvironmentVariable("DUPSCOUT_SCROLL"), out var off) && off > 0)   // debugging aid for screenshots
            Dispatcher.BeginInvoke(new Action(() => FindScroll(page)?.ScrollToVerticalOffset(off)), System.Windows.Threading.DispatcherPriority.ContextIdle);
    }

    // ---------- drag a folder onto the window: starts "Scan" with it pre-selected ----------
    private static bool HasFiles(DragEventArgs e) => e.Data.GetDataPresent(DataFormats.FileDrop);

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (e.Handled) return;
        e.Effects = HasFiles(e) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Handled || e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
        e.Handled = true;
        if (CurrentTriage is { } triage) { triage.DropFolder(paths); return; }       // dropping here picks the folder to sort, it does not start a scan
        var folders = paths.Where(Directory.Exists).ToList();
        if (folders.Count == 0)
        {
            Dialogs.Info("Folders only", "DupScout scans folders and drives. Drop the folder that contains these files instead.");
            return;
        }
        if (ScanRunner.Instance.IsRunning) { Dialogs.Info("A scan is already running", "Wait for it to finish (or stop it), then drop the folder again."); return; }
        ScanRunner.Instance.Dismiss();
        Navigation.StartNewScanWith(folders);
    }

    private static ScrollViewer? FindScroll(DependencyObject d)
    {
        if (d is ScrollViewer sv) return sv;
        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(d); i++)
            if (FindScroll(System.Windows.Media.VisualTreeHelper.GetChild(d, i)) is { } r) return r;
        return null;
    }

    private UserControl Create(string key)
    {
        try
        {
            return key switch
            {
                "dashboard" => new DashboardPage(),
                "newscan" => new NewScanPage(),
                "refsearch" => new RefSearchPage(),
                "progress" => new ScanProgressPage(),
                "results" => new ResultsHostPage(),
                "photos" => new DupScout.App.Photos.PhotosPage(),
                "models" => new DupScout.App.Photos.ModelsPage(),
                "quarantine" => new DupScout.App.Quarantine.QuarantinePage(),
                "history" => new HistoryPage(),
                "triage" => CreateTriage(),
                "performance" => new PerformancePage(),
                "settings" => new SettingsPage(),
                _ => new DashboardPage(),
            };
        }
        catch (Exception ex)
        {
            AppState.Services.Log.Error("Could not create page " + key, ex);
            var host = new UserControl();
            host.Content = new TextBlock
            {
                Margin = new Thickness(32), TextWrapping = TextWrapping.Wrap,
                Text = "This page could not be loaded. Your files and scan results are safe. Details were written to the log.\n\n" + ex.Message,
            };
            return host;
        }
    }

    private Triage.TriagePage CreateTriage()
    {
        var page = new Triage.TriagePage();
        page.FullScreenChanged += SetFullScreen;
        return page;
    }

    private sealed class RelayCommand : ICommand
    {
        private readonly Action _a;
        public RelayCommand(Action a) => _a = a;
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => _a();
    }
}

/// <summary>Animates a GridLength (used for the collapsing navigation rail).</summary>
internal sealed class GridLengthAnimation : AnimationTimeline
{
    public override Type TargetPropertyType => typeof(GridLength);
    public GridLength From { get; set; }
    public GridLength To { get; set; }
    public IEasingFunction? EasingFunction { get; set; }
    protected override Freezable CreateInstanceCore() => new GridLengthAnimation();
    public override object GetCurrentValue(object defaultOriginValue, object defaultDestinationValue, AnimationClock animationClock)
    {
        double t = animationClock.CurrentProgress ?? 1;
        if (EasingFunction != null) t = EasingFunction.Ease(t);
        return new GridLength(From.Value + (To.Value - From.Value) * t, GridUnitType.Pixel);
    }
}
