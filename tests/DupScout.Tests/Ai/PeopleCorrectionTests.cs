using DupScout.Core.Ai;
using DupScout.Core.Ai.Faces;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;
using DupScout.Core.Storage;
using DupScout.Tests.Engine;

namespace DupScout.Tests.Ai;

/// <summary>
/// Batch corrections of the People page (5.1.1): one transaction (all of it or nothing), manual corrections survive a regrouping, and an undo puts the touched faces back exactly as they were,
/// including decisions the user made earlier. Synthetic face templates, no models needed.
/// </summary>
public class PeopleCorrectionTests : IDisposable
{
    private readonly TestEnv _e = new();
    public void Dispose() => _e.Dispose();
    static readonly List<string> Roots = new() { @"C:\scale" };

    static float[] Norm(float[] v) { double s = 0; foreach (var x in v) s += (double)x * x; var k = (float)(1 / Math.Sqrt(s)); return v.Select(x => x * k).ToArray(); }
    static float[] Unit(Random r) { var v = new float[FaceBlob.Dim]; for (int i = 0; i < v.Length; i++) v[i] = (float)(r.NextDouble() * 2 - 1); return Norm(v); }
    static float[] Near(float[] c, Random r, double noise) => Norm(c.Select(x => x + (float)((r.NextDouble() * 2 - 1) * noise)).ToArray());
    static FaceRecord Face(float[] emb) => new(.95f, .4f, .4f, .2f, .2f, new float[] { .45f, .47f, .55f, .47f, .5f, .5f, .46f, .55f, .54f, .55f }, 80, 120, emb);

