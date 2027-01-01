using DupScout.Core.Storage;
using System.Windows.Automation;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using DupScout.App.Controls;
using DupScout.App.Photos.Logic;
using DupScout.App.Services;
using DupScout.App.Shell;
using DupScout.Core.Ai;
using DupScout.Core.Models;

namespace DupScout.App.Photos;

/// <summary>
/// Photo Intelligence (optional, local, never part of duplicate detection): browse by kind, search by description, find photos that look alike,
/// see where the detectors found people and pets, and keep manual albums and labels. This file is the shell of the page; the sections live in
/// PhotosPage.Browse / Similar / People / Library.cs.
/// </summary>
public partial class PhotosPage : UserControl, IPageLifecycle
{
    private enum Section { Browse, Search, Similar, People, Albums, Library }

    private static DupScout.Core.AppServices Svc => AppState.Services;
    private IReadOnlyList<string> Roots => Svc.Settings.PhotoFolders;

    private readonly PhotoSelection _sel = new();
    private Section _section = Section.Browse;
    private IReadOnlyList<PhotoInfo> _catalog = Array.Empty<PhotoInfo>();
    private Dictionary<long, PhotoInfo> _byId = new();
    private PhotoStats _stats = new(0, 0, 0, 0, 0);
    private int _loadVersion;
    private bool _inited, _updating, _hooked, _loadingCatalog;
    private readonly DispatcherTimer _flash = new() { Interval = TimeSpan.FromSeconds(4) };
    private string? _flashText;
    private readonly PeoplePanel _who;

    public PhotosPage()
    {
        InitializeComponent();
        _who = new PeoplePanel(Flash, GoLibrary, GoModels, AnalysePeople); Grid.SetRow(_who, 1); Grid.SetRowSpan(_who, 2); PeopleLeft.Children.Add(_who);
        SizeChanged += Page_SizeChanged;
        _who.DetailChanged += detail => { if (_section == Section.People && _pplFilter == "who") PeopleChips.Visibility = detail || !Svc.Settings.PeopleFeaturesEnabled ? Visibility.Collapsed : Visibility.Visible; };
        _sel.Changed += UpdateSelectionBar;
        foreach (var g in new[] { LibGrid, SimGrid, PplGrid, CollGrid }) { g.Selection = _sel; g.TileContext += ShowTileMenu; }
        _flash.Tick += (_, _) => { _flash.Stop(); _flashText = null; UpdateSelectionBar(); };
        Unloaded += (_, _) => { PhotoIndexJob.Finished -= OnIndexFinished; _hooked = false; _pump.Stop(); };
    }

    public void OnShown()
    {
        if (!_hooked) { PhotoIndexJob.Finished += OnIndexFinished; _hooked = true; }
        if (!_inited) { InitControls(); _inited = true; }
        _updating = true; PeopleToggle.IsChecked = Svc.Settings.PeopleFeaturesEnabled; _updating = false;
        var first = Roots.Count == 0 ? Section.Library : Section.Browse;
        var qa = Environment.GetEnvironmentVariable("DUPSCOUT_PHOTOS_SECTION");      // QA aid for screenshots (documented in V4_PHOTOS_UX.md)
        if (qa != null && Enum.TryParse<Section>(qa, true, out var qs)) first = qs;
        SetSection(first);
        UpdateIndexUi();
        _ = ReloadAsync(afterLoad: QaAfterLoad);
    }

