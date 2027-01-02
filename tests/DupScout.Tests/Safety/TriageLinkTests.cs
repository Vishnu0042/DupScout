using System.Diagnostics;
using DupScout.Core.Triage;
using DupScout.Tests.Triage;
using Xunit;

namespace DupScout.Tests.Safety;

/// <summary>F51: a folder of a listed file is swapped for a link after the listing.</summary>
public sealed class TriageLinkTests : IDisposable
{
    private readonly TriageKit _k = new();
    private string? _link;
    public void Dispose()
    {
        if (_link != null && Directory.Exists(_link)) Directory.Delete(_link);      // the link itself, never what it points to
        _k.Dispose();
    }

    [Fact]
    public async Task A_file_behind_a_folder_that_became_a_link_is_not_followed()
    {
        _k.Env.Write("sub/doc.txt", new byte[] { 1, 2, 3 }, new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var outside = Path.Combine(_k.Env.Root, "outside"); Directory.CreateDirectory(outside);
        var theirs = Path.Combine(outside, "doc.txt"); File.WriteAllBytes(theirs, new byte[] { 1, 2, 3 }); File.SetLastWriteTimeUtc(theirs, new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var config = _k.Config(); config.Recursive = true;
        var s = await _k.Start(config);
        var item = s.Item("doc.txt");
        Assert.False(s.ReachedThroughLink(item));

        var sub = Path.Combine(_k.Source, "sub"); Directory.Delete(sub, true);
        using (var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{sub}\" \"{outside}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!) p.WaitForExit();
        _link = sub;

        Assert.True(s.ReachedThroughLink(item));
        await s.Sort("doc.txt", "A");
        Assert.True(File.Exists(theirs), "a file outside the source folder was moved");
        Assert.Equal(ItemState.Attention, s.Item("doc.txt").State);
    }

    [Fact]
    public async Task Undo_does_not_put_a_file_back_through_a_folder_that_became_a_link()
    {
        _k.Env.Write("sub/doc.txt", new byte[] { 1, 2, 3 });
        var outside = Path.Combine(_k.Env.Root, "outside"); Directory.CreateDirectory(outside);
        var config = _k.Config(); config.Recursive = true;
        var s = await _k.Start(config);
        await s.Sort("doc.txt", "A");

        var sub = Path.Combine(_k.Source, "sub"); Directory.Delete(sub, true);
        using (var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{sub}\" \"{outside}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!) p.WaitForExit();
        _link = sub;

        s.Undo();
        await s.DrainAsync();
        Assert.Empty(Directory.GetFiles(outside));
        Assert.True(File.Exists(_k.Dest("A", "doc.txt")), "the sorted file stays where it was put");
    }
}
