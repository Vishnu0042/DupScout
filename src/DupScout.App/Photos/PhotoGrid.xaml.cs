using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DupScout.App.Controls;
using DupScout.App.Photos.Logic;

namespace DupScout.App.Photos;

/// <summary>
/// A virtualised wrap grid of photo tiles. Tiles are grouped into rows and only the rows on screen exist as visuals; thumbnails decode asynchronously
/// (cached, cancelled when a row is recycled). Click selects, Ctrl-click or the tick circle adds, double-click / Enter shows the file in Explorer
/// (the app never opens, edits or moves a photo).
/// </summary>
public partial class PhotoGrid : UserControl
{
    public static readonly DependencyProperty TileSizeProperty = DependencyProperty.Register(nameof(TileSize), typeof(double), typeof(PhotoGrid),
        new PropertyMetadata(150.0, (d, _) => ((PhotoGrid)d).OnTileSize()));
    public static readonly DependencyProperty ThumbHeightProperty = DependencyProperty.Register(nameof(ThumbHeight), typeof(double), typeof(PhotoGrid), new PropertyMetadata(104.0));

    public static readonly DependencyProperty TileWidthProperty = DependencyProperty.Register(nameof(TileWidth), typeof(double), typeof(PhotoGrid), new PropertyMetadata(150.0));
    /// <summary>The width each tile really gets: the chosen size stretched a little so every row fills the width.</summary>
    public double TileWidth { get => (double)GetValue(TileWidthProperty); private set => SetValue(TileWidthProperty, value); }
    public double TileSize { get => (double)GetValue(TileSizeProperty); set => SetValue(TileSizeProperty, value); }
    public double ThumbHeight { get => (double)GetValue(ThumbHeightProperty); private set => SetValue(ThumbHeightProperty, value); }

    /// <summary>Raised when the user right-clicks (or presses the menu key on) a tile; the page shows its own menu.</summary>
    public event Action<PhotoCard, FrameworkElement>? TileContext;
    public event Action<PhotoCard>? TileOpened;

    private PhotoSelection? _selection;
    private IReadOnlyList<PhotoCard> _cards = Array.Empty<PhotoCard>();
    private int _perRow;
    public int Count => _cards.Count;

    public PhotoGrid() { InitializeComponent(); OnTileSize(); }

    public PhotoSelection? Selection
    {
        get => _selection;
        set { if (_selection != null) _selection.Changed -= SyncSelection; _selection = value; if (value != null) value.Changed += SyncSelection; }
    }

    private void SyncSelection() { foreach (var c in _cards) { bool on = _selection?.Contains(c.Path) == true; if (c.IsSelected != on) c.Sync(on); } }

    public void SetItems(IReadOnlyList<PhotoCard> cards, bool keepScroll = false)
    {
        _cards = cards;
        foreach (var c in cards) { c.Selection = _selection; c.Sync(_selection?.Contains(c.Path) == true); }
        Rebuild(keepScroll);
    }

    private void OnTileSize()
    {
        ApplyWidths();
        if (IsLoaded || _cards.Count > 0) Rebuild(true);
    }

    private void ApplyWidths()
    {
        double avail = Math.Max(0, Rows.ActualWidth - 30); int n = PhotoBrowse.PerRow(avail, TileSize + 8, 0);
        TileWidth = avail > 0 ? Math.Max(80, Math.Floor(avail / n) - 8) : TileSize;
        ThumbHeight = Math.Round(TileWidth * 0.72);
    }

    private void Rows_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged) { if (PerRowNow() != _perRow) Rebuild(true); else ApplyWidths(); }
    }

    private int PerRowNow() => PhotoBrowse.PerRow(Math.Max(0, Rows.ActualWidth - 30), TileSize + 8, 0);

    private void Rebuild(bool keepScroll)
    {
        _perRow = PerRowNow(); ApplyWidths();
        double offset = 0;
        if (keepScroll && FindScroll() is { } sv) offset = sv.VerticalOffset;
        Rows.ItemsSource = PhotoBrowse.Chunk(_cards, _perRow).Select(r => new PhotoRow(r)).ToList();
        if (FindScroll() is { } s2) s2.ScrollToVerticalOffset(keepScroll ? offset : 0);
    }

    private ScrollViewer? FindScroll() => Rows.Template?.FindName("PART_ScrollViewer", Rows) as ScrollViewer ?? FindChild<ScrollViewer>(Rows);
    private static T? FindChild<T>(DependencyObject o) where T : DependencyObject
    {
        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(o); i++)
        {
            var c = System.Windows.Media.VisualTreeHelper.GetChild(o, i);
            if (c is T t) return t; if (FindChild<T>(c) is { } r) return r;
        }
        return null;
    }

    private static PhotoCard? CardOf(object sender) => (sender as FrameworkElement)?.DataContext as PhotoCard;

    private void Tile_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (CardOf(sender) is not { } c) return;
        ((FrameworkElement)sender).Focus();
        if (e.ClickCount >= 2) { TileOpened?.Invoke(c); ShellActions.RevealInExplorer(c.Path); e.Handled = true; return; }
        if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) != 0) c.IsSelected = !c.IsSelected;
        else if (_selection != null && !(c.IsSelected && _selection.Count == 1)) _selection.Only(c.Path);
        else c.IsSelected = !c.IsSelected;
        e.Handled = true;
    }

    private void Tick_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (CardOf(sender) is { } c) c.IsSelected = !c.IsSelected;
        e.Handled = true;
    }

    private void Tile_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (CardOf(sender) is not { } c) return;
        if (!c.IsSelected) _selection?.Only(c.Path);
        TileContext?.Invoke(c, (FrameworkElement)sender); e.Handled = true;
    }

    private void Tile_KeyDown(object sender, KeyEventArgs e)
    {
        if (CardOf(sender) is not { } c) return;
        if (e.Key == Key.Space) { c.IsSelected = !c.IsSelected; e.Handled = true; }
        else if (e.Key == Key.Enter) { ShellActions.RevealInExplorer(c.Path); e.Handled = true; }
        else if (e.Key == Key.Apps || (e.Key == Key.F10 && Keyboard.Modifiers == ModifierKeys.Shift)) { if (!c.IsSelected) _selection?.Only(c.Path); TileContext?.Invoke(c, (FrameworkElement)sender); e.Handled = true; }
    }
}
