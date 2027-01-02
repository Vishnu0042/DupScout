using System.Diagnostics;
using System.Windows;
using DupScout.Core.Quarantine;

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

    /// <summary>Restores, and asks before putting back any file that was changed in the review folder since it was moved there.</summary>
    public static async Task<OpResult> RestoreAsking(QuarantineService svc, long opId, IReadOnlyCollection<long>? itemIds = null, string? folder = null)
    {
        var r = await Task.Run(() => svc.Restore(opId, itemIds, default, folder));
        if (r.Changed.Count == 0) return r;
        var names = svc.GetItems(opId).Where(i => r.Changed.Contains(i.Id)).Select(i => i.OriginalPath).ToList();
        var shown = string.Join("\n", names.Take(5)) + (names.Count > 5 ? $"\n...and {names.Count - 5} more" : "");
        if (!Confirm("Changed in the review folder", $"{(names.Count == 1 ? "This file is" : "These files are")} not what DupScout moved there: something changed {(names.Count == 1 ? "it" : "them")} since.\n\n{shown}\n\nPut the changed {(names.Count == 1 ? "file" : "files")} back anyway? If you are not sure, choose No and look at {(names.Count == 1 ? "it" : "them")} in the review folder first.")) return r;
        var again = await Task.Run(() => svc.Restore(opId, r.Changed, default, folder, acceptChanged: true));
        var asked = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new OpResult(again.OpId, r.Succeeded + again.Succeeded, r.Failed - r.Changed.Count + again.Failed,
            r.Messages.Where(m => !asked.Any(n => m.StartsWith(n + ":", StringComparison.OrdinalIgnoreCase))).Concat(again.Messages).ToList(),
            r.Files.Where(f => !asked.Contains(f.Path)).Concat(again.Files).ToList()) { Changed = again.Changed };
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
