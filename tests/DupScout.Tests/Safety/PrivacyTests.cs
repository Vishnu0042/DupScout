using System.Security.Cryptography;
using System.Text.RegularExpressions;
using DupScout.Core.Ai.Faces;
using DupScout.Core.Infrastructure;

namespace DupScout.Tests.Safety;

/// <summary>What could leak: face templates at rest, names and templates in logs, old logs that name photo folders.</summary>
public class PrivacyTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dupscout-priv-" + Guid.NewGuid().ToString("N")[..8]);
    public PrivacyTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    static FaceRecord Face(int seed)
    {
        var e = new float[FaceBlob.Dim]; var r = new Random(seed); double n = 0; for (int i = 0; i < e.Length; i++) { e[i] = (float)(r.NextDouble() - .5); n += e[i] * e[i]; }
        for (int i = 0; i < e.Length; i++) e[i] /= (float)Math.Sqrt(n);
        return new FaceRecord(.9f, .1f, .2f, .3f, .3f, new float[10], 80, 60, e);
    }

    [Fact]
    public void Face_templates_are_encrypted_for_the_windows_account_in_production_and_the_default_is_on()
    {
        Assert.True(FaceBlob.Encrypt, "production must encrypt; only evaluation tools switch it off");
        var f = Face(1);
        var blob = FaceBlob.Write(new[] { f });
        Assert.Equal(0xF1, blob[0]);                                                  // 'protected' tag, not the plain one
        var raw = new byte[FaceBlob.Dim * 4]; Buffer.BlockCopy(f.Embedding!, 0, raw, 0, raw.Length);
        Assert.True(blob.AsSpan().IndexOf(raw.AsSpan(0, 32)) < 0, "template bytes must not appear in the stored blob");
        var back = Assert.Single(FaceBlob.Read(blob)!); Assert.Equal(f.Embedding, back.Embedding);
    }

    [Fact]
    public void A_template_blob_made_for_another_account_or_tampered_with_reads_as_not_analysed_never_as_data()
    {
        var f = Face(2); var blob = FaceBlob.Write(new[] { f });
        var tampered = (byte[])blob.Clone(); tampered[tampered.Length / 2] ^= 0x55;
        Assert.Null(FaceBlob.Read(tampered));
        // DPAPI with other entropy stands in for a blob written under another account / machine: unreadable, not an exception
        var body = new byte[200]; new Random(3).NextBytes(body);
        var foreign = new byte[] { 0xF1 }.Concat(ProtectedData.Protect(body, "somebody else"u8.ToArray(), DataProtectionScope.CurrentUser)).ToArray();
        Assert.Null(FaceBlob.Read(foreign));
        Assert.Null(FaceBlob.Read(new byte[] { 0xF9, 1, 2, 3, 4, 5 }));              // unknown tag
        Assert.Null(FaceBlob.Read(Array.Empty<byte>()));
    }

    [Fact]
    public void People_code_never_logs_names_templates_landmarks_or_photo_paths()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory); while (root != null && !File.Exists(Path.Combine(root.FullName, "DupScout.sln"))) root = root.Parent;
        var files = Directory.EnumerateFiles(Path.Combine(root!.FullName, "src", "DupScout.Core", "Ai", "Faces"), "*.cs").Append(Path.Combine(root.FullName, "src", "DupScout.Core", "Storage", "Store.People.cs"));
        var logCall = new Regex(@"\b_?[lL]og\.(Info|Warn|Error)\(");
        var secret = new Regex(@"(?i)name|embedding|template|landmark|\bpath\b|\bfile\b");
        var bad = new List<string>();
        foreach (var f in files)
        {
            var lines = File.ReadAllLines(f);
            for (int i = 0; i < lines.Length; i++) if (logCall.IsMatch(lines[i]) && secret.IsMatch(logCall.Split(lines[i], 2).Last())) bad.Add($"{Path.GetFileName(f)}:{i + 1}: {lines[i].Trim()}");
        }
        Assert.True(bad.Count == 0, string.Join("\n", bad));
    }

    [Fact]
    public void Tools_are_never_taken_from_a_relative_PATH_entry_that_would_depend_on_the_working_directory()
    {
        var dirs = ToolLocator.PathDirectories(@"C:\Tools\bin;.;tools;\rooted-on-current-drive;""C:\Quoted Dir"";;D:relative;\\server\share\bin").ToList();
        Assert.Equal(new[] { @"C:\Tools\bin", @"C:\Quoted Dir", @"\\server\share\bin" }, dirs);
        Assert.Empty(ToolLocator.PathDirectories(null));
    }

    [Fact]
    public void Old_logs_are_emptied_after_30_days_and_recent_ones_are_untouched()
    {
        var old = Path.Combine(_dir, "dupscout-20200101.log"); var recent = Path.Combine(_dir, "dupscout-20991231.log"); var other = Path.Combine(_dir, "notes.txt");
        File.WriteAllText(old, "Scan started: C:\\Users\\x\\Pictures\\Family"); File.WriteAllText(recent, "recent"); File.WriteAllText(other, "keep");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-45)); File.SetLastWriteTimeUtc(other, DateTime.UtcNow.AddDays(-400));
        Assert.Equal(1, FileLog.PruneOld(_dir, 30));
        Assert.Equal(0, new FileInfo(old).Length); Assert.Equal("recent", File.ReadAllText(recent)); Assert.Equal("keep", File.ReadAllText(other));
        Assert.Equal(0, FileLog.PruneOld(_dir, 30));                                    // idempotent
    }
}
