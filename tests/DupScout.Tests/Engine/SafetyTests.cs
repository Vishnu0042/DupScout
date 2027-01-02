using System.Text.RegularExpressions;

namespace DupScout.Tests.Engine;

public class SafetyTests
{
    private static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !File.Exists(Path.Combine(d.FullName, "DupScout.sln"))) d = d.Parent;
        return d?.FullName ?? throw new InvalidOperationException("repo root not found");
    }

    /// <summary>The app must have no permanent-delete feature. Deleting APIs may appear only inside QuarantineService (verified source-side removal of an approved cross-volume move, our own partial copies, restore of our quarantine copy).</summary>
    [Fact]
    public void No_delete_apis_outside_quarantine_service()
    {
        var pattern = new Regex(@"\b(File\.Delete|Directory\.Delete|FileInfo\b.*\.Delete\(|DirectoryInfo\b.*\.Delete\(|DeleteFile|RemoveDirectory|SHFileOperation|IFileOperation|FileSystem\.Delete|RecycleBin|FOF_ALLOWUNDO|\.Delete\(\))");
        var offenders = new List<string>();
        foreach (var f in Directory.EnumerateFiles(Path.Combine(RepoRoot(), "src"), "*.cs", SearchOption.AllDirectories))
        {
            if (f.Contains(@"\obj\") || f.Contains(@"\bin\")) continue;
            if (Path.GetFileName(f) == "QuarantineService.cs") continue;
            if (Path.GetFileName(f) == "ModelStore.cs" && f.Contains(@"\DupScout.Core\Ai\")) continue;   // deletes only inside the models folder (DeleteDir refuses anything else; see ModelManagementTests)
            if (Path.GetFileName(f) == "Database.cs" && f.Contains(@"\Storage\") && File.ReadAllText(f).Split("File.Delete(").Length == 2 && File.ReadAllText(f).Contains("bak-v5-people")) continue;   // exactly one delete: the copies of the database that DupScout itself made (bak-v*, bak-v5-people, corrupt-*), exact names only; see ServiceFindingsTests
            var lines = File.ReadAllLines(f);
            for (int i = 0; i < lines.Length; i++) if (pattern.IsMatch(lines[i])) offenders.Add($"{Path.GetFileName(f)}:{i + 1}: {lines[i].Trim()}");
        }
        Assert.True(offenders.Count == 0, "Delete APIs found outside QuarantineService:\n" + string.Join("\n", offenders));
    }

    [Fact]
    public void Quarantine_service_deletes_only_in_the_audited_places()
    {
        var src = File.ReadAllText(Path.Combine(RepoRoot(), "src", "DupScout.Core", "Quarantine", "QuarantineService.cs"));
        Assert.Equal(1, Regex.Matches(src, @"File\.Delete\(").Count);   // RemoveOwn (our own temp/rejected copies); a user's file is never removed by path
        Assert.Equal(1, Regex.Matches(src, @"\n        uint delete = ").Count);   // DeleteIfUnchanged: a user's file goes only through the handle that checked it
        Assert.DoesNotContain("Directory.Delete", src);
    }

    [Fact]
    public void Only_the_model_downloader_makes_network_calls()   // 3.0.x: optional model download on an explicit user click; everything else is offline
    {
        var banned = new Regex(@"HttpClient|WebClient|WebRequest|TcpClient|UdpClient|Socket\b|System\.Net\.Http|NetworkInformation|Dns\.");
        var offenders = new List<string>();
        foreach (var f in Directory.EnumerateFiles(Path.Combine(RepoRoot(), "src"), "*.cs", SearchOption.AllDirectories))
        {
            if (f.Contains(@"\obj\") || f.Contains(@"\bin\")) continue;
            if (Path.GetFileName(f) == "ModelDownloader.cs" && f.Contains(@"\DupScout.Core\Ai\")) continue;   // the single audited exception
            var lines = File.ReadAllLines(f);
            for (int i = 0; i < lines.Length; i++) if (banned.IsMatch(lines[i])) offenders.Add($"{Path.GetFileName(f)}:{i + 1}");
        }
        Assert.True(offenders.Count == 0, "Network APIs referenced: " + string.Join(", ", offenders));
    }
}
