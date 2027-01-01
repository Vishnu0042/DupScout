using System.Security.Cryptography;
using System.Text;

namespace DupScout.Accuracy;

/// <summary>Locations inside the test-data tree. Everything the harness writes lives under the directories it owns.</summary>
public sealed class DataRoot
{
    public const string DefaultRoot = @"C:\dev\dupscout-testdata";
    public static readonly string[] Categories = { "images", "videos", "audio", "documents", "other" };

    public string Root { get; }
    public string Sources => Path.Combine(Root, "sources");
    public string Variants => Path.Combine(Root, "variants");
    public string Generated => Path.Combine(Root, "generated");
    public string Manifests => Path.Combine(Root, "manifests");
    public string Haystacks => Path.Combine(Root, "haystacks");
    public string Reports => Path.Combine(Root, "reports");
    public string Db => Path.Combine(Root, "db");

    public DataRoot(string? root = null)
    {
        Root = Path.GetFullPath(root ?? Environment.GetEnvironmentVariable("DUPSCOUT_TESTDATA") ?? DefaultRoot);
    }

    public string Haystack(string name) => Path.Combine(Haystacks, name);
    public string ManifestPath(string referenceId) => Path.Combine(Manifests, referenceId + ".json");

    /// <summary>
    /// Deterministic, content-independent haystack location for a file: two nested folders and a hash name, so file names and
    /// folders reveal nothing about the role of the file. <paramref name="key"/> must be unique per haystack file.
    /// </summary>
    public static string HashedRelPath(string key, string ext)
    {
        var h = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();
        return $"{h[0]}{h[1]}/{h[2]}{h[3]}/{h.Substring(4, 20)}{ext}";
    }

    /// <summary>Relative path with forward slashes (the manifest convention).</summary>
    public static string Norm(string relPath) => relPath.Replace('\\', '/');

    public static string Sha256File(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20, FileOptions.SequentialScan);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    /// <summary>Stable 32-bit seed from text (string.GetHashCode is randomised per process).</summary>
    public static int Seed(string text) => BitConverter.ToInt32(SHA256.HashData(Encoding.UTF8.GetBytes(text)), 0) & 0x7fffffff;
}
