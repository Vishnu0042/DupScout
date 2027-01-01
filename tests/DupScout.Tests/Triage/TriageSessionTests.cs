using System.Security.AccessControl;
using System.Security.Principal;
using DupScout.Core.Quarantine;
using DupScout.Core.Triage;
using DupScout.Tests.Engine;

namespace DupScout.Tests.Triage;

public class TriageSessionTests : IDisposable
{
    private readonly TriageKit _k = new();
    public void Dispose() => _k.Dispose();
    private string Write(string rel, int seed = 1, int len = 5000) => _k.Env.Write(rel, TestEnv.Bytes(seed, len));

    // ---------------- queue ----------------
    [Fact]
    public async Task An_empty_folder_gives_an_empty_queue()
    {
        var s = await _k.Start();
        Assert.Empty(s.Items);
        Assert.Equal(new TriageCounts(0, 0, 0, 0, 0, 0), s.Counts);
        Assert.Null(s.Undo());
    }

    [Fact]
    public async Task Hundreds_of_mixed_files_are_listed_in_natural_order_including_empty_ones()
    {
        for (int i = 1; i <= 300; i++) Write($"file{i}.{(i % 2 == 0 ? "jpg" : "pdf")}", i, 100);
        _k.Env.Write("empty.txt", Array.Empty<byte>());
        var s = await _k.Start();
        Assert.Equal(301, s.Items.Count);
        var names = s.Items.Select(i => i.Name).ToList();
        Assert.True(names.IndexOf("file2.jpg") < names.IndexOf("file10.jpg"));
        Assert.Equal(301, s.Counts.Remaining);
    }

    [Fact]
    public async Task Subfolders_are_listed_only_when_asked_and_a_destination_inside_the_source_is_never_listed()
    {
        Write("top.bin"); Write("sub/deep.bin", 2); Write("Sorted/already.bin", 3);
        var config = _k.Config(Path.Combine(_k.Source, "Sorted"));
        Assert.Equal(new[] { "top.bin" }, (await _k.Start(config)).Items.Select(i => i.Name));
        config.Recursive = true;
        var s = await _k.Start(config);
        Assert.Equal(new[] { "deep.bin", "top.bin" }, s.Items.Select(i => i.Name).OrderBy(n => n));
        await s.Sort("top.bin", "Sorted");
        await s.RefreshAsync();
        Assert.Equal(ItemState.Moved, s.Item("top.bin").State);
        Assert.Equal(2, s.Items.Count);
    }

    [Fact]
    public async Task Hidden_files_are_not_offered_but_are_reported()
    {
        Write("seen.bin"); File.SetAttributes(Write("hidden.bin", 2), FileAttributes.Hidden);
        var s = await _k.Start();
        Assert.Equal("seen.bin", Assert.Single(s.Items).Name);
        Assert.Contains("1 hidden files", s.NotListed);
    }

    [Fact]
    public async Task Files_added_and_removed_outside_show_up_on_refresh()
    {
        var a = Write("a.bin"); Write("b.bin", 2);
        var s = await _k.Start();
        File.Delete(a); Write("c.bin", 3);
        await s.RefreshAsync();
        Assert.Equal(ItemState.Missing, s.Item("a.bin").State);
        Assert.Equal(ItemState.Pending, s.Item("c.bin").State);
        Write("a.bin");
        await s.RefreshAsync();
        Assert.Equal(ItemState.Pending, s.Item("a.bin").State);
        Assert.Equal(3, s.Items.Count);
    }

    // ---------------- moving ----------------
    [Fact]
    public async Task A_move_creates_the_folder_keeps_name_content_and_time_and_counts()
    {
        var src = Write("photo.jpg"); var bytes = File.ReadAllBytes(src);
        var time = new DateTime(2020, 5, 4, 3, 2, 1, DateTimeKind.Utc); File.SetLastWriteTimeUtc(src, time);
        Write("other.jpg", 2);
        var s = await _k.Start();
        await s.Sort("photo.jpg", "A");
        var dest = _k.Dest("A", "photo.jpg");
        Assert.False(File.Exists(src));
        Assert.Equal(bytes, File.ReadAllBytes(dest));
        Assert.Equal(time, File.GetLastWriteTimeUtc(dest));
        Assert.Equal(new TriageCounts(2, 1, 0, 1, 0, 0), s.Counts);
    }

