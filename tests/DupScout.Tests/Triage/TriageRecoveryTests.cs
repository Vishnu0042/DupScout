using System.Text.RegularExpressions;
using DupScout.Core.Quarantine;
using DupScout.Core.Triage;
using DupScout.Tests.Engine;

namespace DupScout.Tests.Triage;

/// <summary>
/// Start-up recovery. Each test writes the journal row a crash would have left (state Intent or Undoing) and arranges the disk the way that crash
/// point would have left it, then opens the session.
/// </summary>
public class TriageRecoveryTests : IDisposable
{
    private readonly TriageKit _k = new();
    public void Dispose() => _k.Dispose();

    private sealed record Crash(long Session, TriageItem Item, TriageMove Move, string Source, string Target, byte[] Bytes);

    private async Task<Crash> Interrupted(MoveState state = MoveState.Intent)
    {
        var src = _k.Env.Write("a.bin", TestEnv.Bytes(1, 5000));
        var s = await _k.Start();
        var id = s.Id; var item = s.Item("a.bin"); _k.Close(s);
        var folder = _k.Dest("A"); Directory.CreateDirectory(folder);
        var target = Path.Combine(folder, "a.bin");
        var move = new TriageMove { ItemId = item.Id, DestName = "A", Folder = folder, Source = src, Target = target, State = state, Stamp = QuarantineService.Stamp(src) };
        _k.Store.SaveMove(id, move);
        return new Crash(id, item, move, src, target, File.ReadAllBytes(src));
    }

    [Fact]
    public async Task An_unsettled_move_blocks_sorting_and_forgetting()
    {
        var c = await Interrupted();
        c.Move.Target = @"\\dupscout-no-such-host.invalid\share\a.bin";      // the destination cannot be reached: nothing can be decided
        _k.Store.SaveMove(c.Session, c.Move);
        Assert.Throws<InvalidOperationException>(() => TriageSession.Forget(_k.Store, c.Session, _k.Env.Root));
        var s = await _k.Open(c.Session);
        var item = s.Item("a.bin");
        Assert.Equal(ItemState.Attention, item.State);
        Assert.False(s.Sort(item.Id, "B"));
        Assert.True(File.Exists(c.Source));
    }

    [Fact]
    public async Task Crash_before_the_rename_leaves_the_file_pending()
    {
        var c = await Interrupted();
        var s = await _k.Open(c.Session);
        Assert.Equal(ItemState.Pending, s.Item("a.bin").State);
        Assert.True(File.Exists(c.Source));
        Assert.Null(s.Undo());
    }

    [Fact]
    public async Task Crash_after_the_rename_records_the_move_and_it_can_be_undone()
    {
        var c = await Interrupted();
        File.Move(c.Source, c.Target);
        var s = await _k.Open(c.Session);
        Assert.Equal(ItemState.Moved, s.Item("a.bin").State);
        Assert.False(s.Sort(c.Item.Id, "B"));
        s.Undo(); await s.DrainAsync();
        Assert.Equal(c.Bytes, File.ReadAllBytes(c.Source));
    }

    [Fact]
    public async Task Crash_between_recording_the_file_and_recording_the_move_still_ends_as_sorted()
    {
        var c = await Interrupted();                       // the move is still open (Intent)...
        File.Move(c.Source, c.Target);
        c.Item.State = ItemState.Moved; c.Item.DestName = "A";
        _k.Store.SaveItems(c.Session, new[] { c.Item });   // ...while the file is already recorded as moved
        var s = await _k.Open(c.Session);
        Assert.Equal(ItemState.Moved, s.Item("a.bin").State);
        s.Undo(); await s.DrainAsync();
        Assert.True(File.Exists(c.Source));
    }

    [Fact]
    public async Task Both_copies_present_are_both_kept_and_never_queued_again()
    {
        var c = await Interrupted();
        File.Copy(c.Source, c.Target); File.SetLastWriteTimeUtc(c.Target, File.GetLastWriteTimeUtc(c.Source));
        var s = await _k.Open(c.Session);
        var item = s.Item("a.bin");
        Assert.Equal(ItemState.Attention, item.State);
        Assert.False(s.Sort(item.Id, "B"));
        Assert.True(File.Exists(c.Source) && File.Exists(c.Target));
        Assert.Null(s.Undo());
    }

    [Fact]
    public async Task A_stranger_at_the_recorded_name_is_never_taken_for_the_moved_file()
    {
        var c = await Interrupted();
        File.Delete(c.Source);
        File.WriteAllText(c.Target, "a stranger");
        var s = await _k.Open(c.Session);
        Assert.Equal(ItemState.Attention, s.Item("a.bin").State);
        Assert.Null(s.Undo());
        Assert.Equal("a stranger", File.ReadAllText(c.Target));
    }

