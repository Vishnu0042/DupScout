namespace DupScout.Core.Infrastructure;

public interface ILog
{
    void Info(string message);
    void Warn(string message);
    void Error(string message, Exception? ex = null);
}

public sealed class NullLog : ILog
{
    public static readonly NullLog Instance = new();
    public void Info(string message) { }
    public void Warn(string message) { }
    public void Error(string message, Exception? ex = null) { }
}

/// <summary>Thread-safe daily-file logger under %LOCALAPPDATA%\DupScout\logs.</summary>
public sealed class FileLog : ILog
{
    private readonly object _gate = new();
    private readonly string _path;
    public FileLog(string? path = null)
    {
        _path = path ?? System.IO.Path.Combine(AppPaths.LogDir, $"dupscout-{DateTime.Now:yyyyMMdd}.log");
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(_path)!);
    }
    private void Write(string level, string msg)
    {
        try { lock (_gate) File.AppendAllText(_path, $"{DateTime.Now:HH:mm:ss.fff} [{level}] {msg}{Environment.NewLine}"); } catch { /* logging must never throw */ }
    }
    /// <summary>
    /// Logs name scan folders and the photos that failed, so they are as private as the index: a log older than <paramref name="keepDays"/> days is emptied (truncated, not removed:
    /// DupScout's delete calls stay in the audited places) so paths do not accumulate forever. Returns how many were emptied.
    /// </summary>
    public static int PruneOld(string dir, int keepDays = 30)
    {
        int n = 0;
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir, "dupscout-*.log"))
            {
                try       // one read-only or locked log must not stop the others from being emptied
                {
                    if (!f.EndsWith(".log", StringComparison.OrdinalIgnoreCase)) continue;      // Windows' wildcard rule also lets "x.logs" match "*.log"
                    var fi = new FileInfo(f);
                    if ((fi.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0) continue;   // a link could lead to a file outside the logs folder, which must never be touched
                    if (fi.Length > 0 && fi.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-keepDays)) { using (new FileStream(f, FileMode.Truncate, FileAccess.Write, FileShare.ReadWrite)) { } n++; }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* locked or read-only: next time */ }
            }
        }
        catch { /* housekeeping only */ }
        return n;
    }

    public void Info(string message) => Write("INF", message);
    public void Warn(string message) => Write("WRN", message);
    public void Error(string message, Exception? ex = null) => Write("ERR", ex == null ? message : $"{message}: {ex}");
}
