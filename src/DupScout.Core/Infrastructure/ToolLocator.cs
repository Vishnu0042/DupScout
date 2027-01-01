namespace DupScout.Core.Infrastructure;

/// <summary>
/// Locates optional external tools (ffmpeg/ffprobe), fully offline: explicit setting, app\tools, app dir, then PATH.
/// Video/audio similarity degrades to exact-hash-only when they are missing.
/// </summary>
public sealed class ToolLocator
{
    private string? _configuredDir;
    private string? _ffmpeg, _ffprobe;
    private bool _resolved;
    private readonly object _gate = new();

    private readonly bool _usePath;

    /// <param name="usePath">false = never look on PATH (used by tests that need "ffmpeg is not installed").</param>
    public ToolLocator(string? configuredDir = null, bool usePath = true) { _configuredDir = configuredDir; _usePath = usePath; }
    public void Configure(string? dir) { lock (_gate) { _configuredDir = dir; _resolved = false; } }

    public string? Ffmpeg { get { Resolve(); return _ffmpeg; } }
    public string? Ffprobe { get { Resolve(); return _ffprobe; } }
    public bool HasFfmpeg => Ffmpeg != null;

    private void Resolve()
    {
        if (_resolved) return;
        lock (_gate)
        {
            if (_resolved) return;
            _ffmpeg = Find("ffmpeg.exe");
            _ffprobe = Find("ffprobe.exe");
            _resolved = true;
        }
    }

    /// <summary>The folders of a PATH value that may be searched: absolute ones only. A relative entry ("." or "tools") would resolve against whatever the working directory is, which could be a scanned folder.</summary>
    public static IEnumerable<string> PathDirectories(string? pathValue) =>
        (pathValue ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries).Select(d => d.Trim().Trim((char)34)).Where(d => d.Length > 0 && System.IO.Path.IsPathFullyQualified(d));

    private string? Find(string exe)
    {
        var dirs = new List<string>();
        if (!string.IsNullOrWhiteSpace(_configuredDir)) dirs.Add(_configuredDir);
        dirs.Add(System.IO.Path.Combine(AppContext.BaseDirectory, "tools"));
        dirs.Add(AppContext.BaseDirectory);
        if (_usePath) dirs.AddRange(PathDirectories(Environment.GetEnvironmentVariable("PATH")));
        foreach (var d in dirs)
        {
            try
            {
                var p = System.IO.Path.Combine(d.Trim().Trim((char)34), exe);
                if (File.Exists(p)) return p;
            }
            catch { /* bad PATH entry */ }
        }
        return null;
    }
}
