namespace DupScout.Core.Infrastructure;

/// <summary>
/// Where DupScout keeps its database, settings, logs and imported models. Order of precedence:
/// 1. environment variable DUPSCOUT_DATA (tests, scripted use);
/// 2. **portable mode**: a file named <c>portable.txt</c> next to DupScout.exe (the portable ZIP ships one) means "everything lives in the <c>data</c>
///    folder next to the program", so the folder can be copied to a USB drive or deleted without leaving anything behind;
/// 3. otherwise %LOCALAPPDATA%\DupScout (the installed app).
/// If the portable data folder cannot be created (read-only location) the app falls back to %LOCALAPPDATA%\DupScout.
/// </summary>
public static class AppPaths
{
    public const string PortableMarker = "portable.txt";

    public static string Resolve(string? envOverride, string baseDir, string localAppData)
    {
        if (!string.IsNullOrWhiteSpace(envOverride)) return envOverride;
        if (File.Exists(System.IO.Path.Combine(baseDir, PortableMarker))) return System.IO.Path.Combine(baseDir, "data");
        return System.IO.Path.Combine(localAppData, "DupScout");
    }

    /// <summary>True when the portable marker is present and no environment override is active.</summary>
    public static bool IsPortable =>
        string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DUPSCOUT_DATA")) && File.Exists(System.IO.Path.Combine(AppContext.BaseDirectory, PortableMarker));

    public static string DataDir
    {
        get
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var d = Resolve(Environment.GetEnvironmentVariable("DUPSCOUT_DATA"), AppContext.BaseDirectory, local);
            try { Directory.CreateDirectory(d); }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException)
            {
                d = System.IO.Path.Combine(local, "DupScout");      // portable folder is read-only: fall back rather than fail to start
                Directory.CreateDirectory(d);
            }
            return d;
        }
    }
    public static string DbPath => System.IO.Path.Combine(DataDir, "dupscout.db");
    public static string SettingsPath => System.IO.Path.Combine(DataDir, "settings.json");
    public static string LogDir { get { var d = System.IO.Path.Combine(DataDir, "logs"); Directory.CreateDirectory(d); return d; } }
    public static string ModelDir { get { var d = System.IO.Path.Combine(DataDir, "models"); Directory.CreateDirectory(d); return d; } }
}