    [Theory]
    [InlineData("Ünïcødé 写真 (κόπια).jpg")]
    [InlineData("with  spaces & ampersand %.txt")]
    public async Task Unusual_names_move(string name)
    {
        Write(name);
        var s = await _k.Start();
        await s.Sort(name, "A");
        Assert.True(File.Exists(_k.Dest("A", name)), string.Join("; ", _k.Notices));
    }

    [Fact]
    public async Task A_very_long_name_is_moved_and_renamed_to_fit_on_conflict()
    {
        var name = new string('n', 250) + ".bin";
        Write(name);
        Directory.CreateDirectory(_k.Dest("A")); File.WriteAllText(_k.Dest("A", name), "already here");
        var s = await _k.Start();
        await s.Sort(name, "A");
        Assert.Equal(ItemState.Moved, s.Item(name).State);
        Assert.Equal("already here", File.ReadAllText(_k.Dest("A", name)));
        var other = Directory.GetFiles(_k.Dest("A")).Single(f => Path.GetFileName(f) != name);
        Assert.Equal(255, Path.GetFileName(other).Length);
    }

    [Fact]
    public async Task A_name_conflict_never_overwrites_rename_skip_and_ask_leave_both_files()
    {
        Write("a.txt", 1); Write("b.txt", 2); Write("c.txt", 3);
        Directory.CreateDirectory(_k.Dest("A"));
        foreach (var n in new[] { "a.txt", "b.txt", "c.txt" }) File.WriteAllText(_k.Dest("A", n), "old " + n);
        var s = await _k.Start();

        await s.Sort("a.txt", "A", ConflictPolicy.Rename);
        Assert.True(File.Exists(_k.Dest("A", "a (1).txt")));
        Assert.Equal("Saved as a (1).txt", s.Item("a.txt").Note);

        await s.Sort("b.txt", "A", ConflictPolicy.Skip);
        Assert.Equal(ItemState.Skipped, s.Item("b.txt").State);

        await s.Sort("c.txt", "A", ConflictPolicy.Ask);
        Assert.Equal(ItemState.Attention, s.Item("c.txt").State);

        Assert.True(File.Exists(Path.Combine(_k.Source, "b.txt")) && File.Exists(Path.Combine(_k.Source, "c.txt")));
        foreach (var n in new[] { "a.txt", "b.txt", "c.txt" }) Assert.Equal("old " + n, File.ReadAllText(_k.Dest("A", n)));
    }

    [Fact]
    public async Task A_locked_file_stays_where_it_is_and_can_be_sorted_after_it_is_released()
    {
        var p = Write("locked.bin");
        var s = await _k.Start();
        using (new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await s.Sort("locked.bin", "A");
            Assert.Equal(ItemState.Attention, s.Item("locked.bin").State);
            Assert.True(File.Exists(p));
        }
        await s.Sort("locked.bin", "A");
        Assert.Equal(ItemState.Moved, s.Item("locked.bin").State);
    }

    [Fact]
    public async Task A_read_only_file_moves_and_stays_read_only()
    {
        var p = Write("ro.bin"); File.SetAttributes(p, FileAttributes.ReadOnly);
        var s = await _k.Start();
        await s.Sort("ro.bin", "A");
        var dest = _k.Dest("A", "ro.bin");
        Assert.True((File.GetAttributes(dest) & FileAttributes.ReadOnly) != 0);
        File.SetAttributes(dest, FileAttributes.Normal);
    }

