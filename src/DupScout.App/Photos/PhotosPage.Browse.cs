using System.Windows.Automation;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using DupScout.App.Photos.Logic;
using DupScout.App.Services;
using DupScout.Core.Ai;

namespace DupScout.App.Photos;

/// <summary>Browse and Search: one grid of photos with filters (kind, folder, people, pet, date, size, name), sorting and counts per filter. Search adds a description box on top.</summary>
public partial class PhotosPage
{
    private string? _kind;
    private List<PhotoCard> _libCards = new();
    private IEnumerable<PhotoCard> LibCards => _libCards;

    // search state
    private readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(380) };
    private Dictionary<long, float>? _hits;      // null = no search yet
    private float _topScore;
    private string _hitQuery = "";
    private int _searchVersion;
    private bool _searching;

    private static readonly string[] Examples = { "a dog on a beach", "snowy mountains", "a red car", "people around a table", "a screenshot", "sunset over the sea" };

    private void InitControls()
    {
        _debounce.Tick += (_, _) => { _debounce.Stop(); _ = RunSearchAsync(); };
        void Fill(ComboBox c, params (string Text, object Tag)[] items) { foreach (var (t, tag) in items) c.Items.Add(new ComboBoxItem { Content = t, Tag = tag }); c.SelectedIndex = 0; }
        _updating = true;
        BuildQualityFilter(null);
        Fill(DateBox, ("Any date", DatePreset.Any), ("Last 30 days", DatePreset.Last30Days), ("This year", DatePreset.ThisYear), ("Before this year", DatePreset.Older));
        Fill(SizeBox, ("Any size", SizeBand.Any), ("Under 1 MB", SizeBand.Small), ("1 to 5 MB", SizeBand.Medium), ("Over 5 MB", SizeBand.Large));
        _updating = false;
        foreach (var ex in Examples)
        {
            var t = ex; var b = new Button { Content = t, Style = (Style)FindResource("SecondaryButton"), Margin = new Thickness(0, 0, 8, 6), MinHeight = 30, Padding = new Thickness(12, 3, 12, 3), FontSize = 13 };
            AutomationProperties.SetName(b, "Search for " + t); b.Click += (_, _) => { QueryBox.Text = t; _debounce.Stop(); _ = RunSearchAsync(); };
            ExampleChips.Children.Add(b);
        }
        LibGrid.TileSize = TileSlider.Value;
        foreach (var g in new[] { SimGrid, PplGrid, CollGrid }) g.TileSize = 150;
    }

    private BrowseFilter CurrentFilter() => new(
        Folder: (FolderBox.SelectedItem as ComboBoxItem)?.Tag as string, Kind: _kind, HasPeople: PeopleChip.IsChecked == true, HasPet: PetChip.IsChecked == true,
        Date: (DatePreset)((DateBox.SelectedItem as ComboBoxItem)?.Tag ?? DatePreset.Any), Size: (SizeBand)((SizeBox.SelectedItem as ComboBoxItem)?.Tag ?? SizeBand.Any), Name: NameBox.Text ?? "", Technical: ((QualityBox.SelectedItem as ComboBoxItem)?.Tag as string) is { Length: > 0 } tq ? tq : null);

    private PhotoSort CurrentSort() => (PhotoSort)((SortBox.SelectedItem as ComboBoxItem)?.Tag ?? PhotoSort.Newest);

    /// <summary>Search sorts by fit by default; Browse never offers it.</summary>
    private void ConfigureLibraryMode(bool reset = true)
    {
        bool search = _section == Section.Search;
        SearchRow.Visibility = search ? Visibility.Visible : Visibility.Collapsed;
        var keep = reset ? (PhotoSort?)null : CurrentSort(); _updating = true;
        SortBox.Items.Clear();
        void Add(string t, PhotoSort s) => SortBox.Items.Add(new ComboBoxItem { Content = t, Tag = s });
        if (search) Add("Best match first", PhotoSort.Relevance);
        Add("Newest first", PhotoSort.Newest); Add("Oldest first", PhotoSort.Oldest); Add("Name A to Z", PhotoSort.Name); Add("Largest first", PhotoSort.Largest); Add("Smallest first", PhotoSort.Smallest);
        Add("Blurriest first", PhotoSort.Blurriest); Add("Darkest first", PhotoSort.Darkest); Add("Brightest first", PhotoSort.Brightest);
        var pick = keep == null ? null : SortBox.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (PhotoSort)i.Tag == keep);
        SortBox.SelectedItem = pick ?? SortBox.Items[0];
        _updating = false;
    }

    private void BuildFolderFilter()
    {
        var keep = (FolderBox.SelectedItem as ComboBoxItem)?.Tag as string; _updating = true;
        FolderBox.Items.Clear();
        FolderBox.Items.Add(new ComboBoxItem { Content = $"All folders ({_catalog.Count:N0})", Tag = null });
        var folders = PhotoBrowse.Folders(_catalog);
        foreach (var f in folders.Take(60)) FolderBox.Items.Add(new ComboBoxItem { Content = $"{f.Display} ({f.Count:N0})", Tag = f.Path, ToolTip = f.Path });
        FolderBox.SelectedIndex = 0;
        if (keep != null) foreach (ComboBoxItem i in FolderBox.Items) if ((i.Tag as string) == keep) FolderBox.SelectedItem = i;
        FolderBox.Visibility = folders.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        _updating = false;
    }

    // ---------- the grid ----------
    private IReadOnlyList<PhotoInfo> BaseSet() =>
        _section == Section.Search ? (_hits == null ? Array.Empty<PhotoInfo>() : _catalog.Where(p => _hits.ContainsKey(p.Id)).ToList()) : _catalog;

    private void RefreshLibraryView()
    {
        bool search = _section == Section.Search;
        bool hasHits = search && _hits != null && _hits.Count > 0; SearchHint.Visibility = ExampleChips.Visibility = hasHits ? Visibility.Collapsed : Visibility.Visible;
        var all = BaseSet(); var now = DateTime.UtcNow; var f = CurrentFilter();
        var counts = PhotoBrowse.Counts(all, f, now);
        BuildKindChips(counts);
        bool objectsIndexed = _stats.Objects > 0;
        int measuredN = _catalog.Count(p => p.Technical != null || p.Unmeasurable), unreadableN = _catalog.Count(p => p.Unmeasurable);       // photos that can never be read count as settled, so "Measure now" does not stay on for them
        BuildQualityFilter(counts.Technical);
        PeopleChip.IsEnabled = objectsIndexed; PetChip.IsEnabled = objectsIndexed;
        PeopleChip.Content = objectsIndexed ? $"Has people  {counts.People:N0}" : "Has people";
        PetChip.Content = objectsIndexed ? $"Has a pet  {counts.Pets:N0}" : "Has a pet";
        string why = "needs the object finder: " + PhotoBrowse.InstallHint(ModelRole.Objects);
        PeopleChip.ToolTip = objectsIndexed ? null : "People " + why; PetChip.ToolTip = objectsIndexed ? null : "Pets " + why;
        ClearFilters.Visibility = f.IsEmpty ? Visibility.Collapsed : Visibility.Visible;

        // empty states first
        bool searchUsable = Svc.Photos.Has(ModelRole.TextSearch) && _stats.Text > 0;
        var ready = EmptyFor(search);
        // while the page can only show an explanation, the filters would just take room from it
        var chrome = ready ? Visibility.Collapsed : Visibility.Visible;
        KindChips.Visibility = FilterRow.Visibility = CountRow.Visibility = chrome;
        SearchRow.Visibility = search && searchUsable ? Visibility.Visible : Visibility.Collapsed;
        bool qSort = CurrentSort() is PhotoSort.Blurriest or PhotoSort.Darkest or PhotoSort.Brightest;
        var note = ready ? null : QualityText.Note(_catalog.Count, measuredN, f.Technical, qSort, _compact, unreadableN);
        QualityNote.Visibility = note == null ? Visibility.Collapsed : Visibility.Visible; QualityNoteText.Text = note ?? ""; QualityMeasureBtn.Visibility = QualityText.NeedsMeasuring(_catalog.Count, measuredN) && !PhotoIndexJob.IsRunning ? Visibility.Visible : Visibility.Collapsed;
        if (ready) { LibEmpty.Visibility = Visibility.Visible; LibGrid.Visibility = Visibility.Collapsed; LibGrid.SetItems(Array.Empty<PhotoCard>()); _libCards = new(); return; }

        var items = PhotoBrowse.Apply(all, f, now);
        var sorted = PhotoBrowse.Sort(items, CurrentSort(), _hits);
        bool showQ = f.Technical != null || qSort;       // the badge says why a photo is listed; it is only shown while the quality filter or a quality sort is on
        _libCards = sorted.Select(p => new PhotoCard(p.Path, search ? RelevanceWord(p) : Caption(p), Badge(p), p.Id, showQ ? QualityText.Badge(p) : "", showQ ? QualityText.BadgeTip(p) : "")).ToList();
        if (items.Count == 0)
        {
            SetEmpty(LibEmpty, "", "No photos match these filters", "Try removing a filter. The numbers on the chips show how many photos each choice would give.", ("Clear filters", true, () => ClearFilters_Click(this, new RoutedEventArgs())));
            LibEmpty.Visibility = Visibility.Visible; LibGrid.Visibility = Visibility.Collapsed; LibGrid.SetItems(Array.Empty<PhotoCard>());
        }
        else { LibEmpty.Visibility = Visibility.Collapsed; LibGrid.Visibility = Visibility.Visible; LibGrid.SetItems(_libCards); }
        CountText.Text = search
            ? $"{items.Count:N0} photos that might fit \"{_hitQuery}\"  -  best guesses, not exact"
            : f.IsEmpty ? $"{_catalog.Count:N0} photos" : $"{items.Count:N0} of {_catalog.Count:N0} photos";
    }

    /// <summary>The quality filter with a count per choice (every count applies the other filters), a tooltip per entry that says in plain words what it means, and the current choice kept.</summary>
    private void BuildQualityFilter(IReadOnlyDictionary<string, int>? counts)
    {
        var keep = (QualityBox.SelectedItem as ComboBoxItem)?.Tag as string ?? ""; _updating = true;
        QualityBox.Items.Clear();
        foreach (var (v, t) in QualityText.FilterEntries(counts, keep)) QualityBox.Items.Add(new ComboBoxItem { Content = t, Tag = v, ToolTip = QualityText.Detail(v) });
        QualityBox.SelectedIndex = 0;
        foreach (ComboBoxItem i in QualityBox.Items) if (string.Equals(i.Tag as string, keep, StringComparison.OrdinalIgnoreCase)) QualityBox.SelectedItem = i;
        QualityBox.IsEnabled = _catalog.Count > 0;
        QualityBox.ToolTip = QualityText.HowMeasured;
        _updating = false;
    }

    private void MeasureQuality_Click(object s, RoutedEventArgs e) => _ = RunIndex(new IndexOptions(false, false, false, false, Quality: true));

    /// <summary>"This photo is fine": it stops being listed as blurry, dark or over-exposed. By content signature, so it follows the photo; the file and its measurement are untouched.</summary>
    private void MarkFine(bool fine)
    {
        var paths = _sel.Paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var chosen = _catalog.Where(p => paths.Contains(p.Path) && p.Sig != null && (fine ? PhotoBrowse.ActiveFlags(p).Count > 0 : p.MarkedFine)).ToList();
        if (chosen.Count == 0) return;
        var sigs = chosen.Select(p => p.Sig!).ToHashSet(StringComparer.Ordinal);
        try { Svc.Photos.MarkQualityFine(sigs, fine); }
        catch (Exception ex) { Svc.Log.Error("Marking photos as fine failed", ex); Dialogs.Warn("Could not save this choice", ex.Message); return; }
        _catalog = _catalog.Select(p => p.Sig != null && sigs.Contains(p.Sig) ? p with { MarkedFine = fine } : p).ToList(); _byId = _catalog.ToDictionary(p => p.Id);
        Flash(fine ? (chosen.Count == 1 ? "Marked 1 photo as fine. It is no longer listed as blurry, dark or over-exposed." : $"Marked {chosen.Count:N0} photos as fine. They are no longer listed as blurry, dark or over-exposed.") : (chosen.Count == 1 ? "Removed the fine mark from 1 photo." : $"Removed the fine mark from {chosen.Count:N0} photos."));
        RefreshLibraryView();
    }

    private static string Badge(PhotoInfo p) => p.People > 0 ? (p.People == 1 ? "1 person" : $"{p.People} people") : p.Pets > 0 ? (p.Pets == 1 ? "pet" : $"{p.Pets} pets") : "";
    private string RelevanceWord(PhotoInfo p) => _hits != null && _hits.TryGetValue(p.Id, out var s) ? PhotoBrowse.Words(PhotoBrowse.Relevance(s, _topScore)) : "";

    /// <summary>Shows the right calm empty state when the section cannot show photos yet. Returns true when one is shown.</summary>
    private bool EmptyFor(bool search)
    {
        int folders = Roots.Count;
        if (_catalog.Count == 0 && (folders == 0 || _stats.Photos == 0))
        {
            if (_loadingCatalog && folders > 0) { SetEmpty(LibEmpty, "\uE8B9", "Loading your photos...", "Reading the list of pictures in your folders."); CountText.Text = ""; return true; }
            var r = PhotoBrowse.ReadinessFor(folders, _catalog.Count, true, 0);
            if (r == Readiness.NoFolders) SetEmpty(LibEmpty, "", "Choose your photo folders", "Photos opens up once DupScout knows where your pictures are. They are only read, never changed or uploaded.", ("Choose folders", true, GoLibrary));
            else SetEmpty(LibEmpty, "", "No pictures found yet", "DupScout has not listed the pictures in your folders yet. Analysing reads each picture once and saves small summaries on this computer.", ("Analyse photos", true, () => { GoLibrary(); }), ("Choose other folders", false, GoLibrary));
            CountText.Text = "";
            return true;
        }
        if (search)
        {
            var role = ModelRole.TextSearch; var m = PhotoBrowse.ModelFor(role)!;
            var r = PhotoBrowse.ReadinessFor(folders, _catalog.Count, Svc.Photos.Has(role), _stats.Text);
            if (r == Readiness.ModelMissing) { SetEmpty(LibEmpty, "", $"Search by description needs {PhotoBrowse.ShortName(m)}", $"{m.WhatItDoes}\n\n{PhotoBrowse.InstallHint(role)}", ("Open AI models", true, GoModels)); CountText.Text = ""; return true; }
            if (r == Readiness.NotAnalysed) { SetEmpty(LibEmpty, "", "Your photos are not ready for search yet", $"{PhotoBrowse.ShortName(m)} is installed. Analyse your photos once with 'Search by description and kind' switched on, then describe what you want.", ("Open Library", true, GoLibrary)); CountText.Text = ""; return true; }
            if (_hits == null || _searching)
            {
                SetEmpty(LibEmpty, "", _searching ? "Searching..." : "Describe the photo you are looking for", _searching ? "The first search in a session loads the description model, which takes a few seconds." : "Type a few words, or pick an example above. Results are best guesses sorted by how well they seem to fit. They are not exact and not a list of duplicates.");
                CountText.Text = ""; return true;
            }
            if (_hits.Count == 0)
            {
                SetEmpty(LibEmpty, "", "No photo seems to fit those words", "Try fewer or simpler words, or another way to say it. Short English descriptions work best.");
                CountText.Text = ""; return true;
            }
        }
        return false;
    }

    private void BuildKindChips(FacetCounts counts)
    {
        KindChips.Children.Clear();
        bool anyKinds = _catalog.Any(p => p.Kinds.Count > 0);
        if (!anyKinds)
        {
            if (_catalog.Count == 0) return;
            var sp = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(0, 0, 0, 6) };
            var missing = new[] { ModelRole.TextSearch, ModelRole.Objects }.Where(r => !Svc.Photos.Has(r)).ToList();
            string text = missing.Count > 0 ? "Browse by kind is off. " + string.Join(" ", missing.Select(PhotoBrowse.InstallHint)) : "Browse by kind is ready once your photos are analysed (Library).";
            sp.Children.Add(new TextBlock { Text = text, Style = (Style)FindResource("SecondaryText"), TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Left, MaxWidth = 760 });
            var link = new Button { Content = missing.Count > 0 ? "Open AI models" : "Open Library", Style = (Style)FindResource("LinkButton"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 2, 0, 0) };
            AutomationProperties.SetName(link, link.Content.ToString()!);
            link.Click += (_, _) => { if (missing.Count > 0) GoModels(); else GoLibrary(); };
            sp.Children.Add(link); KindChips.Children.Add(sp); return;
        }
        ToggleButton Chip(string text, string? kind)
        {
            var b = new ToggleButton { Content = text, Style = (Style)FindResource("FilterChip"), IsChecked = _kind == kind };
            AutomationProperties.SetName(b, text); b.Click += (_, _) => { _kind = kind; RefreshLibraryView(); };
            return b;
        }
        KindChips.Children.Add(Chip($"All  {counts.Total:N0}", null));
        foreach (var kv in counts.Kinds.OrderByDescending(k => k.Value).ThenBy(k => k.Key))
            if (kv.Value > 0 || string.Equals(kv.Key, _kind, StringComparison.OrdinalIgnoreCase)) KindChips.Children.Add(Chip($"{kv.Key}  {kv.Value:N0}", kv.Key));
    }

    // ---------- filter events ----------
    private void Filter_Changed(object s, RoutedEventArgs e) { if (_updating || !_inited) return; RefreshLibraryView(); }
    private void Sort_Changed(object s, SelectionChangedEventArgs e) { if (_updating || !_inited) return; RefreshLibraryView(); }
    private DispatcherTimer? _nameTimer;
    private void NameBox_TextChanged(object s, TextChangedEventArgs e)
    {
        if (!_inited) return;
        _nameTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _nameTimer.Tick -= NameTick; _nameTimer.Tick += NameTick; _nameTimer.Stop(); _nameTimer.Start();
    }
    private void NameTick(object? s, EventArgs e) { _nameTimer?.Stop(); RefreshLibraryView(); }

    private void ClearFilters_Click(object s, RoutedEventArgs e)
    {
        _updating = true; _kind = null; FolderBox.SelectedIndex = 0; DateBox.SelectedIndex = 0; SizeBox.SelectedIndex = 0; QualityBox.SelectedIndex = 0; PeopleChip.IsChecked = false; PetChip.IsChecked = false; NameBox.Text = ""; _updating = false;
        RefreshLibraryView();
    }

    private void TileSlider_Changed(object s, RoutedPropertyChangedEventArgs<double> e) { if (_inited) LibGrid.TileSize = Math.Round(e.NewValue); }

    // ---------- search with a pause (debounce) ----------
    private void Query_TextChanged(object s, TextChangedEventArgs e)
    {
        if (!_inited) return;
        _debounce.Stop();
        if (!PhotoBrowse.IsSearchable(QueryBox.Text)) { _searchVersion++; _hits = null; _searching = false; if (_section == Section.Search) RefreshLibraryView(); return; }
        _debounce.Start();
    }

    private void Query_KeyDown(object s, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter) { _debounce.Stop(); _ = RunSearchAsync(); e.Handled = true; }
    }

    private async Task RunSearchAsync()
    {
        var q = PhotoBrowse.NormalizeQuery(QueryBox.Text);
        if (!PhotoBrowse.IsSearchable(q) || !Svc.Photos.Has(ModelRole.TextSearch) || Roots.Count == 0) return;
        int v = ++_searchVersion; _searching = true; var roots = Roots.ToList();
        if (_section == Section.Search) { if (_hits == null) RefreshLibraryView(); else CountText.Text = "Searching..."; }
        try
        {
            var all = await Task.Run(() => Svc.Photos.Search(q, roots));
            if (v != _searchVersion) return;
            var hits = all.Take(PhotoBrowse.KeepCount(all.Select(h => h.Score).ToList())).ToList();
            _hits = hits.ToDictionary(h => h.FileId, h => h.Score); _topScore = hits.Count == 0 ? 0 : hits.Max(h => h.Score); _hitQuery = q;
        }
        catch (Exception ex)
        {
            Svc.Log.Error("Text search failed", ex);
            if (v != _searchVersion) return;
            _hits = null; _searching = false; CountText.Text = "Could not search: " + ex.Message; return;
        }
        _searching = false;
        if (_section == Section.Search) { ConfigureLibraryMode(false); RefreshLibraryView(); }
    }
}