    // ---------- compact layout: on short windows the page chrome (description, long rule, margins) must not eat the photos ----------
    private bool _compact;
    private const double CompactBelow = 800;      // the page's own height, never Root's: Root's height changes with its margins, which made the layout flip back and forth around the limit
    private void Page_SizeChanged(object s, SizeChangedEventArgs e)
    {
        bool c = e.NewSize.Height < CompactBelow; if (c == _compact) return;
        _compact = c;
        Root.Margin = c ? new Thickness(28, 10, 28, 8) : new Thickness(28, 20, 28, 14);
        Head.Description = c ? "" : "Browse, search and organise your pictures on this computer. They are only read, never changed, and nothing is uploaded.";
        Head.Margin = c ? new Thickness(0, 0, 0, 8) : new Thickness(0, 0, 0, 20);
        RuleBanner.Margin = c ? new Thickness(0, 0, 0, 8) : new Thickness(0, 0, 0, 12); RuleBanner.Padding = c ? new Thickness(14, 5, 14, 5) : new Thickness(14, 9, 14, 9);
        RuleDetail.Text = c ? "" : "Everything on this page is a best guess from AI models: it never decides that two photos are the same file and nothing here is ever suggested for removal.";
        RuleBanner.ToolTip = c ? "Everything on this page is a best guess from AI models: it never decides that two photos are the same file and nothing here is ever suggested for removal." : null;
        QueryFrame.Height = c ? 150 : 210;
        SegRow.Margin = c ? new Thickness(0, 0, 0, 8) : new Thickness(0, 0, 0, 12);
    }

