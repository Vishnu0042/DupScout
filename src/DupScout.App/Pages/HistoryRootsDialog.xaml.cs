using System.Windows;

namespace DupScout.App.Pages;

public partial class HistoryRootsDialog : Window
{
    public sealed class Item { public string Path { get; set; } = ""; public bool Selected { get; set; } = true; }

    private readonly List<Item> _items;
    public List<string> SelectedRoots => _items.Where(i => i.Selected).Select(i => i.Path).ToList();

    public HistoryRootsDialog(IEnumerable<string> roots)
    {
        InitializeComponent();
        _items = roots.Select(r => new Item { Path = r }).ToList();
        List.ItemsSource = _items;
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (_items.All(i => !i.Selected)) { MessageBox.Show(this, "Tick at least one folder.", "Rescan only some folders", MessageBoxButton.OK, MessageBoxImage.Information); return; }
        DialogResult = true;
    }
}
