using System.IO;
using System.Windows;
using DupScout.App.Controls;
using DupScout.Core.Quarantine;
using Microsoft.Win32;

namespace DupScout.App.Quarantine;

public sealed record RestoreRow(string Name, string Target, string Note, string BadgeText, Severity BadgeKind, string Automation)
{
    public bool HasNote => Note.Length > 0;
    public override string ToString() => Automation;
}

/// <summary>
/// Asks where files should be put back. Shows, per file, exactly where it will go and what is in the way (name taken, folder gone, drive missing),
/// and lets the user restore into a folder of their choice instead. Cancel is the default button; nothing happens until "Restore".
/// </summary>
public partial class RestoreDialog : Window
{
    private readonly QuarantineService _svc;
    private readonly IReadOnlyList<QuarantineItem> _items;
    private string? _folder;
    private List<RestoreTarget> _preview = new();

    /// <summary>Null = original locations; otherwise the folder the user chose.</summary>
    public string? AlternateFolder { get; private set; }
    public IReadOnlyList<QuarantineItem> Items => _items;

    public RestoreDialog(QuarantineService svc, IReadOnlyList<QuarantineItem> items)
    {
        InitializeComponent();
        _svc = svc; _items = items;
        TitleText.Text = items.Count == 1 ? "Put 1 file back?" : $"Put {items.Count:N0} files back?";
        var first = svc.PreviewRestore(items);
        if (first.Any(p => p.NeedsOtherFolder))
        {
            var drive = first.Count(p => p.Issue == RestoreIssue.DriveMissing); var prot = first.Count(p => p.Issue == RestoreIssue.Protected);
            WarnBar.Title = "The original place cannot be used for some files";
            WarnBar.Message = (drive > 0 ? $"{drive:N0} file{(drive == 1 ? "" : "s")} came from a drive that is not connected. Reconnect it, or choose a folder below. " : "") +
                              (prot > 0 ? $"{prot:N0} file{(prot == 1 ? "" : "s")} came from a protected Windows folder. Choose another folder. " : "");
            WarnBar.Visibility = Visibility.Visible;
            OtherChoice.IsChecked = true;
        }
        Loaded += (_, _) => { Refresh(); CancelButton.Focus(); };
    }

    private void Where_Changed(object sender, RoutedEventArgs e) { if (IsLoaded) Refresh(); }

    private void ChooseFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Choose the folder to put the files into" };
        if (dlg.ShowDialog(this) != true) return;
        _folder = dlg.FolderName; OtherChoice.IsChecked = true; Refresh();
    }

    private void Refresh()
    {
        bool other = OtherChoice.IsChecked == true;
        OtherText.Text = _folder ?? "Use this if the original folder or drive is gone.";
        _preview = _svc.PreviewRestore(_items, other ? _folder : null);
        if (other && _folder == null) _preview = _preview.Select(p => p with { Note = "Choose a folder first.", Issue = RestoreIssue.DriveMissing }).ToList();
        Rows.ItemsSource = _preview.Select(ToRow).ToList();
        int can = _preview.Count(p => p.CanRestore);
        int skip = _preview.Count - can;
        ListHeader.Text = skip == 0 ? "Where each file will go" : $"Where each file will go ({skip:N0} cannot be put back)";
        ConfirmButton.Content = can == 1 ? "Put 1 file back" : $"Put {can:N0} files back";
        ConfirmButton.IsEnabled = can > 0 && !(other && _folder == null);
        System.Windows.Automation.AutomationProperties.SetName(ConfirmButton, ConfirmButton.Content.ToString());
    }

    private static RestoreRow ToRow(RestoreTarget p)
    {
        var (text, kind) = p.Issue switch
        {
            RestoreIssue.None => ("Ready", Severity.Success),
            RestoreIssue.NameTaken => ("New name", Severity.Info),
            RestoreIssue.FolderWillBeCreated => ("Folder created", Severity.Info),
            RestoreIssue.SourceMissing => ("Cannot restore", Severity.Danger),
            _ => ("Choose a folder", Severity.Caution),
        };
        var name = Path.GetFileName(p.Item.OriginalPath);
        return new RestoreRow(name, p.Target, p.Note, text, kind, $"{name}, will go to {p.Target}. {text}. {p.Note}");
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        AlternateFolder = OtherChoice.IsChecked == true ? _folder : null;
        DialogResult = true;
    }

    /// <summary>The items that can actually be restored with the current choice (those the user sees as "Ready" or renamed).</summary>
    public IReadOnlyList<QuarantineItem> Restorable => _preview.Where(p => p.CanRestore).Select(p => p.Item).ToList();

    public static (IReadOnlyList<QuarantineItem> Items, string? Folder)? Ask(Window? owner, QuarantineService svc, IReadOnlyList<QuarantineItem> items)
    {
        var dlg = new RestoreDialog(svc, items) { Owner = owner };
        if (dlg.Owner == null) dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        return dlg.ShowDialog() == true ? (dlg.Restorable, dlg.AlternateFolder) : null;
    }
}
