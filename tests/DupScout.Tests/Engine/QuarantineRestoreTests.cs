using DupScout.Core.Models;
using DupScout.Core.Quarantine;
using DupScout.Core.Scanning;

namespace DupScout.Tests.Engine;

/// <summary>Restoring from the review folder: name conflicts, a vanished original folder or drive, a chosen alternative folder, files removed in Explorer.</summary>
public class QuarantineRestoreTests
{
    private static OpResult Move(TestEnv e, params string[] paths) =>
        e.Quarantine.Execute(e.Quarantine.Plan("t", paths.Select(p => (p, GroupKind.Exact))));

    [Fact]
    public void Preview_flags_name_taken_and_gives_each_file_its_own_target()
    {
        using var e = new TestEnv();
        var a = e.Write("x/a.txt", TestEnv.Bytes(1, 300)); var b = e.Write("x/b.txt", TestEnv.Bytes(2, 300));
        var res = Move(e, a, b);
        File.WriteAllText(a, "new owner of the name");
        var items = e.Quarantine.GetItems(res.OpId);
        var prev = e.Quarantine.PreviewRestore(items);
        var ta = prev.Single(p => p.Item.OriginalPath == Path.GetFullPath(a)); var tb = prev.Single(p => p.Item.OriginalPath == Path.GetFullPath(b));
        Assert.Equal(RestoreIssue.NameTaken, ta.Issue);
        Assert.EndsWith("a (restored 1).txt", ta.Target);
        Assert.Equal(RestoreIssue.None, tb.Issue);
        Assert.All(prev, p => Assert.True(p.CanRestore));
        Assert.Contains("nothing is overwritten", ta.Note);
    }