    [Fact]
    public async Task A_partial_copy_is_removed_while_the_original_is_in_place()
    {
        var c = await Interrupted();
        var temp = Path.Combine(c.Move.Folder, "~tri-0123456789abcdef" + QuarantineService.PartialSuffix);
        File.WriteAllBytes(temp, c.Bytes[..100]);
        c.Move.Temp = temp; _k.Store.SaveMove(c.Session, c.Move);
        var s = await _k.Open(c.Session);
        Assert.False(File.Exists(temp));
        Assert.Equal(ItemState.Pending, s.Item("a.bin").State);
    }

    [Fact]
    public async Task A_complete_temporary_copy_that_is_the_only_copy_is_given_its_name()
    {
        var c = await Interrupted();
        var temp = Path.Combine(c.Move.Folder, "~tri-0123456789abcdef" + QuarantineService.PartialSuffix);
        File.Copy(c.Source, temp); File.SetLastWriteTimeUtc(temp, c.Move.Stamp!.ModifiedUtc); File.Delete(c.Source);
        c.Move.Temp = temp; c.Move.Sha = DupScout.Core.Scanning.Hasher.Sha256Simple(temp); _k.Store.SaveMove(c.Session, c.Move);
        var s = await _k.Open(c.Session);
        Assert.Equal(c.Bytes, File.ReadAllBytes(c.Target));
        Assert.Equal(ItemState.Moved, s.Item("a.bin").State);
    }

    [Fact]
    public async Task An_incomplete_temporary_copy_that_is_the_only_trace_is_kept()
    {
        var c = await Interrupted();
        var temp = Path.Combine(c.Move.Folder, "~tri-0123456789abcdef" + QuarantineService.PartialSuffix);
        File.WriteAllBytes(temp, c.Bytes[..100]); File.Delete(c.Source);
        c.Move.Temp = temp; c.Move.Sha = "00"; _k.Store.SaveMove(c.Session, c.Move);
        var s = await _k.Open(c.Session);
        Assert.True(File.Exists(temp));
        Assert.Equal(ItemState.Attention, s.Item("a.bin").State);
    }

    [Fact]
    public async Task The_quarantine_sweep_never_touches_a_triage_temporary_file()
    {
        var src = _k.Env.Write("kept.bin", TestEnv.Bytes(1, 100));
        var r = _k.Env.Quarantine.Execute(_k.Env.Quarantine.Plan("t", new[] { (src, DupScout.Core.Models.GroupKind.Exact) }));
        _k.Env.Quarantine.Restore(r.OpId);                                            // makes the original folder one the sweep looks at
        var temp = Path.Combine(_k.Source, "~tri-0123456789abcdef" + QuarantineService.PartialSuffix);
        File.WriteAllText(temp, "x"); File.SetLastWriteTimeUtc(temp, DateTime.UtcNow.AddDays(-1));
        _k.Env.Quarantine.SweepStalePartials(TimeSpan.Zero);
        Assert.True(File.Exists(temp));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Crash_during_an_undo_is_settled_from_the_disk()
    {
        var c = await Interrupted(MoveState.Undoing);
        c.Move.UndoTarget = c.Source; _k.Store.SaveMove(c.Session, c.Move);
        var s = await _k.Open(c.Session);                                             // the file is back at its original place
        Assert.Equal(ItemState.Pending, s.Item("a.bin").State);
        Assert.True(File.Exists(c.Source));
    }

    [Fact]
    public async Task Crash_before_an_undo_moved_anything_leaves_it_sorted_and_undoable()
    {
        var c = await Interrupted(MoveState.Undoing);
        File.Move(c.Source, c.Target);
        var s = await _k.Open(c.Session);
        Assert.Equal(ItemState.Moved, s.Item("a.bin").State);
        s.Undo(); await s.DrainAsync();
        Assert.True(File.Exists(c.Source));
    }

    [Fact]
    public void Moves_and_copies_made_through_windows_calls_are_only_in_the_transfer_file_and_never_replace_or_copy_across()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory); while (root != null && !File.Exists(Path.Combine(root.FullName, "DupScout.sln"))) root = root.Parent;
        var pattern = new Regex(@"\b(MoveFileExW|MoveFileW|CopyFileExW|CopyFile2|ReplaceFileW|DeleteFileW)\b");
        var found = Directory.EnumerateFiles(Path.Combine(root!.FullName, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains(@"\obj\") && !f.Contains(@"\bin\") && pattern.IsMatch(File.ReadAllText(f))).Select(Path.GetFileName).ToList();
        Assert.Equal(new[] { "QuarantineService.Transfer.cs" }, found);
        var text = File.ReadAllText(Path.Combine(root.FullName, "src", "DupScout.Core", "Quarantine", "QuarantineService.Transfer.cs"));
        foreach (Match m in Regex.Matches(text, @"MoveFileExW\(Long\([^;]*?\), (\d+)\)")) Assert.Equal("0", m.Groups[1].Value);      // no REPLACE_EXISTING, no COPY_ALLOWED
        Assert.Equal(2, Regex.Matches(text, @"MoveFileExW\(Long\(").Count);
    }
}
