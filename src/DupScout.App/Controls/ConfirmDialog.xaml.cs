using System.Windows;

namespace DupScout.App.Controls;

/// <summary>Themed confirmation dialog. Cancel is the default button so Enter never confirms by accident.</summary>
public partial class ConfirmDialog : Window
{
    public ConfirmDialog(string title, string message, string confirmText, IEnumerable<string>? lines = null, string? footnote = null, string cancelText = "Cancel")
    {
        InitializeComponent();
        Title = title; TitleText.Text = title; MessageText.Text = message;
        ConfirmButton.Content = confirmText; CancelButton.Content = cancelText;
        if (lines != null) { var list = lines.ToList(); if (list.Count > 0) { Lines.ItemsSource = list; ListHost.Visibility = Visibility.Visible; } }
        if (!string.IsNullOrWhiteSpace(footnote)) { FootnoteText.Text = footnote; FootnoteText.Visibility = Visibility.Visible; }
        Loaded += (_, _) => CancelButton.Focus();
    }

    private void Confirm_Click(object sender, RoutedEventArgs e) { DialogResult = true; }

    /// <summary>Shows the dialog modally; true only when the user clicked the confirm button.</summary>
    public static bool Ask(DependencyObject? owner, string title, string message, string confirmText, IEnumerable<string>? lines = null, string? footnote = null, string cancelText = "Cancel")
    {
        var dlg = new ConfirmDialog(title, message, confirmText, lines, footnote, cancelText) { Owner = owner == null ? null : GetWindow(owner) };
        if (dlg.Owner == null) dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        return dlg.ShowDialog() == true;
    }

    /// <summary>Information-only dialog (single Close button).</summary>
    public static void Inform(DependencyObject? owner, string title, string message, IEnumerable<string>? lines = null)
    {
        var dlg = new ConfirmDialog(title, message, "OK", lines, null, "Close") { Owner = owner == null ? null : GetWindow(owner) };
        dlg.ConfirmButton.Visibility = Visibility.Collapsed;
        if (dlg.Owner == null) dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        dlg.ShowDialog();
    }
}