    [Fact]
    public void Two_files_with_the_same_name_restored_together_do_not_collide()
    {
        using var e = new TestEnv();
        var a = e.Write("p/same.txt", TestEnv.Bytes(1, 300)); var b = e.Write("p/same2.txt", TestEnv.Bytes(2, 300));
        var res = Move(e, a, b);
        var items = e.Quarantine.GetItems(res.OpId);
        var folder = Path.Combine(e.Root, "chosen");
        var prev = e.Quarantine.PreviewRestore(items, folder);
        Assert.Equal(2, prev.Select(p => p.Target).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(prev, p => Assert.Equal(RestoreIssue.FolderWillBeCreated, p.Issue));
    }

    [Fact]
    public void Missing_original_folder_is_recreated_on_restore()
    {
        using var e = new TestEnv();
        var a = e.Write("gone/sub/a.txt", TestEnv.Bytes(1, 300));
        var res = Move(e, a);
        Directory.Delete(Path.Combine(e.Files, "gone"), true);                 // test cleanup of our own temp folder
        var prev = Assert.Single(e.Quarantine.PreviewRestore(e.Quarantine.GetItems(res.OpId)));
        Assert.Equal(RestoreIssue.FolderWillBeCreated, prev.Issue);
        Assert.Equal(1, e.Quarantine.Restore(res.OpId).Succeeded);
        Assert.True(File.Exists(a));
    }

    [Fact]
    public void Restore_into_a_chosen_folder_keeps_the_file_name_and_verifies_it()
    {
        using var e = new TestEnv();
        var data = TestEnv.Bytes(3, 4000);
        var a = e.Write("orig/photo.jpg", data);
        var hash = Hasher.Sha256Simple(a);
        var res = Move(e, a);
        var target = Path.Combine(e.Root, "elsewhere");
        var r = e.Quarantine.Restore(res.OpId, null, default, target);
        Assert.Equal(1, r.Succeeded);
        var restored = Path.Combine(target, "photo.jpg");
        Assert.True(File.Exists(restored));
        Assert.Equal(hash, Hasher.Sha256Simple(restored));
        Assert.False(File.Exists(a));                                          // went to the chosen folder, not the original
        Assert.Equal(restored, Assert.Single(r.Files).ReviewPath);
        Assert.Equal(restored, e.Quarantine.GetItems(res.OpId).Single().RestoredPath);
    }

    [Fact]
    public void Restore_into_a_chosen_folder_never_overwrites_an_existing_file()
    {
        using var e = new TestEnv();
        var a = e.Write("orig/photo.jpg", TestEnv.Bytes(4, 500));
        var res = Move(e, a);
        var target = Path.Combine(e.Root, "elsewhere"); Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "photo.jpg"), "keep me");
        Assert.Equal(1, e.Quarantine.Restore(res.OpId, null, default, target).Succeeded);
        Assert.Equal("keep me", File.ReadAllText(Path.Combine(target, "photo.jpg")));
        Assert.True(File.Exists(Path.Combine(target, "photo (restored 1).jpg")));
    }

    [Fact]
    public void Chosen_folder_in_a_protected_location_is_refused()
    {
        using var e = new TestEnv();
        var a = e.Write("orig/photo.jpg", TestEnv.Bytes(5, 500));
        var res = Move(e, a);
        var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var prev = Assert.Single(e.Quarantine.PreviewRestore(e.Quarantine.GetItems(res.OpId), win));
        Assert.Equal(RestoreIssue.Protected, prev.Issue);
        Assert.True(prev.NeedsOtherFolder);
        var r = e.Quarantine.Restore(res.OpId, null, default, win);
        Assert.Equal(0, r.Succeeded); Assert.Equal(1, r.Failed);
        Assert.False(File.Exists(Path.Combine(win, "photo.jpg")));
        Assert.True(File.Exists(Assert.Single(e.Quarantine.GetItems(res.OpId)).QuarantinePath));    // still safe in the review folder
    }

    [Fact]
    public void Disconnected_drive_needs_another_folder_and_a_restore_attempt_leaves_the_file_in_review()
    {
        using var e = new TestEnv();
        char free = "QRSTUVWXYZ".FirstOrDefault(c => !Directory.Exists(c + ":\\"));
        if (free == default) return;
        var a = e.Write("orig/photo.jpg", TestEnv.Bytes(6, 500));
        var res = Move(e, a);
        // pretend the original was on a drive that is now absent
        using (var c = e.Store.OpenRead())
            DupScout.Core.Storage.Database.Exec(c, $"UPDATE quarantine_items SET original_path='{free}:\\\\Photos\\\\photo.jpg'");
        var item = Assert.Single(e.Quarantine.GetItems(res.OpId));
        var prev = Assert.Single(e.Quarantine.PreviewRestore(new[] { item }));
        Assert.Equal(RestoreIssue.DriveMissing, prev.Issue);
        Assert.True(prev.NeedsOtherFolder);
        var r = e.Quarantine.Restore(res.OpId);
        Assert.Equal(1, r.Failed);
        Assert.True(File.Exists(item.QuarantinePath));
        // the offered alternative works
        var alt = Path.Combine(e.Root, "chosen");
        Assert.Equal(1, e.Quarantine.Restore(res.OpId, null, default, alt).Succeeded);
        Assert.True(File.Exists(Path.Combine(alt, "photo.jpg")));
    }

    [Fact]
    public void A_file_removed_from_the_review_folder_in_explorer_is_reported_not_crashed()
    {
        using var e = new TestEnv();
        var a = e.Write("orig/a.txt", TestEnv.Bytes(7, 500)); var b = e.Write("orig/b.txt", TestEnv.Bytes(8, 500));
        var res = Move(e, a, b);
        var items = e.Quarantine.GetItems(res.OpId);
        File.Delete(items[0].QuarantinePath);                                  // the user cleans the review folder by hand (test cleanup of our temp file)
        var prev = e.Quarantine.PreviewRestore(items);
        Assert.Equal(RestoreIssue.SourceMissing, prev[0].Issue);
        Assert.False(prev[0].CanRestore);
        Assert.Equal(RestoreIssue.None, prev[1].Issue);
        var r = e.Quarantine.Restore(res.OpId);
        Assert.Equal(1, r.Succeeded); Assert.Equal(1, r.Failed);
        Assert.Contains("no longer in the review folder", r.Files.First(o => o.Kind == OutcomeKind.Failed).Headline);
        Assert.True(File.Exists(b));
    }

    [Fact]
    public void Restoring_a_subset_leaves_the_other_files_in_review()
    {
        using var e = new TestEnv();
        var a = e.Write("o/a.txt", TestEnv.Bytes(9, 500)); var b = e.Write("o/b.txt", TestEnv.Bytes(10, 500));
        var res = Move(e, a, b);
        var items = e.Quarantine.GetItems(res.OpId);
        Assert.Equal(1, e.Quarantine.Restore(res.OpId, new[] { items[0].Id }).Succeeded);
        var after = e.Quarantine.GetItems(res.OpId);
        Assert.Equal("Restored", after[0].State); Assert.Equal("Moved", after[1].State);
        Assert.True(File.Exists(after[1].QuarantinePath));
        Assert.Equal(1, e.Quarantine.ListOps().First(o => o.Id == res.OpId).Restorable);
    }
}
