using System.Diagnostics;
using System.IO;
using System.Windows;

namespace DupScout.App.Controls;

/// <summary>Small, safe shell helpers. They only ever show locations in Explorer; scanned files are never opened or executed.</summary>
public static class ShellActions
{
    /// <summary>By full path: a bare name would be looked for next to DupScout and in the working folder first.</summary>
    internal static readonly string Explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
    /// <summary>Opens Explorer with the file selected (falls back to its folder). No shell, explicit argument list.</summary>
    public static bool RevealInExplorer(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || path.Contains('"')) return false;     // a quote can never be part of a Windows path
            var psi = new ProcessStartInfo(Explorer) { UseShellExecute = false };
            if (File.Exists(path) || Directory.Exists(path))
                // Explorer needs the literal form /select,"C:\path with spaces\file.ext"; ArgumentList would escape the inner quotes.
                psi.Arguments = "/select,\"" + Path.GetFullPath(path) + "\"";
            else
            {
                var dir = Path.GetDirectoryName(path);
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return false;
                psi.ArgumentList.Add(dir);
            }
            Process.Start(psi)?.Dispose();
            return true;
        }
        catch { return false; }
    }

    /// <summary>Opens a folder in Explorer (only if it exists).</summary>
    public static bool OpenFolder(string folder)
    {
        try
        {
            if (!Directory.Exists(folder)) return false;
            var psi = new ProcessStartInfo(Explorer) { UseShellExecute = false };
            psi.ArgumentList.Add(folder);
            Process.Start(psi)?.Dispose();
            return true;
        }
        catch { return false; }
    }

    public static bool CopyText(string text)
    {
        for (int i = 0; i < 4; i++)
        {
            try { Clipboard.SetDataObject(text, true); return true; }
            catch (System.Runtime.InteropServices.COMException) { System.Threading.Thread.Sleep(40); }
            catch { return false; }
        }
        return false;
    }
}