    /// <summary>People photos of <paramref name="perPerson"/> faces each for three planted people, one face per photo, written straight into the store.</summary>
    (PeopleService Svc, List<PersonItem> People) Library(int perPerson = 12, bool signatures = false)
    {
        var r = new Random(21); var centres = Enumerable.Range(0, 3).Select(_ => Unit(r)).ToArray();
        var batch = new List<FileRecord>();
        for (int i = 0; i < 3 * perPerson; i++) batch.Add(new FileRecord { Path = $@"C:\scale\{i / 10:00}\IMG_{i:0000}.jpg", Size = 1000 + i, Extension = ".jpg", Category = FileCategory.Image, ModifiedUtc = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc), CreatedUtc = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc) });
        _e.Store.UpsertFiles(batch, 0, touchScan: false);
        if (signatures) { for (int i = 0; i < batch.Count; i++) batch[i].QuickHash = $"h{i:0000}"; _e.Store.SaveHashes(batch); }      // the content signature a decision follows its photo by
        _e.Store.PutFeatures(batch.Select((f, i) => (f.Id, AiKinds.People, 1, f.Size, f.ModifiedUtc.Ticks, (string?)"q", FaceBlob.Write(new[] { Face(Near(centres[i % 3], new Random(i), .05)) }), (FileMeta?)null)).ToList());
        var svc = new PeopleService(_e.Store, NullLog.Instance); svc.Rebuild(Roots);
        var people = svc.People(Roots).ToList(); Assert.Equal(3, people.Count);
        return (svc, people);
    }

    /// <summary>Everything a correction can change, in a comparable form (links with confidence and signature, rejections, people rows).</summary>
    (List<FaceLink> Links, List<FaceReject> Rejects, List<(long, string?, bool)> People) State() =>
        (_e.Store.LoadFaceLinks().OrderBy(l => l.Path, StringComparer.OrdinalIgnoreCase).ThenBy(l => l.Index).ToList(),
         _e.Store.LoadFaceRejects().OrderBy(r => r.Path, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Index).ThenBy(r => r.PersonId).ToList(),
         _e.Store.ListPeopleRows().Select(p => (p.Id, p.Name, p.Hidden)).ToList());

    static void AssertSame((List<FaceLink> Links, List<FaceReject> Rejects, List<(long, string?, bool)> People) a, (List<FaceLink> Links, List<FaceReject> Rejects, List<(long, string?, bool)> People) b)
    {
        Assert.Equal(a.Links, b.Links); Assert.Equal(a.Rejects, b.Rejects); Assert.Equal(a.People, b.People);
    }

    // ---------------- all or nothing ----------------

    [Fact]
    public void A_batch_that_names_a_person_who_is_gone_changes_nothing()
    {
        var (svc, ppl) = Library(); var faces = svc.FacesOf(Roots, ppl[0].Id).Take(4).ToList(); var before = State();
        var ex = Assert.Throws<InvalidOperationException>(() => svc.AssignMany(faces, 99999));
        Assert.Contains("no longer exists", ex.Message);
        AssertSame(before, State());
        var mixed = new List<(FaceItem, long)> { (faces[0], ppl[1].Id), (faces[1], 99999) };       // the first is valid: it must not survive the second
        Assert.Throws<InvalidOperationException>(() => svc.AssignEach(mixed));
        AssertSame(before, State());
        Assert.Throws<InvalidOperationException>(() => svc.MoveMany(Roots, faces, ppl[0].Id, 99999));
        AssertSame(before, State());                                                                   // not even the rejections or the pins of the rest of the group
    }

    [Fact]
    public void A_database_error_in_the_middle_of_a_batch_rolls_everything_back()
    {
        var (svc, ppl) = Library(); var faces = svc.FacesOf(Roots, ppl[0].Id).Take(6).ToList();
        var poison = faces[4];
        using (var c = _e.Db.Open())
        {
            using var t = c.CreateCommand();                                                           // the fifth row of the batch cannot be written
            t.CommandText = $"CREATE TRIGGER poison BEFORE INSERT ON face_links WHEN NEW.path = '{poison.Path.Replace("'", "''")}' AND NEW.source IN (1, 2) BEGIN SELECT RAISE(ABORT, 'disk said no'); END";
            t.ExecuteNonQuery();
        }
        var before = State();
        var ex = Assert.ThrowsAny<Exception>(() => svc.AssignMany(faces, ppl[1].Id));
        Assert.Contains("disk said no", ex.Message);
        AssertSame(before, State());                                                                   // the four rows written before the failure are gone again
        Assert.ThrowsAny<Exception>(() => svc.MoveMany(Roots, faces, ppl[0].Id, ppl[1].Id));
        AssertSame(before, State());                                                                   // moving: no rejections, no pins, no cleared links either
        Assert.ThrowsAny<Exception>(() => svc.ExcludeMany(faces));
        AssertSame(before, State());
        // and the service still works afterwards (the failed batch left no lock or half-open transaction behind)
        using (var c = _e.Db.Open()) { using var t = c.CreateCommand(); t.CommandText = "DROP TRIGGER poison"; t.ExecuteNonQuery(); }
        svc.AssignMany(faces, ppl[1].Id);
        Assert.All(svc.FacesOf(Roots, ppl[1].Id).Where(f => faces.Any(x => x.Path == f.Path)), f => Assert.Equal(LinkSource.User, f.Source));
    }

    [Fact]
    public void Move_makes_the_same_decisions_as_removing_and_then_assigning_but_in_one_step()
    {
        var (svc, ppl) = Library(); var faces = svc.FacesOf(Roots, ppl[0].Id).Take(5).ToList();
        var before = State();
        svc.RemoveMany(Roots, faces, ppl[0].Id); svc.AssignMany(faces, ppl[1].Id);                     // the two steps the page used to take
        var twoSteps = State();
        using (var c = _e.Db.Open()) { using var t = c.CreateCommand(); t.CommandText = "DELETE FROM face_links; DELETE FROM face_rejects;"; t.ExecuteNonQuery(); }
        foreach (var l in before.Links) _e.Store.SetUserLink(l.Path, l.Index, l.Cx, l.Cy, l.PersonId, l.Source, l.Sig);       // back to the starting rows (confidence of automatic rows is not part of this comparison)
        foreach (var r in before.Rejects) _e.Store.AddFaceReject(r.Path, r.Index, r.Cx, r.Cy, r.PersonId, r.Sig);
        var again = new PeopleService(_e.Store, NullLog.Instance);
        again.MoveMany(Roots, faces, ppl[0].Id, ppl[1].Id);
        var oneStep = State();
        Func<List<FaceLink>, List<(string, int, long?, LinkSource)>> key = l => l.Select(x => (x.Path, x.Index, x.PersonId, x.Source)).ToList();
        Assert.Equal(key(twoSteps.Links), key(oneStep.Links)); Assert.Equal(twoSteps.Rejects, oneStep.Rejects);
        Assert.All(faces, f => Assert.Contains(oneStep.Rejects, r => r.Path == f.Path && r.PersonId == ppl[0].Id));    // they never rejoin the person they left
        Assert.All(faces, f => Assert.Contains(oneStep.Links, l => l.Path == f.Path && l.PersonId == ppl[1].Id && l.Source == LinkSource.User));
        Assert.Throws<ArgumentException>(() => again.MoveMany(Roots, faces, ppl[0].Id, ppl[0].Id));    // "move to the same person" is refused, not turned into something else
    }

    // ---------------- corrections survive ----------------

    [Fact]
    public void Corrections_made_in_a_batch_survive_a_regrouping()
    {
        var (svc, ppl) = Library(); var a = svc.FacesOf(Roots, ppl[0].Id).ToList();
        var moved = a.Take(3).ToList(); var hidden = a.Skip(3).Take(2).ToList(); var confirmed = a.Skip(5).Take(2).ToList();
        svc.MoveMany(Roots, moved, ppl[0].Id, ppl[1].Id); svc.ExcludeMany(hidden); svc.AssignMany(confirmed, ppl[0].Id);
        var before = State();
        svc.Rebuild(Roots); svc.Rebuild(Roots);                                                        // twice: stable
        var members1 = svc.FacesOf(Roots, ppl[1].Id).Select(f => f.Path).ToHashSet();
        Assert.All(moved, f => Assert.Contains(f.Path, members1));                                    // moved faces stay with their new person
        Assert.DoesNotContain(svc.FacesOf(Roots, ppl[0].Id), f => moved.Any(m => m.Path == f.Path));  // and never come back
        Assert.All(hidden, f => Assert.Contains(svc.Excluded(Roots), x => x.Path == f.Path));
        Assert.All(confirmed, f => Assert.Contains(svc.FacesOf(Roots, ppl[0].Id), x => x.Path == f.Path && x.Source == LinkSource.User));
        // the decisions themselves are untouched by the regrouping
        Assert.Equal(before.Rejects, State().Rejects);
        Assert.Equal(before.Links.Where(l => l.Source != LinkSource.Auto).Select(l => (l.Path, l.Index, l.PersonId, l.Source)), State().Links.Where(l => l.Source != LinkSource.Auto).Select(l => (l.Path, l.Index, l.PersonId, l.Source)));
    }

    // ---------------- undo ----------------

    [Fact]
    public void Undo_puts_the_faces_back_exactly_including_decisions_made_earlier()
    {
        var (svc, ppl) = Library(); var a = svc.FacesOf(Roots, ppl[0].Id).ToList();
        // earlier manual work on the same faces: some confirmed, one hidden, one already removed from another person (a rejection that must survive)
        svc.AssignMany(a.Take(4).ToList(), ppl[0].Id);
        svc.ExcludeMany(new[] { a[4] });
        svc.RemoveMany(Roots, new[] { a[5] }, ppl[2].Id);
        svc.Rebuild(Roots);
        var current = svc.FacesOf(Roots, ppl[0].Id).ToList();
        var touched = current.Take(6).ToList();                                                         // user-confirmed and automatic faces together

        var s0 = State(); var u1 = svc.RemoveMany(Roots, touched, ppl[0].Id);
        Assert.NotEqual(s0.Rejects.Count, State().Rejects.Count);
        Assert.True(svc.Undo(u1)); AssertSame(s0, State());                                            // every link, signature, confidence and rejection as it was

        var s1 = State(); var u2 = svc.MoveMany(Roots, touched, ppl[0].Id, ppl[1].Id);
        Assert.True(svc.Undo(u2)); AssertSame(s1, State());

        var s2 = State(); var u3 = svc.ExcludeMany(touched);
        Assert.Equal(touched.Count, svc.Excluded(Roots).Count(f => touched.Any(t => t.Path == f.Path)));
        Assert.True(svc.Undo(u3)); AssertSame(s2, State());

        var s3 = State(); var u4 = svc.AssignEach(touched.Select(f => (f, ppl[2].Id)).ToList());
        Assert.True(svc.Undo(u4)); AssertSame(s3, State());

        var s4 = State(); var u5 = svc.RemoveFromTheirPeople(Roots, touched);
        Assert.True(svc.Undo(u5)); AssertSame(s4, State());

        var s5 = State(); var (newId, u6) = svc.SplitUndoable(touched, ppl[0].Id, "Someone");
        Assert.Contains(_e.Store.ListPeopleRows(), p => p.Id == newId && p.Name == "Someone");
        Assert.True(svc.Undo(u6)); AssertSame(s5, State());                                            // the new person is gone with it
        Assert.DoesNotContain(_e.Store.ListPeopleRows(), p => p.Id == newId);

        // and after all of that the page still reads the original state
        Assert.Equal(current.Select(f => (f.Path, f.Source)).OrderBy(x => x.Path), svc.FacesOf(Roots, ppl[0].Id).Select(f => (f.Path, f.Source)).OrderBy(x => x.Path));
    }

    [Fact]
    public void Undo_is_declined_when_the_people_changed_since_and_only_works_once()
    {
        var (svc, ppl) = Library(); var faces = svc.FacesOf(Roots, ppl[0].Id).Take(3).ToList();
        var u = svc.RemoveMany(Roots, faces, ppl[0].Id);
        svc.Rename(Roots, ppl[1].Id, "Anna");                                                          // any other decision since
        var after = State();
        Assert.False(svc.Undo(u)); AssertSame(after, State());                                         // declined, nothing guessed

        var u2 = svc.ExcludeMany(faces);
        svc.Rebuild(Roots);                                                                            // a regrouping since
        var afterRebuild = State(); Assert.False(svc.Undo(u2)); AssertSame(afterRebuild, State());

        var u3 = svc.AssignMany(faces, ppl[1].Id);
        Assert.True(svc.Undo(u3)); Assert.False(svc.Undo(u3));                                         // a second Ctrl+Z finds nothing to do
        var u4 = svc.AssignMany(faces, ppl[1].Id);
        svc.Invalidate();                                                                              // new analysis changed the face data
        Assert.False(svc.Undo(u4));
    }

    [Fact]
    public void Undo_refuses_with_an_error_and_changes_nothing_when_a_person_in_the_old_state_is_gone()
    {
        var (svc, ppl) = Library(); var faces = svc.FacesOf(Roots, ppl[2].Id).Take(3).ToList();
        var u = svc.MoveMany(Roots, faces, ppl[2].Id, ppl[0].Id);
        using (var c = _e.Db.Open()) { using var t = c.CreateCommand(); t.CommandText = $"DELETE FROM people WHERE id={ppl[2].Id}"; t.ExecuteNonQuery(); }      // behind everyone's back, with no generation bump: the person the faces came from is gone
        var after = State();
        var ex = Assert.Throws<InvalidOperationException>(() => svc.Undo(u));
        Assert.Contains("no longer exists", ex.Message);
        AssertSame(after, State());                                                                    // the restore was rolled back as a whole
    }

    [Fact]
    public void A_correction_that_touches_no_face_is_harmless_and_empty_batches_undo_cleanly()
    {
        var (svc, ppl) = Library(); var before = State();
        var u = svc.AssignMany(Array.Empty<FaceItem>(), ppl[0].Id); AssertSame(before, State());
        Assert.True(svc.Undo(u)); AssertSame(before, State());
    }

    [Fact]
    public void Reading_faces_again_drops_only_the_unreadable_data_and_keeps_names_and_corrections()
    {
        var (svc, ppl) = Library(); var a = svc.FacesOf(Roots, ppl[0].Id).ToList();
        svc.Rename(Roots, ppl[0].Id, "Anna"); svc.ExcludeMany(new[] { a[0] }); svc.MoveMany(Roots, a.Skip(1).Take(2).ToList(), ppl[0].Id, ppl[1].Id);
        // two photos whose templates this account cannot read (made under another Windows account): one of them holds a face the user decided about
        var bad = new[] { a[0].Path, a[3].Path };
        foreach (var path in bad) { var f = _e.Store.FindImage(path)!; _e.Store.PutFeatures(new[] { (f.Id, AiKinds.People, 1, 100L, f.ModifiedUtc.Ticks, (string?)"q", new byte[] { 0xF1, 1, 2, 3, 4, 5, 6, 7 }, (FileMeta?)null) }); }
        svc.Invalidate(); Assert.Equal(2, svc.UnreadablePhotos(Roots));
        int templates = _e.Store.FeatureCount(AiKinds.People); var before = State();

        Assert.Equal(2, svc.DiscardUnreadableTemplates(Roots));
        Assert.Equal(templates - 2, _e.Store.FeatureCount(AiKinds.People));                           // exactly the two unreadable templates went, every readable one stayed
        Assert.Equal(0, svc.UnreadablePhotos(Roots));                                                 // the open page's snapshot was forgotten: it no longer reports them
        var after = State();
        Assert.Equal(before.Rejects, after.Rejects); Assert.Equal(before.People, after.People);       // names and rejections untouched
        Assert.Equal(before.Links.Where(l => l.Source != LinkSource.Auto), after.Links.Where(l => l.Source != LinkSource.Auto));   // every decision of the user, including the one on an unreadable photo
        Assert.Equal("Anna", svc.People(Roots).Single(p => p.Id == ppl[0].Id).Name);
        Assert.Equal(0, svc.DiscardUnreadableTemplates(Roots));                                       // nothing readable is ever dropped; a second call is harmless
        svc.Rebuild(Roots); Assert.Equal(before.Links.Where(l => l.Source != LinkSource.Auto).Count(), State().Links.Count(l => l.Source != LinkSource.Auto));
    }

    // ---------------- a decision that sits under an old path ----------------

    const string OldPath = @"C:\scale\00\IMG_0000.jpg", NewPath = @"C:\scale\moved\IMG_0000.jpg";
    void MovePhoto() { using var c = _e.Db.Open(); using var t = c.CreateCommand(); t.CommandText = "UPDATE files SET path=@n WHERE path=@o"; t.Parameters.AddWithValue("@n", NewPath); t.Parameters.AddWithValue("@o", OldPath); Assert.Equal(1, t.ExecuteNonQuery()); }

    [Fact]
    public void Removing_a_face_whose_confirmation_sits_under_the_photos_old_path_really_removes_it()
    {
        var (svc, ppl) = Library(signatures: true);
        var face = svc.FacesOf(Roots, ppl.Select(p => p.Id).First(id => svc.FacesOf(Roots, id).Any(f => f.Path == OldPath))).Single(f => f.Path == OldPath);
        var pid = face.PersonId!.Value;
        svc.AssignMany(new[] { face }, pid);                                                           // confirmed: a user row under the old path
        MovePhoto(); svc.Invalidate();                                                                 // the photo moved; no regrouping yet
        var moved = svc.FacesOf(Roots, pid).Single(f => f.Path == NewPath);                            // the face reads its decision by content signature, so it shows under the new path
        Assert.Equal(LinkSource.User, moved.Source);
        var before = State();

        var undo = svc.RemoveMany(Roots, new[] { moved }, pid);
        Assert.DoesNotContain(svc.FacesOf(Roots, pid), f => f.Path == NewPath);                       // gone at once ...
        Assert.DoesNotContain(_e.Store.LoadFaceLinks(), l => l.Path == OldPath && l.PersonId == pid);  // ... because the old row that still bound the face is gone too
        Assert.Contains(svc.Unsorted(Roots), f => f.Path == NewPath);

        Assert.True(svc.Undo(undo)); AssertSame(before, State());                                      // undo puts the old row back exactly where it was
        Assert.Contains(svc.FacesOf(Roots, pid), f => f.Path == NewPath && f.Source == LinkSource.User);

        svc.RemoveMany(Roots, new[] { moved }, pid); svc.Rebuild(Roots);
        Assert.DoesNotContain(svc.FacesOf(Roots, pid), f => f.Path == NewPath);                       // after a regrouping the face is still out (the rejection is honoured, nothing re-pins it)
        Assert.Contains(svc.Unsorted(Roots), f => f.Path == NewPath);
    }

    [Fact]
    public void Excluding_and_restoring_a_face_whose_decision_sits_under_the_old_path_work_and_undo_exactly()
    {
        var (svc, ppl) = Library(signatures: true);
        var pid = ppl.Select(p => p.Id).First(id => svc.FacesOf(Roots, id).Any(f => f.Path == OldPath));
        var face = svc.FacesOf(Roots, pid).Single(f => f.Path == OldPath);
        svc.ExcludeMany(new[] { face });                                                               // a hidden face: an Excluded row under the old path
        MovePhoto(); svc.Invalidate();
        Assert.Contains(svc.Excluded(Roots), f => f.Path == NewPath);
        var moved = svc.Excluded(Roots).Single(f => f.Path == NewPath); var before = State();

        var undo = svc.Restore(moved);                                                                 // "bring it back": must clear the row that hides it, wherever that sits
        Assert.Empty(svc.Excluded(Roots)); Assert.DoesNotContain(_e.Store.LoadFaceLinks(), l => l.Path == OldPath && l.Source == LinkSource.Excluded);
        Assert.True(svc.Undo(undo)); AssertSame(before, State());
        Assert.Single(svc.Excluded(Roots));
    }

    // ---------------- a rejection that no longer applies ----------------

    [Fact]
    public void A_face_moved_back_to_a_person_it_was_removed_from_is_no_longer_barred_from_them_and_undo_brings_the_bar_back()
    {
        var (svc, ppl) = Library(); var face = svc.FacesOf(Roots, ppl[0].Id)[0];
        svc.MoveMany(Roots, new[] { face }, ppl[0].Id, ppl[1].Id);                                     // removed from person 0: barred from them
        Assert.Contains(_e.Store.LoadFaceRejects(), r => r.Path == face.Path && r.PersonId == ppl[0].Id);
        var inOne = svc.FacesOf(Roots, ppl[1].Id).Single(f => f.Path == face.Path); var before = State();

        var undo = svc.MoveMany(Roots, new[] { inOne }, ppl[1].Id, ppl[0].Id);                         // and moved back
        var rejects = _e.Store.LoadFaceRejects().Where(r => r.Path == face.Path).Select(r => r.PersonId).ToList();
        Assert.DoesNotContain(ppl[0].Id, rejects); Assert.Contains(ppl[1].Id, rejects);              // not barred from person 0 any more; now barred from person 1
        svc.Rebuild(Roots); Assert.Contains(svc.FacesOf(Roots, ppl[0].Id), f => f.Path == face.Path);   // a pinned link and a forbid entry for the same person no longer contradict each other

        svc.MoveMany(Roots, new[] { svc.FacesOf(Roots, ppl[0].Id).Single(f => f.Path == face.Path) }, ppl[0].Id, ppl[1].Id);      // out of person 0 again: barred again
        Assert.Contains(_e.Store.LoadFaceRejects(), r => r.Path == face.Path && r.PersonId == ppl[0].Id);
        var confirmed = svc.AssignMany(new[] { svc.FacesOf(Roots, ppl[1].Id).Single(f => f.Path == face.Path) }, ppl[0].Id);      // a confirmation for person 0 is the same statement: it belongs there
        Assert.DoesNotContain(_e.Store.LoadFaceRejects(), r => r.Path == face.Path && r.PersonId == ppl[0].Id);
        Assert.True(svc.Undo(confirmed)); Assert.Contains(_e.Store.LoadFaceRejects(), r => r.Path == face.Path && r.PersonId == ppl[0].Id);   // undo restores the rejection it deleted
    }

    [Fact]
    public void Undo_restores_a_rejection_that_the_correction_deleted()
    {
        var (svc, ppl) = Library(); var face = svc.FacesOf(Roots, ppl[0].Id)[0];
        svc.MoveMany(Roots, new[] { face }, ppl[0].Id, ppl[1].Id);
        var inOne = svc.FacesOf(Roots, ppl[1].Id).Single(f => f.Path == face.Path); var before = State();
        var undo = svc.MoveMany(Roots, new[] { inOne }, ppl[1].Id, ppl[0].Id);
        Assert.NotEqual(before.Rejects, State().Rejects);
        Assert.True(svc.Undo(undo)); AssertSame(before, State());
    }

    // ---------------- undo across windows and during analysis ----------------

    [Fact]
    public void Another_windows_later_decision_makes_an_undo_decline_because_the_counter_lives_in_the_database()
    {
        var (svc, ppl) = Library(); var faces = svc.FacesOf(Roots, ppl[0].Id).Take(3).ToList();
        var second = new PeopleService(_e.Store, NullLog.Instance);                                    // a second window of the same program (its own service, same database)
        long g0 = _e.Store.DecisionsGeneration();
        var undo = svc.RemoveMany(Roots, faces, ppl[0].Id);
        Assert.True(_e.Store.DecisionsGeneration() > g0);
        second.AssignMany(second.FacesOf(Roots, ppl[1].Id).Take(1).ToList(), ppl[1].Id);               // the other window decides about something else
        var after = State();
        Assert.False(svc.Undo(undo)); AssertSame(after, State());                                      // this window's process-local counter never saw it; the database did

        var undo2 = svc.ExcludeMany(faces);
        Assert.True(svc.Undo(undo2));                                                                  // undisturbed, undo works as before
    }

    [Fact]
    public void Newly_analysed_face_data_makes_an_undo_decline_even_before_the_run_ends()
    {
        var (svc, ppl) = Library(); var faces = svc.FacesOf(Roots, ppl[0].Id).Take(3).ToList();
        var undo = svc.RemoveMany(Roots, faces, ppl[0].Id); long g = _e.Store.DecisionsGeneration();
        var f = _e.Store.FindImage(faces[0].Path)!;                                                    // the analysis rewrites one photo's face data (a batch of a running analysis; Invalidate() comes only at its end)
        _e.Store.PutFeatures(new[] { (f.Id, AiKinds.People, 1, 100L, f.ModifiedUtc.Ticks, (string?)"q", FaceBlob.Write(new[] { Face(Unit(new Random(3))) }), (FileMeta?)null) });
        Assert.True(_e.Store.DecisionsGeneration() > g);
        var after = State(); Assert.False(svc.Undo(undo)); AssertSame(after, State());
        // a batch of other kinds (objects, quality...) does not matter to people and does not spoil an undo
        var undo2 = svc.ExcludeMany(faces); long g2 = _e.Store.DecisionsGeneration();
        _e.Store.PutFeatures(new[] { (f.Id, AiKinds.Quality, 1, 100L, f.ModifiedUtc.Ticks, (string?)"q", new byte[] { 1, 2, 3 }, (FileMeta?)null) });
        Assert.Equal(g2, _e.Store.DecisionsGeneration()); Assert.True(svc.Undo(undo2));
    }
}