    protected override void OnPreviewKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.I && System.Windows.Input.Keyboard.Modifiers == System.Windows.Input.ModifierKeys.Control && _section == Section.People && PeopleView.IsVisible)
        { _sideUser = !PeopleSide.IsVisible; ApplySide(); e.Handled = true; return; }
        base.OnPreviewKeyDown(e);
    }

    // ---------- sections ----------
    private void Section_Checked(object s, RoutedEventArgs e)
    {
        if (!_inited || _updating) return;
        if (s is RadioButton { Tag: string t } && Enum.TryParse<Section>(t, out var sec)) ShowSection(sec);
    }

    private RadioButton SegFor(Section s) => s switch { Section.Browse => SegBrowse, Section.Search => SegSearch, Section.Similar => SegSimilar, Section.People => SegPeople, Section.Albums => SegAlbums, _ => SegLibrary };

    private void SetSection(Section s) { _updating = true; SegFor(s).IsChecked = true; _updating = false; ShowSection(s); }

    private void ShowSection(Section s)
    {
        _section = s;
        bool lib = s is Section.Browse or Section.Search;
        LibraryView.Visibility = lib ? Visibility.Visible : Visibility.Collapsed;
        SimilarView.Visibility = s == Section.Similar ? Visibility.Visible : Visibility.Collapsed;
        PeopleView.Visibility = s == Section.People ? Visibility.Visible : Visibility.Collapsed;
        AlbumsView.Visibility = s == Section.Albums ? Visibility.Visible : Visibility.Collapsed;
        SetupView.Visibility = s == Section.Library ? Visibility.Visible : Visibility.Collapsed;
        switch (s)
        {
            case Section.Browse: case Section.Search: ConfigureLibraryMode(); RefreshLibraryView(); if (s == Section.Search) Dispatcher.BeginInvoke(() => QueryBox.Focus(), DispatcherPriority.Input); break;
            case Section.Similar: RefreshSimilar(); break;
            case Section.People: RefreshPeople(); break;
            case Section.Albums: RefreshCollections(); break;
            case Section.Library: RefreshSetup(); break;
        }
        UpdateSelectionBar();
    }

    // ---------- loading the catalogue ----------
    private async Task ReloadAsync(Action? afterLoad = null)
    {
        int v = ++_loadVersion; var roots = Roots.ToList();
        if (roots.Count == 0) { _catalog = Array.Empty<PhotoInfo>(); _byId = new(); _stats = new(0, 0, 0, 0, 0); AfterCatalog(); afterLoad?.Invoke(); return; }
        _loadingCatalog = true; if (_catalog.Count == 0) { RefreshLibraryIfShown(); }
        try
        {
            // the photos first (fast, no model), then the broad kinds (the first time this loads the description model, which takes a few seconds)
            var (cat, stats) = await Task.Run(() => (Svc.Photos.Catalog(roots, classify: false), Svc.Photos.Stats(roots)));
            if (v != _loadVersion) return;
            _catalog = cat; _byId = cat.ToDictionary(p => p.Id); _stats = stats; _loadingCatalog = false;
            if (stats.Text > 0 && Svc.Photos.Has(ModelRole.TextSearch))
            {
                AfterCatalog(); afterLoad?.Invoke(); afterLoad = null;
                var full = await Task.Run(() => Svc.Photos.Catalog(roots, classify: true));
                if (v != _loadVersion) return;
                _catalog = full; _byId = full.ToDictionary(p => p.Id);
            }
        }
        catch (Exception ex) { Svc.Log.Error("Photos catalogue failed", ex); if (v == _loadVersion) { _loadingCatalog = false; CountText.Text = "Could not read your photo list: " + ex.Message; } return; }
        AfterCatalog(); afterLoad?.Invoke();
    }

    private void RefreshLibraryIfShown() { if (_section is Section.Browse or Section.Search) RefreshLibraryView(); }

    private void AfterCatalog()
    {
        BuildFolderFilter();
        switch (_section)
        {
            case Section.Browse: case Section.Search: RefreshLibraryView(); break;
            case Section.Similar: RefreshSimilar(); break;
            case Section.People: RefreshPeople(); break;
            case Section.Albums: RefreshCollections(); break;
            case Section.Library: RefreshSetup(); break;
        }
        UpdateIndexUi();
    }

    // ---------- shared helpers ----------
    private static void SetEmpty(EmptyState es, string glyph, string title, string hint, params (string Text, bool Primary, Action Do)[] actions)
    {
        es.Glyph = glyph; es.Title = title; es.Hint = hint;
        if (actions.Length == 0) { es.ActionContent = null; return; }
        var sp = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        foreach (var (text, primary, act) in actions)
        {
            var b = new Button { Content = text, Margin = new Thickness(5, 0, 5, 0), Padding = new Thickness(18, 7, 18, 7), Style = (Style)Application.Current.FindResource(primary ? "PrimaryButton" : "SecondaryButton") };
            AutomationProperties.SetName(b, text); b.Click += (_, _) => act(); sp.Children.Add(b);
        }
        es.ActionContent = sp;
    }

    private void GoLibrary() => SetSection(Section.Library);
    private void GoModels() => AppState.Navigate?.Invoke("models");
    private void Models_Click(object s, RoutedEventArgs e) => GoModels();
    private void NewScan_Click(object s, RoutedEventArgs e) => AppState.Navigate?.Invoke("newscan");
    private void OpenResults_Click(object s, RoutedEventArgs e) => Navigation.OpenResults("exact");

    private void Flash(string text) { _flashText = text; UpdateSelectionBar(); _flash.Stop(); _flash.Start(); }

    private static string Caption(PhotoInfo p) =>
        $"{p.ModifiedUtc.ToLocalTime():d MMM yyyy}  -  {Fmt.Bytes(p.Size)}";

    private string? Ask(string title, string initial = "")
    {
        var w = new Window { Title = title, Width = 420, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = Window.GetWindow(this), ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false };
        w.SetResourceReference(Window.BackgroundProperty, "SolidBackgroundFillColorBaseBrush");
        var box = new TextBox { Text = initial, MinHeight = 34, FontSize = 14, Margin = new Thickness(0, 10, 0, 16) }; AutomationProperties.SetName(box, title);
        var ok = new Button { Content = "OK", IsDefault = true, Style = (Style)FindResource("PrimaryButton"), MinWidth = 90, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Style = (Style)FindResource("SecondaryButton"), MinWidth = 90 };
        ok.Click += (_, _) => w.DialogResult = true;
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right }; row.Children.Add(ok); row.Children.Add(cancel);
        var head = new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        head.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
        var panel = new StackPanel { Margin = new Thickness(22, 20, 22, 18) }; panel.Children.Add(head); panel.Children.Add(box); panel.Children.Add(row); w.Content = panel;
        w.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        return w.ShowDialog() == true && box.Text.Trim().Length > 0 ? box.Text.Trim() : null;
    }

    // ---------- selection bar and tile menu ----------
    private void UpdateSelectionBar()
    {
        int n = _sel.Count;
        SelBar.Visibility = n > 0 || _flashText != null ? Visibility.Visible : Visibility.Collapsed;
        SelText.Text = _flashText ?? (n == 1 ? "1 photo selected" : $"{n:N0} photos selected");
        SelSimilar.Visibility = n == 1 && Svc.Photos.Has(ModelRole.SimilarPhotos) ? Visibility.Visible : Visibility.Collapsed;
        SelBoxes.Visibility = n == 1 && (Svc.Photos.Has(ModelRole.Objects) || Svc.Photos.Has(ModelRole.Faces)) ? Visibility.Visible : Visibility.Collapsed;
        UseSelectedBtn.IsEnabled = n == 1;
    }

    private void ClearSel_Click(object s, RoutedEventArgs e) { _sel.Clear(); _flashText = null; UpdateSelectionBar(); }
    private string? FirstSelected() => _sel.Paths.FirstOrDefault();
    private void SelReveal_Click(object s, RoutedEventArgs e) { if (FirstSelected() is { } p) ShellActions.RevealInExplorer(p); }
    private void SelSimilar_Click(object s, RoutedEventArgs e) { if (FirstSelected() is { } p) _ = ShowSimilarTo(p); }
    private void SelBoxes_Click(object s, RoutedEventArgs e) { if (FirstSelected() is { } p) ShowBoxes(p); }
    private void SelAddTo_Click(object s, RoutedEventArgs e) => ShowAddToMenu((UIElement)s);

    private void ShowTileMenu(PhotoCard card, FrameworkElement at)
    {
        var m = new ContextMenu { PlacementTarget = at };
        MenuItem Item(string text, Action act, bool enabled = true) { var mi = new MenuItem { Header = text, IsEnabled = enabled }; mi.Click += (_, _) => act(); return mi; }
        int n = _sel.Count;
        m.Items.Add(Item("Show in Explorer", () => ShellActions.RevealInExplorer(card.Path)));
        if (n <= 1)
        {
            m.Items.Add(Item("Find similar photos", () => _ = ShowSimilarTo(card.Path), Svc.Photos.Has(ModelRole.SimilarPhotos)));
            m.Items.Add(Item("Show detection boxes", () => ShowBoxes(card.Path), Svc.Photos.Has(ModelRole.Objects) || Svc.Photos.Has(ModelRole.Faces)));
        }
        var picked = _catalog.Where(p => _sel.Contains(p.Path) || string.Equals(p.Path, card.Path, StringComparison.OrdinalIgnoreCase)).ToList();
        if (picked.Any(p => PhotoBrowse.ActiveFlags(p).Count > 0)) m.Items.Add(Item(n > 1 ? "Mark as fine (stop listing as blurry, dark or over-exposed)" : "Mark as fine (stop listing it as blurry, dark or over-exposed)", () => MarkFine(true)));
        if (picked.Any(p => p.MarkedFine)) m.Items.Add(Item("Remove the fine mark", () => MarkFine(false)));
        m.Items.Add(new Separator());
        var add = new MenuItem { Header = n > 1 ? $"Add {n} photos to..." : "Add to..." }; FillAddMenu(add.Items); m.Items.Add(add);
        if (_section == Section.Albums && _openCollection != null) m.Items.Add(Item("Remove from this list", () => RemoveSelectedFromOpen()));
        m.Items.Add(new Separator());
        m.Items.Add(Item("Copy path", () => { try { Clipboard.SetText(card.Path); } catch { } }));
        m.IsOpen = true;
    }

    private void ShowAddToMenu(UIElement at) { var m = new ContextMenu { PlacementTarget = at, Placement = System.Windows.Controls.Primitives.PlacementMode.Top }; FillAddMenu(m.Items); m.IsOpen = true; }

    private void FillAddMenu(ItemCollection items)
    {
        var paths = _sel.Paths.ToList();
        void Add(long id, string name) { Svc.Store.AddToCollection(id, paths); Flash(paths.Count == 1 ? $"Added 1 photo to \"{name}\"." : $"Added {paths.Count:N0} photos to \"{name}\"."); RefreshCollections(); }
        var nw = new MenuItem { Header = "New album..." };
        nw.Click += (_, _) => { if (Ask("Name of the new album") is { } n) Add(Svc.Store.CreateCollection("album", n), n); };
        items.Add(nw);
        var cols = Svc.Store.ListCollections("album").Concat(Svc.Settings.PeopleFeaturesEnabled ? Svc.Store.ListCollections("person") : new List<CollectionRow>()).ToList();
        if (cols.Count > 0) items.Add(new Separator());
        foreach (var c in cols)
        {
            var id = c.Id; var name = c.Name;
            var mi = new MenuItem { Header = (c.Kind == "album" ? "Album: " : "Label: ") + name }; mi.Click += (_, _) => Add(id, name); items.Add(mi);
        }
    }

    private void ShowBoxes(string path)
    {
        try { new FaceViewWindow(path, Svc.Photos.FacesOf(path), Svc.Photos.ObjectsOf(path)) { Owner = Window.GetWindow(this) }.ShowDialog(); }
        catch (Exception ex) { Svc.Log.Error("Box view failed", ex); Dialogs.Warn("Could not show this photo", ex.Message); }
    }

    // ---------- QA aids (screenshots only; no effect unless the variables are set) ----------
    private void QaAfterLoad()
    {
        if (Environment.GetEnvironmentVariable("DUPSCOUT_PHOTOS_INDEX") is { Length: > 0 } mode && !PhotoIndexJob.IsRunning)
            _ = RunIndex(mode == "quality" ? new IndexOptions(false, false, false, false, Quality: true) : new IndexOptions(true, true, true, mode == "faces", Quality: true));
        if (int.TryParse(Environment.GetEnvironmentVariable("DUPSCOUT_PHOTOS_MARKFINE"), out var markN) && markN > 0)       // QA aid: mark the first n flagged photos as fine
        { foreach (var p in _catalog.Where(p => PhotoBrowse.ActiveFlags(p).Count > 0).Take(markN)) _sel.Set(p.Path, true); MarkFine(true); _sel.Clear(); }
        if (Environment.GetEnvironmentVariable("DUPSCOUT_PHOTOS_QUALITY") is { Length: > 0 } qf)      // QA aids: quality filter value (Blurry, Too dark, Over-exposed, Marked fine, Not measured yet), sort (Blurriest, Darkest, Brightest)
        {
            _updating = true; foreach (ComboBoxItem i in QualityBox.Items) if (string.Equals(i.Tag as string, qf, StringComparison.OrdinalIgnoreCase)) QualityBox.SelectedItem = i; _updating = false; RefreshLibraryView();
        }
        if (Environment.GetEnvironmentVariable("DUPSCOUT_PHOTOS_SORT") is { Length: > 0 } sortName && Enum.TryParse<PhotoSort>(sortName, true, out var ps))
        {
            _updating = true; foreach (ComboBoxItem i in SortBox.Items) if ((PhotoSort)i.Tag == ps) SortBox.SelectedItem = i; _updating = false; RefreshLibraryView();
        }
        if (Environment.GetEnvironmentVariable("DUPSCOUT_PHOTOS_QUERY") is { Length: > 0 } q) { QueryBox.Text = q; }
        if (Environment.GetEnvironmentVariable("DUPSCOUT_PHOTOS_KIND") is { Length: > 0 } k) { _kind = k; RefreshLibraryView(); }
        if (Environment.GetEnvironmentVariable("DUPSCOUT_PHOTOS_SIMILAR") is { Length: > 0 } sp) _ = ShowSimilarTo(sp);
        if (Environment.GetEnvironmentVariable("DUPSCOUT_PHOTOS_BOXES") == "first" && _catalog.FirstOrDefault(p => p.Faces > 1) is { } fp) Dispatcher.BeginInvoke(() => ShowBoxes(fp.Path), DispatcherPriority.Background);
        if (double.TryParse(Environment.GetEnvironmentVariable("DUPSCOUT_PHOTOS_SCROLL"), out var sc)) Dispatcher.BeginInvoke(() => SetupView.ScrollToVerticalOffset(sc), DispatcherPriority.ContextIdle);
        if (Environment.GetEnvironmentVariable("DUPSCOUT_PHOTOS_SELECT") is { Length: > 0 } sn && int.TryParse(sn, out var cnt))
            Dispatcher.BeginInvoke(() => { foreach (var c in (_section switch { Section.Similar => SimCards, Section.People => PplCards, _ => LibCards }).Take(cnt)) c.IsSelected = true; }, DispatcherPriority.Background);
    }
}
