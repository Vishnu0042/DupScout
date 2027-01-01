namespace DupScout.Core.Scanning;

/// <summary>Windows system locations the app never scans (by default) and never moves files out of.</summary>
public static class ProtectedPaths
{
    private static readonly string[] Roots = Build();

    private static string[] Build()
    {
        var l = new List<string>();
        void Add(string? p) { if (!string.IsNullOrWhiteSpace(p)) l.Add(Norm(p)); }
        Add(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData));
        return l.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static string Norm(string p) => Full(p).TrimEnd('\\') + "\\";

    /// <summary>
    /// <see cref="System.IO.Path.GetFullPath(string)"/> after turning the Win32 device forms back into ordinary paths: <c>\\?\C:\Windows</c> and <c>\\.\C:\Windows</c> name the same place as <c>C:\Windows</c> but
    /// GetFullPath keeps the prefix (and does not resolve ".." after it), so a lexical comparison with the protected roots missed them. <c>\\?\UNC\server\share</c> becomes <c>\\server\share</c>.
    /// </summary>
    public static string Full(string path)
    {
        var p = path;
        if (p.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) p = @"\\" + p[8..];
        else if (p.Length >= 6 && (p.StartsWith(@"\\?\", StringComparison.Ordinal) || p.StartsWith(@"\\.\", StringComparison.Ordinal) || p.StartsWith(@"\??\", StringComparison.Ordinal)) && char.IsAsciiLetter(p[4]) && p[5] == ':') p = p[4..];
        return System.IO.Path.GetFullPath(p);
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(Microsoft.Win32.SafeHandles.SafeFileHandle h, char[] buffer, uint length, uint flags);

    /// <summary>
    /// The place a file or folder REALLY is, as Windows reports it for an open handle: every junction, symbolic link, <c>subst</c> drive, 8.3 short name, ".." and device prefix on the way is resolved, case and long names are the stored ones.
    /// Null when it does not exist or cannot be opened. The handle asks for no access at all (only attributes), so nothing is read, locked or downloaded (cloud placeholders stay placeholders).
    /// Used to judge the real location of a file before it is moved, in addition to the lexical judgement.
    /// </summary>
    public static string? RealPath(string path)
    {
        try
        {
            using var h = CreateFileW(path, 0, 7, IntPtr.Zero, 3, 0x02000000 /* FILE_FLAG_BACKUP_SEMANTICS: also folders */, IntPtr.Zero);
            if (h.IsInvalid) return null;
            var buf = new char[1024];
            uint n = GetFinalPathNameByHandleW(h, buf, (uint)buf.Length, 0);
            if (n > buf.Length) { buf = new char[n + 1]; n = GetFinalPathNameByHandleW(h, buf, (uint)buf.Length, 0); }
            if (n == 0 || n > buf.Length) return null;
            return Full(new string(buf, 0, (int)n));
        }
        catch { return null; }
    }

    private static readonly string[] SystemDirNames = { "System Volume Information", "$Recycle.Bin", "$WinREAgent", "Windows.old", "$SysReset", "Config.Msi" };

    public static bool IsProtected(string path)
    {
        string full;
        try { full = Full(path); } catch { return true; }  // unparsable => treat as protected
        var withSlash = full.TrimEnd('\\') + "\\";
        foreach (var r in Roots) if (withSlash.StartsWith(r, StringComparison.OrdinalIgnoreCase)) return true;
        foreach (var seg in full.Split('\\')) foreach (var n in SystemDirNames) if (seg.Equals(n, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    // ---- stricter rules used when REMOVING (moving to the review folder / restoring into) files ----
    private static readonly string[] KeyOrRepoDirNames = { ".git", ".svn", ".hg", ".ssh", ".gnupg" };

    /// <summary>
    /// Plain-language reason why a file must never be moved out of (or restored into) this location, or null when it is allowed.
    /// Stricter than <see cref="IsProtected"/> (which only decides what a scan skips): also refuses the top of the Windows drive, loose files
    /// in the user-profile root, per-user program data (AppData\Roaming\Microsoft, AppData\Local\Microsoft, Packages), version-control and key
    /// folders, and DupScout's own data folder plus any <paramref name="extraRoots"/> (e.g. the review folder).
    /// </summary>
    public static string? RemovalBlockReason(string path, IEnumerable<string>? extraRoots = null)
    {
        string full;
        try { full = Full(path); } catch { return "The path is not valid."; }
        if (IsProtected(full)) return "It is inside a Windows or system folder, which DupScout never touches.";
        var withSlash = full.TrimEnd('\\') + "\\";
        var dir = (System.IO.Path.GetDirectoryName(full) ?? "").TrimEnd('\\') + "\\";

        var sysDrive = System.IO.Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        if (!string.IsNullOrEmpty(sysDrive) && string.Equals(dir, sysDrive, StringComparison.OrdinalIgnoreCase))
            return "Files at the very top of the Windows drive belong to Windows.";

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(profile))
        {
            var pr = Full(profile).TrimEnd('\\') + "\\";
            if (string.Equals(dir, pr, StringComparison.OrdinalIgnoreCase)) return "It is a top-level file of your user profile (settings of Windows and your programs).";
            foreach (var rel in new[] { @"AppData\Roaming\Microsoft\", @"AppData\Local\Microsoft\", @"AppData\Local\Packages\" })
                if (withSlash.StartsWith(pr + rel, StringComparison.OrdinalIgnoreCase)) return "It belongs to Windows or an installed app (per-user program data).";
        }

        foreach (var seg in full.Split('\\'))
            foreach (var n in KeyOrRepoDirNames)
                if (seg.Equals(n, StringComparison.OrdinalIgnoreCase)) return $"It is inside a \"{n}\" folder (a code repository or key store). Moving files out of it could break it.";

        var roots = new List<string>();
        if (extraRoots != null) roots.AddRange(extraRoots);
        try   // resolve (do not create) the data folder
        {
            roots.Add(Infrastructure.AppPaths.Resolve(Environment.GetEnvironmentVariable("DUPSCOUT_DATA"), AppContext.BaseDirectory,
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)));
        }
        catch { /* data dir unavailable: nothing to protect */ }
        // The standard per-user data folder stays protected even when DUPSCOUT_DATA points somewhere else (a scratch run, a test, a second install): it may hold a real index and history.
        // (This also keeps the answer independent of a process-wide environment variable that another thread may be switching.)
        try { roots.Add(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DupScout")); } catch { }
        foreach (var r in roots)
        {
            if (string.IsNullOrWhiteSpace(r)) continue;
            string rr; try { rr = Full(r).TrimEnd('\\') + "\\"; } catch { continue; }
            if (withSlash.StartsWith(rr, StringComparison.OrdinalIgnoreCase)) return "It is inside DupScout's own data or review folder.";
        }
        return null;
    }

    public static bool IsProtectedDirectoryName(string name) => SystemDirNames.Any(n => n.Equals(name, StringComparison.OrdinalIgnoreCase));
}
