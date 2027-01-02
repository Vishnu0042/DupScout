using System.Diagnostics;
using System.Windows;

namespace DupScout.App.Services;

/// <summary>Small wrappers around MessageBox plus shell helpers, so pages stay short.</summary>
public static class Dialogs
{
    private static Window? Owner => Application.Current?.MainWindow is { IsVisible: true } w ? w : null;

    public static bool Confirm(string title, string message, string yesText = "")
    {
        var r = Owner != null
            ? MessageBox.Show(Owner, message, title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
            : MessageBox.Show(message, title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        return r == MessageBoxResult.Yes;
    }

    public static void Info(string title, string message)
    {
        if (Owner != null) MessageBox.Show(Owner, message, title, MessageBoxButton.OK, MessageBoxImage.Information);
        else MessageBox.Show(message, title, MessageBoxButton.OK, MessageBoxImage.Information);
    }

    public static void Warn(string title, string message)
    {
        if (Owner != null) MessageBox.Show(Owner, message, title, MessageBoxButton.OK, MessageBoxImage.Warning);
        else MessageBox.Show(message, title, MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    /// <summary>Opens a folder (created if missing) in Explorer.</summary>
    public static void OpenFolder(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo(DupScout.App.Controls.ShellActions.Explorer, $"\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex) { Warn("Could not open folder", ex.Message); }
    }

    public static void RevealFile(string path)
    {
        try { Process.Start(new ProcessStartInfo(DupScout.App.Controls.ShellActions.Explorer, $"/select,\"{path}\"") { UseShellExecute = true }); }
        catch { /* best effort */ }
    }
}