    [Fact]
    public async Task A_destination_without_write_permission_leaves_the_file_alone()
    {
        var p = Write("x.bin");
        var folder = new DirectoryInfo(_k.Dest("A")); folder.Create();
        var me = WindowsIdentity.GetCurrent().User!;
        var deny = new FileSystemAccessRule(me, FileSystemRights.CreateFiles | FileSystemRights.CreateDirectories, AccessControlType.Deny);
        var sec = folder.GetAccessControl(); sec.AddAccessRule(deny); folder.SetAccessControl(sec);
        try
        {
            var s = await _k.Start();
            await s.Sort("x.bin", "A");
            Assert.True(File.Exists(p));
            Assert.Equal(ItemState.Attention, s.Item("x.bin").State);
            Assert.Contains("denied", s.Item("x.bin").Note, StringComparison.OrdinalIgnoreCase);
        }
        finally { sec = folder.GetAccessControl(); sec.RemoveAccessRule(deny); folder.SetAccessControl(sec); }
    }

    [Fact]
    public async Task A_file_changed_after_listing_or_gone_is_not_moved()
    {
        var p = Write("edited.bin"); var gone = Write("gone.bin", 2);
        var s = await _k.Start();
        File.WriteAllBytes(p, TestEnv.Bytes(9, 100)); File.Delete(gone);
        await s.Sort("edited.bin", "A"); await s.Sort("gone.bin", "A");
        Assert.True(File.Exists(p));
        Assert.Equal(ItemState.Attention, s.Item("edited.bin").State);
        Assert.Equal(ItemState.Missing, s.Item("gone.bin").State);
        await s.Sort("edited.bin", "A");           // after having been looked at again it can be sorted
        Assert.Equal(ItemState.Moved, s.Item("edited.bin").State);
    }

    [Fact]
    public async Task A_large_file_moves_without_being_read()
    {
        var p = Path.Combine(_k.Source, "big.mp4");
        using (var fs = File.Create(p)) fs.SetLength(3L << 30);
        var s = await _k.Start();
        await s.Sort("big.mp4", "A");
        Assert.Equal(3L << 30, new FileInfo(_k.Dest("A", "big.mp4")).Length);
    }

    // ---------------- another drive (subst: different root, same disk; MoveFileEx still renames, so the copy branch is forced by the hook below) ----------------
    [SkippableFact]
    public async Task Across_drives_the_file_is_copied_verified_and_only_then_removed()
    {
        var p = Write("big.bin", 4, 3_000_000); var bytes = File.ReadAllBytes(p);
        File.WriteAllText(p + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3");
        using var other = OtherVolume.Require(_k.Env.Root);
        var points = new List<string>();
        _k.Env.Quarantine.FaultInjection = (point, _) => points.Add(point);
        var s = await _k.Start(_k.Config(Path.Combine(other.Folder, "A")));
        await s.Sort("big.bin", "A");
        var dest = Path.Combine(other.Folder, "A", "big.bin");
        Assert.Contains("copy-chunk", points);
        Assert.Contains("before-source-delete", points);
        Assert.False(File.Exists(p));
        Assert.Equal(bytes, File.ReadAllBytes(dest));
        Assert.Contains("ZoneId=3", File.ReadAllText(dest + ":Zone.Identifier"));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(dest)!));

