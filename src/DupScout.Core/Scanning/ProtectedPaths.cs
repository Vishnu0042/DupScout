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
    /// Forward slashes are turned first: <c>//?/C:/Windows</c> is the same spelling again.
    /// </summary>
    public static string Full(string path)
    {
        var p = path.Replace('/', '\\');
        if (p.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) || p.StartsWith(@"\??\UNC\", StringComparison.OrdinalIgnoreCase)) p = @"\\" + p[8..];
        else if (p.Length >= 6 && (p.StartsWith(@"\\?\", StringComparison.Ordinal) || p.StartsWith(@"\\.\", StringComparison.Ordinal) || p.StartsWith(@"\??\", StringComparison.Ordinal)) && char.IsAsciiLetter(p[4]) && p[5] == ':') p = p[4..];
        // Windows expands short names (A~1) by asking the disk, which for another computer means connecting to it: there the name is taken as written
        if (p.StartsWith(@"\\", StringComparison.Ordinal) && !IsExactlyThisComputer(p[2..].Split('\\', 2)[0].TrimEnd('.')))
            return System.IO.Path.GetFullPath(p.Replace('~', '\uE000')).Replace('\uE000', '~');
        return System.IO.Path.GetFullPath(p);
    }

    /// <summary>A path on another computer, or one whose place cannot be told from its spelling (volume and device forms). Merely asking whether it exists may contact that computer with the user's Windows sign-in.</summary>
    public static bool IsNetworkPath(string path)
    {
        try { var full = Full(path); return full.StartsWith(@"\\", StringComparison.Ordinal) || full.StartsWith(@"\??\", StringComparison.Ordinal); } catch { return true; }
    }

    /// <summary>A path on a computer other than this one: nothing asks about such a place because a stored record mentions it.</summary>
    public static bool IsOtherComputer(string path)
    {
        try { return IsNetworkPath(Local(path)); } catch { return true; }
    }

    /// <summary>The full path, with this computer's own drive shares (named exactly) turned into drive paths.</summary>
    public static string Local(string path) => OwnDriveShare(Full(path), exactHost: true);

    // loose matching may only ever block; anything that leads to contacting the place needs the name to be exactly this computer
    private static bool IsExactlyThisComputer(string host)
    {
        var octets = host.Split('.');        // a loopback address is four numbers starting with 127; a name such as 127.example.com is someone else
        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase)
            || (octets.Length == 4 && octets[0] == "127" && octets.All(o => byte.TryParse(o, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _)));
    }

    /// <summary>A part of the path ends in a dot or a space. Windows drops those when it opens a path, so such a name silently stands for its neighbour.</summary>
    public static bool HasUnsafeName(string path) => path.Split('\\', '/').Any(s => s is not ("." or "..") && (s.EndsWith('.') || s.EndsWith(' ')));

    public const string UnsafeNameReason = "A name on its path ends in a dot or a space, which Windows cannot open safely. Rename it first.";

    /// <summary>This computer's own drive share (<c>\\localhost\C$\x</c>) as the drive path it is, so the local rules judge it; any other path unchanged.</summary>
    private static string OwnDriveShare(string full, bool exactHost = false)
    {
        if (!full.StartsWith(@"\\", StringComparison.Ordinal)) return full;
        var parts = full[2..].Split('\\', 3);
        string host = parts[0].TrimEnd('.'), machine = Environment.MachineName;
        bool own = exactHost ? IsExactlyThisComputer(host)
            : host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host.StartsWith("127.", StringComparison.Ordinal) || host.EndsWith("ipv6-literal.net", StringComparison.OrdinalIgnoreCase)
                || host.Equals(machine, StringComparison.OrdinalIgnoreCase) || host.StartsWith(machine + ".", StringComparison.OrdinalIgnoreCase);
        return own && parts.Length == 3 && parts[1].Length == 2 && char.IsAsciiLetter(parts[1][0]) && parts[1][1] == '$' ? parts[1][0] + @":\" + parts[2] : full;
    }

    /// <summary>
    /// Why a path must not be written to because of how it names the place: a volume or device form left after <see cref="Full"/>, or a system or startup folder of a network
    /// computer (which also covers this computer's other shares). The local rules compare drive letters and folders, so these would walk past them. Null otherwise.
    /// </summary>
    private static string? SpellingBlockReason(string full)
    {
        if (full.StartsWith(@"\??\", StringComparison.Ordinal) || full.StartsWith(@"\\?\", StringComparison.Ordinal) || full.StartsWith(@"\\.\", StringComparison.Ordinal))
            return "The path is not an ordinary drive or network path.";
        if (!full.StartsWith(@"\\", StringComparison.Ordinal)) return null;
        var parts = full[2..].Split('\\');
        string share = parts.Length > 1 ? parts[1] : "", first = parts.Length > 2 ? parts[2] : "";
        bool system = share.Equals("ADMIN$", StringComparison.OrdinalIgnoreCase)
            || share.Length == 2 && share[1] == '$' && new[] { "Windows", "Program Files", "Program Files (x86)", "ProgramData" }.Contains(first, StringComparer.OrdinalIgnoreCase)
            || (full + "\\").Contains(@"\AppData\Roaming\Microsoft\", StringComparison.OrdinalIgnoreCase) || (full + "\\").Contains(@"\Start Menu\Programs\", StringComparison.OrdinalIgnoreCase);
        return system ? "It is a system or startup folder of a network computer." : null;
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
        try { full = OwnDriveShare(Full(path)); } catch { return "The path is not valid."; }
        if (SpellingBlockReason(full) is { } spelled) return spelled;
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