        s.Undo(); await s.DrainAsync();
        Assert.Equal(bytes, File.ReadAllBytes(p));
        Assert.False(File.Exists(dest));
    }

    [SkippableFact]
    public async Task A_copy_that_fails_part_way_leaves_the_original_and_no_leftover()
    {
        var p = Write("big.bin", 4, 3_000_000);
        using var other = OtherVolume.Require(_k.Env.Root);
        _k.Env.Quarantine.FaultInjection = (point, _) => { if (point == "copy-chunk") throw new IOException("disk full", unchecked((int)0x80070070)); };
        var s = await _k.Start(_k.Config(Path.Combine(other.Folder, "A")));
        await s.Sort("big.bin", "A");
        Assert.True(File.Exists(p));
        Assert.Empty(Directory.GetFiles(Path.Combine(other.Folder, "A")));
        Assert.Equal(ItemState.Attention, s.Item("big.bin").State);
        Assert.Contains("free space", s.Item("big.bin").Note);
    }

    [SkippableFact]
    public async Task When_the_original_cannot_be_removed_after_the_copy_the_copy_is_taken_back()
    {
        var p = Write("big.bin", 4, 200_000);
        using var other = OtherVolume.Require(_k.Env.Root);
        _k.Env.Quarantine.FaultInjection = (point, _) => { if (point == "before-source-delete") throw new UnauthorizedAccessException("no"); };
        var s = await _k.Start(_k.Config(Path.Combine(other.Folder, "A")));
        await s.Sort("big.bin", "A");
        Assert.True(File.Exists(p));
        Assert.Empty(Directory.GetFiles(Path.Combine(other.Folder, "A")));
    }

    [SkippableFact]
    public async Task A_read_only_file_crosses_drives_and_keeps_the_flag()
    {
        var p = Write("ro.bin"); File.SetAttributes(p, FileAttributes.ReadOnly);
        using var other = OtherVolume.Require(_k.Env.Root);
        var s = await _k.Start(_k.Config(Path.Combine(other.Folder, "A")));
        await s.Sort("ro.bin", "A");
        var dest = Path.Combine(other.Folder, "A", "ro.bin");
        Assert.False(File.Exists(p), s.Item("ro.bin").Note);
        Assert.True((File.GetAttributes(dest) & FileAttributes.ReadOnly) != 0);
        s.Undo(); await s.DrainAsync();
        Assert.True((File.GetAttributes(p) & FileAttributes.ReadOnly) != 0);
        File.SetAttributes(p, FileAttributes.Normal);
    }

    // ---------------- review findings ----------------
    [SkippableFact]
    public async Task An_original_deleted_after_the_copy_never_costs_the_copy()
    {
        var p = Write("only.bin"); var bytes = File.ReadAllBytes(p);
        using var other = OtherVolume.Require(_k.Env.Root);
        var s = await _k.Start(_k.Config(Path.Combine(other.Folder, "A")));
        _k.Env.Quarantine.FaultInjection = (point, path) => { if (point == "before-source-delete") File.Delete(path); };
        await s.Sort("only.bin", "A");
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(other.Folder, "A", "only.bin")));
        Assert.Equal(ItemState.Moved, s.Item("only.bin").State);
    }

    [SkippableFact]
    public async Task An_original_deleted_before_the_copy_was_verified_leaves_the_copy_behind()
    {
        var p = Write("gone.bin"); var bytes = File.ReadAllBytes(p);
        using var other = OtherVolume.Require(_k.Env.Root);
        var folder = Path.Combine(other.Folder, "A");
        var s = await _k.Start(_k.Config(folder));
        _k.Env.Quarantine.FaultInjection = (point, _) => { if (point == "copied") File.Delete(p); };
        await s.Sort("gone.bin", "A");
        var kept = Assert.Single(Directory.GetFiles(folder));
        Assert.Equal(bytes, File.ReadAllBytes(kept));
        Assert.Contains(Path.GetFileName(kept), s.Item("gone.bin").Note);
        Assert.NotEqual(ItemState.Moved, s.Item("gone.bin").State);
    }

    [SkippableFact]
    public async Task A_file_already_in_the_destination_is_never_recorded_as_the_moved_one()
    {
        var p = Write("same.bin");
        using var other = OtherVolume.Require(_k.Env.Root);
        var folder = Path.Combine(other.Folder, "A"); Directory.CreateDirectory(folder);
        var theirs = Path.Combine(folder, "same.bin"); File.Copy(p, theirs); File.SetLastWriteTimeUtc(theirs, File.GetLastWriteTimeUtc(p));
        var s = await _k.Start(_k.Config(folder));
        _k.Env.Quarantine.FaultInjection = (point, _) => { if (point == "copy-chunk") { File.Delete(p); throw new IOException("boom"); } };
        await s.Sort("same.bin", "A");
        Assert.NotEqual(ItemState.Moved, s.Item("same.bin").State);
        Assert.Null(s.Undo());
        Assert.True(File.Exists(theirs));
    }

    [Fact]
    public void A_file_that_no_longer_matches_its_stamp_is_not_moved()
    {
        var p = Write("waited.bin");
        var stamp = QuarantineService.Stamp(p);
        File.WriteAllBytes(p, TestEnv.Bytes(9, 100));
        var journal = new TransferJournal(_ => { }, _ => { }, _ => { });
        var refused = Assert.Throws<MoveRefusedException>(() => _k.Env.Quarantine.Transfer(p, QuarantineService.Candidates(_k.Dest("A"), "waited.bin", true), journal, default, stamp));
        Assert.Equal(RefusalKind.ChangedSinceScan, refused.Kind);
        Assert.True(File.Exists(p));
    }

    [Fact]
    public async Task A_file_that_could_not_be_recorded_does_not_join_the_queue()
    {
        Write("first.bin");
        var s = await _k.Start();
        using (var c = _k.Env.Db.Open())
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "CREATE TRIGGER no_new_items BEFORE INSERT ON triage_items BEGIN SELECT RAISE(ABORT, 'disk full'); END";
            cmd.ExecuteNonQuery();
        }
        Write("second.bin", 2);
        await Assert.ThrowsAnyAsync<Exception>(() => s.RefreshAsync());
        Assert.Equal("first.bin", Assert.Single(s.Items).Name);
        Assert.True(s.Items[0].Id > 0);
    }

    [Fact]
    public async Task A_session_cannot_be_forgotten_while_it_is_open()
    {
        Write("a.bin");
        var s = await _k.Start();
        Assert.Throws<InvalidOperationException>(() => TriageSession.Forget(_k.Store, s.Id, _k.Env.Root));
        _k.Close(s);
        TriageSession.Forget(_k.Store, s.Id, _k.Env.Root);
        Assert.Empty(_k.Store.ListSessions(5));
    }

    // ---------------- undo ----------------
    [Fact]
    public async Task Undo_takes_moves_back_newest_first()
    {
        var a = Write("a.bin"); var b = Write("b.bin", 2);
        var s = await _k.Start();
        await s.Sort("a.bin", "A"); await s.Sort("b.bin", "B");
        Assert.Equal("b.bin", s.Undo()!.Name); await s.DrainAsync();
        Assert.True(File.Exists(b)); Assert.False(File.Exists(a));
        Assert.Equal("a.bin", s.Undo()!.Name); await s.DrainAsync();
        Assert.True(File.Exists(a));
        Assert.Null(s.Undo());
        Assert.Equal(new TriageCounts(2, 0, 0, 2, 0, 0), s.Counts);
    }

    [Fact]
    public async Task Undo_of_a_renamed_move_restores_the_original_name()
    {
        var a = Write("a.txt");
        Directory.CreateDirectory(_k.Dest("A")); File.WriteAllText(_k.Dest("A", "a.txt"), "old");
        var s = await _k.Start();
        await s.Sort("a.txt", "A");
        s.Undo(); await s.DrainAsync();
        Assert.True(File.Exists(a));
        Assert.False(File.Exists(_k.Dest("A", "a (1).txt")));
        Assert.Equal("old", File.ReadAllText(_k.Dest("A", "a.txt")));
    }

    [Fact]
    public async Task Undo_refuses_to_touch_an_occupied_original_place_until_a_new_name_is_accepted()
    {
        var a = Write("a.bin"); var bytes = File.ReadAllBytes(a);
        var s = await _k.Start();
        await s.Sort("a.bin", "A");
        File.WriteAllText(a, "a newcomer");
        s.Undo(); await s.DrainAsync();
        var blocked = Assert.Single(_k.Blocked);
        Assert.Equal(UndoBlock.NameTaken, blocked.Reason);
        Assert.Equal("a newcomer", File.ReadAllText(a));
        Assert.True(File.Exists(_k.Dest("A", "a.bin")));

        s.UndoAnyway(blocked.Move, allowRename: true, acceptEdited: false); await s.DrainAsync();
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(_k.Source, "a (restored 1).bin")));
        Assert.Equal("a newcomer", File.ReadAllText(a));
    }

    [Fact]
    public async Task Undo_asks_before_moving_back_a_file_edited_after_it_was_sorted()
    {
        var a = Write("a.bin");
        var s = await _k.Start();
        await s.Sort("a.bin", "A");
        var dest = _k.Dest("A", "a.bin");
        using (var fs = new FileStream(dest, FileMode.Append)) fs.WriteByte(1);       // same file, edited
        s.Undo(); await s.DrainAsync();
        var blocked = Assert.Single(_k.Blocked);
        Assert.Equal(UndoBlock.Edited, blocked.Reason);
        Assert.True(File.Exists(dest));
        s.UndoAnyway(blocked.Move, false, acceptEdited: true); await s.DrainAsync();
        Assert.True(File.Exists(a));
        Assert.Equal(5001, new FileInfo(a).Length);
    }

    [Fact]
    public async Task Undo_never_takes_a_different_file_and_a_stuck_undo_does_not_block_older_ones()
    {
        var a = Write("a.bin"); Write("b.bin", 2);
        var s = await _k.Start();
        await s.Sort("a.bin", "A"); await s.Sort("b.bin", "A");
        var dest = _k.Dest("A", "b.bin");
        File.Delete(dest); File.WriteAllText(dest, "a stranger");
        s.Undo(); await s.DrainAsync();
        Assert.Equal(UndoBlock.Foreign, Assert.Single(_k.Blocked).Reason);
        Assert.Equal("a stranger", File.ReadAllText(dest));
        s.Undo(); await s.DrainAsync();
        Assert.True(File.Exists(a));
    }

    [Fact]
    public async Task Undo_after_a_restart_works_and_the_queue_is_not_processed_twice()
    {
        var a = Write("a.bin"); Write("b.bin", 2); Write("c.bin", 3);
        var s = await _k.Start();
        await s.Sort("a.bin", "A"); s.Skip(s.Item("b.bin").Id); s.CursorItem = s.Item("c.bin").Id;
        var id = s.Id; _k.Close(s);

        s = await _k.Open(id);
        Assert.Equal(new TriageCounts(3, 1, 1, 1, 0, 0), s.Counts);
        Assert.Equal(ItemState.Moved, s.Item("a.bin").State);
        Assert.Equal(s.Item("c.bin").Id, s.CursorItem);
        Assert.False(s.Sort(s.Item("a.bin").Id, "B"));                  // already sorted
        s.Undo(); await s.DrainAsync();
        Assert.True(File.Exists(a));
        var listed = Assert.Single(_k.Store.ListSessions(), x => x.Id == id);
        Assert.Equal((3, 0, 1, 2), (listed.Total, listed.Moved, listed.Skipped, listed.Remaining));
    }

    [Fact]
    public async Task One_session_cannot_be_opened_twice()
    {
        var s = await _k.Start();
        await Assert.ThrowsAsync<InvalidOperationException>(() => _k.Open(s.Id));
    }

    [Fact]
    public async Task Rapid_sorting_of_many_files_moves_each_exactly_once()
    {
        for (int i = 0; i < 200; i++) Write($"f{i:000}.bin", i, 200);
        var s = await _k.Start();
        var items = s.Items;
        for (int i = 0; i < items.Count; i++)
        {
            Assert.True(s.Sort(items[i].Id, i % 2 == 0 ? "A" : "B"));
            Assert.False(s.Sort(items[i].Id, "B"));                        // a repeated press on the same file does nothing
        }
        await s.DrainAsync();
        Assert.Equal(100, Directory.GetFiles(_k.Dest("A")).Length);
        Assert.Equal(100, Directory.GetFiles(_k.Dest("B")).Length);
        Assert.Empty(Directory.GetFiles(_k.Source));
        Assert.Equal(200, s.Counts.Moved);
    }

    [Fact]
    public async Task Closing_with_cancel_leaves_unstarted_files_pending_and_in_place()
    {
        for (int i = 0; i < 50; i++) Write($"f{i:00}.bin", i, 200);
        var s = await _k.Start();
        foreach (var i in s.Items) s.Sort(i.Id, "A");
        var id = s.Id; s.Close(cancel: true);
        s = await _k.Open(id);
        int moved = Directory.Exists(_k.Dest("A")) ? Directory.GetFiles(_k.Dest("A")).Length : 0;
        Assert.Equal(50, moved + Directory.GetFiles(_k.Source).Length);
        Assert.Equal(moved, s.Counts.Moved);
        Assert.Equal(50 - moved, s.Counts.Remaining);
    }
}
