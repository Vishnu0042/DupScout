using System.Windows.Media;
using System.Windows.Media.Imaging;
using DupScout.Core.Ai;
using DupScout.Core.Ai.Faces;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;
using DupScout.Core.Storage;
using DupScout.Tests.Engine;

namespace DupScout.Tests.Ai;

/// <summary>Face templates, orientation, grouping rules and the user's corrections. Pure logic with synthetic templates; the model-backed tests at the end skip themselves without the models or the LFW sample.</summary>
public class FaceRecognitionTests : IDisposable
{
    private readonly TestEnv _e = new();
    public void Dispose() => _e.Dispose();

    // ---------- helpers ----------
    static float[] Unit(Random r) { var v = new float[FaceBlob.Dim]; for (int i = 0; i < v.Length; i++) v[i] = (float)(r.NextDouble() * 2 - 1); return Norm(v); }
    static float[] Norm(float[] v) { double s = 0; foreach (var x in v) s += (double)x * x; var k = (float)(1 / Math.Sqrt(s)); return v.Select(x => x * k).ToArray(); }
    static float[] Near(float[] c, Random r, double noise) => Norm(c.Select(x => x + (float)((r.NextDouble() * 2 - 1) * noise)).ToArray());
    static FaceRecord Face(float[]? emb, float cx = .5f, float cy = .5f, float size = 90, float score = .95f, float sharp = 80)
        => new(score, cx - .1f, cy - .1f, .2f, .2f, new float[] { cx - .05f, cy - .03f, cx + .05f, cy - .03f, cx, cy, cx - .04f, cy + .05f, cx + .04f, cy + .05f }, size, sharp, emb);

    FileRecord AddPhoto(string path, params FaceRecord[] faces) => AddPhotoQ(path, null, faces);
    FileRecord AddPhotoQ(string path, string? quick, params FaceRecord[] faces)
    {
        var f = new FileRecord { QuickHash = quick, Path = path, Size = 100, Extension = ".jpg", Category = FileCategory.Image, ModifiedUtc = DateTime.UtcNow, CreatedUtc = DateTime.UtcNow };
        _e.Store.UpsertFiles(new[] { f }, 0, touchScan: false);
        if (quick != null) { f.QuickHash = quick; _e.Store.SaveHashes(new[] { f }); }
        _e.Store.PutFeatures(new[] { (f.Id, AiKinds.People, 1, 100L, f.ModifiedUtc.Ticks, (string?)"q", FaceBlob.Write(faces), (FileMeta?)null) });
        return f;
    }

    // ---------- stored data ----------
    [Fact]
    public void Face_data_round_trips_and_is_encrypted_at_rest()
    {
        var emb = Unit(new Random(1));
        var blob = FaceBlob.Write(new[] { Face(emb), Face(null, .3f, .3f, 20) });
        Assert.Equal(0xF1, blob[0]);
        Assert.False(ContainsSequence(blob, BitConverter.GetBytes(emb[0]).Concat(BitConverter.GetBytes(emb[1])).ToArray()), "template bytes must not appear in the stored blob");
        var back = FaceBlob.Read(blob)!; Assert.Equal(2, back.Count);
        Assert.Equal(emb, back[0].Embedding); Assert.Null(back[1].Embedding); Assert.Equal(90, back[0].SizePx);
        var damaged = (byte[])blob.Clone(); damaged[damaged.Length / 2] ^= 0xFF;
        Assert.Null(FaceBlob.Read(damaged));                                   // damaged or foreign data is "not analysed", never guessed
        Assert.Null(FaceBlob.Read(Array.Empty<byte>()));
    }
    static bool ContainsSequence(byte[] hay, byte[] needle) { for (int i = 0; i + needle.Length <= hay.Length; i++) { int k = 0; while (k < needle.Length && hay[i + k] == needle[k]) k++; if (k == needle.Length) return true; } return false; }

    [Fact]
    public void Quality_grades_separate_usable_weak_and_templateless_faces()
    {
        var e = Unit(new Random(2));
        Assert.Equal(FaceGrade.Good, FaceQuality.Grade(Face(e)));
        Assert.Equal(FaceGrade.Weak, FaceQuality.Grade(Face(e, size: 30)));
        Assert.Equal(FaceGrade.Weak, FaceQuality.Grade(Face(e, sharp: 5)));
        Assert.Equal(FaceGrade.Weak, FaceQuality.Grade(Face(e, score: .75f)));
        Assert.Equal(FaceGrade.Unusable, FaceQuality.Grade(Face(null)));
        var profile = new FaceRecord(.95f, .4f, .4f, .2f, .2f, new float[] { .45f, .5f, .55f, .5f, .56f, .55f, .46f, .6f, .54f, .6f }, 90, 80, e);   // nose far from the eye midpoint
        Assert.True(profile.Turn > FaceQuality.GoodTurn); Assert.Equal(FaceGrade.Weak, FaceQuality.Grade(profile));
    }

    // ---------- EXIF orientation ----------
    [Theory]
    [InlineData(1), InlineData(2), InlineData(3), InlineData(4), InlineData(5), InlineData(6), InlineData(7), InlineData(8)]
    public void Orientation_turns_pixels_the_way_the_exif_standard_says(int o)
    {
        int w = 3, h = 2; var src = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++) src[i * 4] = (byte)(i + 1);
        var (dst, dw, dh) = ExifOrient.Apply(src, w, h, o);
        bool swap = o >= 5; Assert.Equal(swap ? h : w, dw); Assert.Equal(swap ? w : h, dh);
        for (int dy = 0; dy < dh; dy++) for (int dx = 0; dx < dw; dx++)
        {
            (int sx, int sy) = o switch { 1 => (dx, dy), 2 => (w - 1 - dx, dy), 3 => (w - 1 - dx, h - 1 - dy), 4 => (dx, h - 1 - dy), 5 => (dy, dx), 6 => (dy, h - 1 - dx), 7 => (w - 1 - dy, h - 1 - dx), _ => (w - 1 - dy, dx) };
            Assert.Equal(src[(sy * w + sx) * 4], dst[(dy * dw + dx) * 4]);
        }
    }

    internal static void WriteJpeg(string path, byte[] bgra, int w, int h, int? orientation)
    {
        var src = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, bgra, w * 4);
        var enc = new JpegBitmapEncoder { QualityLevel = 95 };
        BitmapMetadata? md = null;
        if (orientation != null) { md = new BitmapMetadata("jpg"); md.SetQuery("/app1/ifd/{ushort=274}", (ushort)orientation.Value); }
        enc.Frames.Add(BitmapFrame.Create(src, null, md, null));
        using var fs = File.Create(path); enc.Save(fs);
    }

    [Fact]
    public void Orientation_tag_is_read_from_a_jpeg_and_missing_or_broken_files_count_as_upright()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dupscout-exif-" + Guid.NewGuid().ToString("N")[..8]); Directory.CreateDirectory(dir);
        try
        {
            var px = new byte[16 * 16 * 4]; Array.Fill(px, (byte)120);
            foreach (var o in new[] { 3, 6, 8 }) { var p = Path.Combine(dir, $"o{o}.jpg"); WriteJpeg(p, px, 16, 16, o); Assert.Equal(o, ExifOrient.Read(p)); }
            var plain = Path.Combine(dir, "plain.jpg"); WriteJpeg(plain, px, 16, 16, null); Assert.Equal(1, ExifOrient.Read(plain));
            var junk = Path.Combine(dir, "junk.jpg"); File.WriteAllText(junk, "not a jpeg"); Assert.Equal(1, ExifOrient.Read(junk));
            Assert.Equal(1, ExifOrient.Read(Path.Combine(dir, "missing.jpg")));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    // ---------- clustering rules ----------
    static (List<FaceNode> Nodes, List<int> Who) Population(int people, int perPerson, double noise, int seed, out float[][] centres)
    {
        var r = new Random(seed); centres = Enumerable.Range(0, people).Select(_ => Unit(r)).ToArray();
        var nodes = new List<FaceNode>(); var who = new List<int>(); long photo = 0;
        for (int p = 0; p < people; p++) for (int k = 0; k < perPerson; k++) { nodes.Add(new FaceNode(photo++, Near(centres[p], r, noise))); who.Add(p); }
        return (nodes, who);
    }

    [Fact]
    public void Clustering_recovers_separate_people_without_mixing_them()
    {
        var (nodes, who) = Population(12, 8, 0.07, 3, out _);
        var o = FaceClustering.Cluster(nodes, new ClusterParams());
        Assert.Equal(12, o.Size.Length);
        foreach (var g in Enumerable.Range(0, nodes.Count).GroupBy(i => o.Label[i])) Assert.Single(g.Select(i => who[i]).Distinct());
    }

    [Fact]
    public void Clustering_is_deterministic()
    {
        var (nodes, _) = Population(10, 6, 0.09, 4, out _);
        var a = FaceClustering.Cluster(nodes, new ClusterParams()); var b = FaceClustering.Cluster(nodes, new ClusterParams());
        Assert.Equal(a.Label, b.Label);
    }

    [Fact]
    public void Two_faces_of_one_photo_never_become_the_same_person_even_if_identical()
    {
        var r = new Random(5); var c = Unit(r);
        var nodes = new List<FaceNode> { new(1, Near(c, r, .02)), new(1, Near(c, r, .02)), new(2, Near(c, r, .02)), new(3, Near(c, r, .02)) };
        var o = FaceClustering.Cluster(nodes, new ClusterParams());
        Assert.NotEqual(o.Label[0], o.Label[1]);                              // same photo: different people
    }

    [Fact]
    public void Locked_groups_never_merge_and_removed_faces_never_join_the_group_they_left()
    {
        var r = new Random(6); var c = Unit(r);
        var nodes = new List<FaceNode>();
        for (int i = 0; i < 5; i++) nodes.Add(new FaceNode(i, Near(c, r, .03)) { Locked = 0 });
        for (int i = 5; i < 10; i++) nodes.Add(new FaceNode(i, Near(c, r, .03)) { Locked = 1 });      // the same look, but the user says two people
        var free = new FaceNode(20, Near(c, r, .03)) { Forbid = new HashSet<int> { 0 } };
        nodes.Add(free);
        var o = FaceClustering.Cluster(nodes, new ClusterParams());
        Assert.NotEqual(o.Label[0], o.Label[5]);                              // two locked people stay two
        Assert.Equal(o.Label[0], o.Label[4]); Assert.Equal(o.Label[5], o.Label[9]);
        Assert.Equal(o.Label[5], o.Label[10]);                                // barred from group 0, so it can only join group 1
        Assert.Equal(new[] { 0, 1 }, o.LockedOfLabel.Where(x => x >= 0).OrderBy(x => x).ToArray());
    }

    [Fact]
    public void Small_groups_need_stronger_evidence_and_weak_faces_are_attached_only_when_clearly_best()
    {
        var r = new Random(7); var a = Unit(r); var b = Near(a, r, .9);          // moderately similar singles
        double sim = FaceClustering.Dot(a, b);
        var o = FaceClustering.Cluster(new List<FaceNode> { new(1, a), new(2, b) }, new ClusterParams { Link = 0.36, SmallPenalty = 0.14 });
        Assert.Equal(sim >= 0.5 ? 1 : 2, o.Size.Length);                           // below link + penalty: two lone faces stay apart
        var (nodes, who) = Population(3, 6, 0.06, 8, out var centres);
        var oc = FaceClustering.Cluster(nodes, new ClusterParams()); var cents = FaceClustering.Centroids(nodes, oc);
        var lab0 = oc.Label[0];
        Assert.Equal(lab0, FaceClustering.Attach(new FaceNode(99, Near(centres[0], r, .05)), cents, oc.Size, oc.LockedOfLabel, _ => false, new ClusterParams()));
        Assert.Equal(-1, FaceClustering.Attach(new FaceNode(99, Unit(r)), cents, oc.Size, oc.LockedOfLabel, _ => false, new ClusterParams()));     // a stranger is left unsorted
        Assert.Equal(-1, FaceClustering.Attach(new FaceNode(99, Near(centres[0], r, .05)), cents, oc.Size, oc.LockedOfLabel, g => g == lab0, new ClusterParams()));   // that group already shows a face from this photo
    }

    [Fact]
    public void Clustering_thousands_of_faces_is_fast_and_stays_pure()
    {
        var (nodes, who) = Population(250, 24, 0.08, 9, out _);   // 6,000 faces
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var o = FaceClustering.Cluster(nodes, new ClusterParams());
        sw.Stop();
        Assert.True(sw.Elapsed.TotalSeconds < 30, $"took {sw.Elapsed.TotalSeconds:0.0}s");
        int wrong = 0; foreach (var g in Enumerable.Range(0, nodes.Count).GroupBy(i => o.Label[i])) wrong += g.Select(i => who[i]).Distinct().Count() - 1;
        Assert.Equal(0, wrong);
        Assert.InRange(o.Size.Length, 250, 280);
    }

    // ---------- people service: grouping and corrections ----------
    PeopleService Service() => new(_e.Store, NullLog.Instance);

    (List<string> Roots, float[][] Centres) Library(int people = 4, int photosEach = 6, int seed = 11)
    {
        var r = new Random(seed); var centres = Enumerable.Range(0, people).Select(_ => Unit(r)).ToArray();
        for (int p = 0; p < people; p++) for (int k = 0; k < photosEach; k++) AddPhoto($@"C:\lib\p{p}_{k}.jpg", Face(Near(centres[p], r, .06)));
        return (new List<string> { @"C:\lib" }, centres);
    }

    [Fact]
    public void Rebuild_groups_faces_into_people_and_repeating_it_changes_nothing()
    {
        var (roots, _) = Library(); var svc = Service();
        var s1 = svc.Rebuild(roots); var ids1 = svc.People(roots).Select(p => p.Id).OrderBy(x => x).ToList();
        Assert.Equal(4, s1.People); Assert.Equal(24, s1.WithTemplate); Assert.Equal(0, s1.Unsorted);
        Assert.All(svc.People(roots), p => { Assert.Equal(6, p.Faces); Assert.Equal(6, p.Photos); Assert.Null(p.Name); });
        svc.Rebuild(roots);
        Assert.Equal(ids1, svc.People(roots).Select(p => p.Id).OrderBy(x => x).ToList());       // same groups keep the same ids
    }

    [Fact]
    public void Grouping_twice_at_the_same_time_cannot_lose_the_people()
    {
        var (roots, _) = Library(6, 8); var svc = Service();
        Parallel.For(0, 6, _ => svc.Rebuild(roots));
        Assert.Equal(6, svc.People(roots).Count);                        // a race between two groupings once deleted every person row
        Assert.Equal(48, svc.People(roots).Sum(p => p.Faces));
    }

    [Fact]
    public void Links_that_lost_their_person_row_are_healed_by_the_next_grouping()
    {
        var (roots, _) = Library(); var svc = Service(); svc.Rebuild(roots);
        using (var c = _e.Db.Open()) { Database_Exec(c, "DELETE FROM people"); }
        Assert.Empty(svc.People(roots)); svc.Rebuild(roots);
        Assert.Equal(4, svc.People(roots).Count);
    }
    static void Database_Exec(Microsoft.Data.Sqlite.SqliteConnection c, string sql) { using var cmd = c.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }

    [Fact]
    public void Byte_identical_copies_of_a_photo_count_as_one_photo_so_a_stranger_in_both_is_not_a_person()
    {
        var (roots, _) = Library(); var svc = Service(); var stranger = Unit(new Random(4321));
        AddPhotoQ(@"C:\lib\holiday.jpg", "same", Face(stranger)); AddPhotoQ(@"C:\lib\holiday - copy.jpg", "same", Face(stranger));
        Assert.All(_e.Store.ListImages(roots).Where(f => f.Path.Contains("holiday")), f => Assert.Equal("same", f.QuickHash));
        svc.Rebuild(roots);
        Assert.Equal(4, svc.People(roots).Count);                       // not 5: two copies of one photo are one photo
        Assert.Equal(2, svc.Unsorted(roots).Count(f => f.Path.Contains("holiday")));
        // a stranger in two DIFFERENT photos is still found as a person
        var r = new Random(5); var s2 = Unit(new Random(777)); AddPhotoQ(@"C:\lib\a.jpg", "q1", Face(Near(s2, r, .05))); AddPhotoQ(@"C:\lib\b.jpg", "q2", Face(Near(s2, r, .05)));
        svc.Rebuild(roots); Assert.Equal(5, svc.People(roots).Count);
    }

    [Fact]
    public void A_rejection_follows_its_face_when_faces_are_renumbered()
    {
        var r = new Random(31); var c1 = Unit(r); var c2 = Unit(r); var svc = Service();
        for (int i = 0; i < 5; i++) AddPhoto($@"C:\lib\a{i}.jpg", Face(Near(c1, r, .05), .3f, .5f), Face(Near(c2, r, .05), .7f, .5f));
        var roots = new List<string> { @"C:\lib" }; svc.Rebuild(roots);
        var p = svc.People(roots).Single(x => svc.FacesOf(roots, x.Id).All(f => f.Box.X < .5f)); var face = svc.FacesOf(roots, p.Id).First(f => f.Path.EndsWith("a0.jpg"));
        svc.Remove(roots, face, p.Id);
        for (int i = 0; i < 5; i++) { var f = _e.Store.FindImage($@"C:\lib\a{i}.jpg")!; var faces = FaceBlob.Read(_e.Store.LoadFeatureData(AiKinds.People, new HashSet<long> { f.Id })[f.Id])!; faces.Reverse();
            _e.Store.PutFeatures(new[] { (f.Id, AiKinds.People, 1, 100L, f.ModifiedUtc.Ticks, (string?)"q", FaceBlob.Write(faces), (FileMeta?)null) }); }
        svc.Invalidate(); svc.Rebuild(roots);
        Assert.DoesNotContain(svc.FacesOf(roots, p.Id), f => f.Path.EndsWith("a0.jpg"));     // the rejection sat on the left face, whatever its number is now
        Assert.Equal(4, svc.FacesOf(roots, p.Id).Count);
    }

    [Fact]
    public void Swapped_face_numbers_do_not_overwrite_an_exclusion()
    {
        var r = new Random(32); var c1 = Unit(r); var c2 = Unit(r); var svc = Service();
        for (int i = 0; i < 4; i++) AddPhoto($@"C:\lib\b{i}.jpg", Face(Near(c1, r, .05), .3f, .5f), Face(Near(c2, r, .05), .7f, .5f));
        var roots = new List<string> { @"C:\lib" }; svc.Rebuild(roots);
        var right = svc.People(roots).Single(x => svc.FacesOf(roots, x.Id).All(f => f.Box.X > .5f)); svc.Rename(roots, right.Id, "Right");
        var left = svc.FacesOf(roots, svc.People(roots).Single(x => x.Name == null).Id).First(); svc.Exclude(left);
        for (int i = 0; i < 4; i++) { var f = _e.Store.FindImage($@"C:\lib\b{i}.jpg")!; var faces = FaceBlob.Read(_e.Store.LoadFeatureData(AiKinds.People, new HashSet<long> { f.Id })[f.Id])!; faces.Reverse();
            _e.Store.PutFeatures(new[] { (f.Id, AiKinds.People, 1, 100L, f.ModifiedUtc.Ticks, (string?)"q", FaceBlob.Write(faces), (FileMeta?)null) }); }
        svc.Invalidate(); svc.Rebuild(roots);
        Assert.Contains(svc.Excluded(roots), f => f.Path == left.Path && f.Box.X < .5f);      // still the same left face
        Assert.Equal(4, svc.People(roots).Single(x => x.Name == "Right").Faces);
    }

    [Fact]
    public void A_correction_made_while_grouping_runs_is_not_undone_by_it()
    {
        var (roots, _) = Library(4, 12); var svc = Service(); svc.Rebuild(roots);
        var p = svc.People(roots)[0]; var victims = svc.FacesOf(roots, p.Id).Take(3).ToList();
        for (int round = 0; round < 5; round++)
        {
            var t = Task.Run(() => svc.Rebuild(roots));
            svc.RemoveMany(roots, victims, p.Id); t.Wait();
            svc.Rebuild(roots);
            Assert.DoesNotContain(svc.FacesOf(roots, p.Id), f => victims.Any(v => v.Path == f.Path));
        }
    }

    [Fact]
    public void Erasing_removes_the_rows_and_a_second_erase_is_harmless()
    {
        var (roots, _) = Library(); var svc = Service(); svc.Rebuild(roots); svc.EraseAll(); svc.EraseAll();
        Assert.Empty(svc.People(roots)); Assert.Equal(0, svc.UnreadablePhotos(roots));
    }

    [Fact]
    public void Photos_whose_face_data_cannot_be_read_are_counted_not_guessed()
    {
        var (roots, _) = Library(2, 4); var svc = Service();
        var f = _e.Store.FindImage(@"C:\lib\p0_0.jpg")!; _e.Store.PutFeatures(new[] { (f.Id, AiKinds.People, 1, 100L, f.ModifiedUtc.Ticks, (string?)"q", new byte[] { 0xF1, 1, 2, 3, 4, 5, 6, 7 }, (FileMeta?)null) });
        svc.Invalidate(); svc.Rebuild(roots);
        Assert.Equal(1, svc.UnreadablePhotos(roots));
    }

    [Fact]
    public void Naming_a_person_pins_it_and_survives_a_rebuild_with_new_photos()
    {
        var (roots, centres) = Library(); var svc = Service(); svc.Rebuild(roots);
        var anna = svc.People(roots)[0]; svc.Rename(roots, anna.Id, "Anna");
        AddPhoto(@"C:\lib\new.jpg", Face(Near(centres[0], new Random(99), .06)));   // a seventh photo of someone
        var before = svc.FacesOf(roots, anna.Id).Select(f => f.Path).ToHashSet();
        svc.Rebuild(roots);
        var p = svc.People(roots).Single(x => x.Id == anna.Id);
        Assert.Equal("Anna", p.Name); Assert.True(p.Confirmed);
        Assert.True(before.IsSubsetOf(svc.FacesOf(roots, anna.Id).Select(f => f.Path)));
        // the new photo joins whichever person it resembles; it is never invented as a new "Anna"
        Assert.Equal(4, svc.People(roots).Count);
    }

    [Fact]
    public void A_face_removed_from_a_person_never_rejoins_and_exclude_hides_it_from_everything()
    {
        var (roots, _) = Library(); var svc = Service(); svc.Rebuild(roots);
        var person = svc.People(roots)[0]; var face = svc.FacesOf(roots, person.Id)[0];
        svc.Remove(roots, face, person.Id); svc.Rebuild(roots);
        Assert.DoesNotContain(svc.FacesOf(roots, person.Id), f => f.Path == face.Path);
        Assert.Contains(svc.Unsorted(roots), f => f.Path == face.Path);                              // left unsorted, not forced elsewhere
        var other = svc.FacesOf(roots, person.Id)[0]; svc.Exclude(other); svc.Rebuild(roots);
        Assert.DoesNotContain(svc.FacesOf(roots, person.Id), f => f.Path == other.Path);
        Assert.DoesNotContain(svc.Unsorted(roots), f => f.Path == other.Path);
        Assert.Contains(svc.Excluded(roots), f => f.Path == other.Path);
        svc.Restore(other); svc.Rebuild(roots);
        Assert.Contains(svc.FacesOf(roots, person.Id), f => f.Path == other.Path);                   // excluding is reversible
    }

    [Fact]
    public void Merge_keeps_two_people_together_and_split_makes_a_new_person_that_stays_apart()
    {
        var (roots, _) = Library(); var svc = Service(); svc.Rebuild(roots);
        var ps = svc.People(roots); var a = ps[0]; var b = ps[1];
        svc.Merge(a.Id, b.Id); svc.Rebuild(roots);
        Assert.Equal(3, svc.People(roots).Count); Assert.Equal(12, svc.People(roots).Single(p => p.Id == a.Id).Faces);
        var moving = svc.FacesOf(roots, a.Id).Take(5).ToList();
        var fresh = svc.Split(moving, a.Id); svc.Rebuild(roots);
        Assert.Equal(5, svc.FacesOf(roots, fresh).Count);
        Assert.All(svc.FacesOf(roots, a.Id), f => Assert.DoesNotContain(moving, m => m.Path == f.Path));
    }

    [Fact]
    public void Unknown_strangers_stay_unsorted_and_a_doubtful_match_is_only_a_suggestion()
    {
        var (roots, centres) = Library(); var svc = Service();
        AddPhoto(@"C:\lib\stranger.jpg", Face(Unit(new Random(1234))));
        var r = new Random(77); AddPhoto(@"C:\lib\blurry.jpg", Face(Near(centres[2], r, .06), size: 30, sharp: 4));     // weak but clearly person 2
        svc.Rebuild(roots);
        Assert.Equal(4, svc.People(roots).Count);
        Assert.Contains(svc.Unsorted(roots), f => f.Path.EndsWith("stranger.jpg"));
        Assert.DoesNotContain(svc.Unsorted(roots), f => f.Path.EndsWith("blurry.jpg"));              // attached: the evidence was strong
        Assert.All(svc.People(roots), p => Assert.DoesNotContain(svc.FacesOf(roots, p.Id), f => f.Path.EndsWith("stranger.jpg")));
    }

    [Fact]
    public void Corrections_still_find_their_face_when_a_newer_model_numbers_faces_differently()
    {
        var r = new Random(21); var c1 = Unit(r); var c2 = Unit(r); var svc = Service();
        for (int i = 0; i < 5; i++) AddPhoto($@"C:\lib\a{i}.jpg", Face(Near(c1, r, .05), .3f, .5f), Face(Near(c2, r, .05), .7f, .5f));
        var roots = new List<string> { @"C:\lib" }; svc.Rebuild(roots);
        var left = svc.People(roots).Single(p => svc.FacesOf(roots, p.Id).All(f => f.Box.X < .5f)); svc.Rename(roots, left.Id, "Left");
        // re-analysis returns the two faces in the opposite order
        for (int i = 0; i < 5; i++) { var f = _e.Store.FindImage($@"C:\lib\a{i}.jpg")!; var faces = FaceBlob.Read(_e.Store.LoadFeatureData(AiKinds.People, new HashSet<long> { f.Id })[f.Id])!; faces.Reverse();
            _e.Store.PutFeatures(new[] { (f.Id, AiKinds.People, 1, 100L, f.ModifiedUtc.Ticks, (string?)"q", FaceBlob.Write(faces), (FileMeta?)null) }); }
        svc.Rebuild(roots);
        var still = svc.People(roots).Single(p => p.Name == "Left");
        Assert.Equal(5, still.Faces); Assert.All(svc.FacesOf(roots, still.Id), f => Assert.True(f.Box.X < .5f));
    }

    [Fact]
    public void Erasing_people_data_removes_templates_groups_and_decisions_but_not_albums()
    {
        var (roots, _) = Library(); var svc = Service(); svc.Rebuild(roots); svc.Rename(roots, svc.People(roots)[0].Id, "Anna");
        _e.Store.AddToCollection(_e.Store.CreateCollection("album", "Trip"), new[] { @"C:\lib\p0_0.jpg" });
        svc.EraseAll();
        Assert.Empty(svc.People(roots)); Assert.Empty(_e.Store.LoadFaceLinks()); Assert.Empty(_e.Store.ListPeopleRows());
        Assert.Equal(0, _e.Store.FeatureCount(AiKinds.People)); Assert.Single(_e.Store.ListCollections("album"));
    }

    [Fact]
    public void The_stored_template_is_the_only_biometric_field_and_the_database_schema_has_no_template_column()
    {
        using var c = _e.Db.Open(); var cols = new List<string>();
        foreach (var t in new[] { "people", "face_links", "face_rejects" })
        {
            _e.Store.ListPeopleRows(); using var cmd = c.CreateCommand(); cmd.CommandText = $"PRAGMA table_info({t})";
            using var r = cmd.ExecuteReader(); while (r.Read()) cols.Add(r.GetString(1));
        }
        Assert.NotEmpty(cols); Assert.All(cols, n => Assert.DoesNotMatch("(?i)embed|vector|template|descriptor|biometric", n));
    }

    // ---------- with the real models and the LFW sample ----------
    static string Lfw => Environment.GetEnvironmentVariable("DUPSCOUT_LFW") ?? @"C:\dev\dupscout-v5\faces\lfw";
    static FaceEngine? Engine()
    {
        if (!AiTestData.HasModel("yunet") || !AiTestData.HasModel("sface") || !Directory.Exists(Lfw)) return null;
        return new FaceEngine(Path.Combine(AiTestData.ModelFolder("yunet"), "face_detection_yunet_2023mar.onnx"), Path.Combine(AiTestData.ModelFolder("sface"), "face_recognition_sface_2021dec.onnx"));
    }
    static List<string> Sample(string person, int n) => Directory.GetFiles(Path.Combine(Lfw, person), "*.jpg").OrderBy(f => f, StringComparer.Ordinal).Take(n).ToList();

    [SkippableFact]
    public void Real_models_tell_the_same_person_from_different_people()
    {
        using var eng = Engine(); Skip.If(eng == null, "models or LFW sample not available");
        FaceBlob.Encrypt = true;
        float[] E(string p) => eng!.Analyse(p)!.OrderByDescending(f => f.SizePx).First().Embedding!;
        var a = Sample("Colin_Powell", 4).Select(E).ToList(); var b = Sample("Tony_Blair", 4).Select(E).ToList();
        double same = new[] { FaceClustering.Dot(a[0], a[1]), FaceClustering.Dot(a[1], a[2]), FaceClustering.Dot(b[0], b[1]), FaceClustering.Dot(b[2], b[3]) }.Average();
        double diff = new[] { FaceClustering.Dot(a[0], b[0]), FaceClustering.Dot(a[1], b[1]), FaceClustering.Dot(a[2], b[2]), FaceClustering.Dot(a[3], b[3]) }.Average();
        Assert.True(same > 0.45 && diff < 0.25 && same - diff > 0.3, $"same {same:0.00}, different {diff:0.00}");
    }

    [SkippableFact]
    public void A_sideways_phone_photo_is_turned_upright_before_faces_are_looked_for()
    {
        using var eng = Engine(); Skip.If(eng == null, "models or LFW sample not available");
        var src = Sample("Colin_Powell", 1)[0];
        var dec = DupScout.Core.Ai.Preprocess.LoadShortSide(src, 1200)!.Value;
        var dir = Path.Combine(Path.GetTempPath(), "dupscout-rot-" + Guid.NewGuid().ToString("N")[..8]); Directory.CreateDirectory(dir);
        try
        {
            // store the picture turned 90 degrees anticlockwise, tagged "turn 90 clockwise to view" (EXIF 6): exactly what a phone writes for an upright portrait
            var (turned, tw, th) = ExifOrient.Apply(dec.Bgra, dec.W, dec.H, 8);
            var path = Path.Combine(dir, "portrait.jpg"); WriteJpeg(path, turned, tw, th, 6);
            var plain = Path.Combine(dir, "plain.jpg"); WriteJpeg(plain, dec.Bgra, dec.W, dec.H, null);
            var up = eng!.Analyse(plain)!; var fixedUp = eng.Analyse(path)!;
            Assert.NotEmpty(up); Assert.NotEmpty(fixedUp);
            float sim = FaceClustering.Dot(up.OrderByDescending(f => f.SizePx).First().Embedding!, fixedUp.OrderByDescending(f => f.SizePx).First().Embedding!);
            Assert.True(sim > 0.8f, $"same person after un-rotating, cosine {sim:0.00}");
            // without the tag the sideways picture is found much less reliably: this is the defect that made people detection miss phone photos
            var raw = Path.Combine(dir, "raw.jpg"); WriteJpeg(raw, turned, tw, th, null);
            var sideways = eng.Analyse(raw)!;
            Assert.True(sideways.Count == 0 || sideways.Max(f => f.Score) < fixedUp.Max(f => f.Score) || sideways.Max(f => f.SizePx) < fixedUp.Max(f => f.SizePx) || FaceClustering.Dot(sideways[0].Embedding ?? new float[FaceBlob.Dim], up[0].Embedding!) < sim);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [SkippableFact]
    public void Indexing_a_folder_with_the_face_models_finds_the_people_in_it()
    {
        Skip.IfNot(AiTestData.HasModel("yunet") && AiTestData.HasModel("sface") && Directory.Exists(Lfw), "models or LFW sample not available");
        var dir = Path.Combine(Path.GetTempPath(), "dupscout-ppl-" + Guid.NewGuid().ToString("N")[..8]); var lib = Path.Combine(dir, "lib"); Directory.CreateDirectory(lib);
        try
        {
            var who = new[] { "Colin_Powell", "Tony_Blair", "Donald_Rumsfeld" };
            foreach (var w in who) foreach (var f in Sample(w, 7)) File.Copy(f, Path.Combine(lib, Path.GetFileName(f)));
            var models = AiTestData.InstallInto(Path.Combine(dir, "models"), "yunet", "sface");
            using var svc = new DupScout.Core.AppServices(Path.Combine(dir, "data"));
            foreach (var m in new[] { "yunet", "sface" }) svc.Models.Import(m, AiTestData.ModelFolder(m));
            var sum = svc.Photos.IndexAsync(new[] { lib }, new IndexOptions(false, false, false, true), svc.Settings.LastScan.Performance, null, CancellationToken.None).GetAwaiter().GetResult();
            Assert.Equal(0, sum.Failed);
            var res = svc.Photos.Groups.Rebuild(new[] { lib });
            var people = svc.Photos.Groups.People(new[] { lib });
            Assert.InRange(people.Count, 3, 4);
            foreach (var p in people) { var names = svc.Photos.Groups.FacesOf(new[] { lib }, p.Id).Select(f => string.Join("_", Path.GetFileNameWithoutExtension(f.Path).Split('_').SkipLast(1))).Distinct().ToList(); Assert.Single(names); }   // no group mixes two people
            Assert.True(res.WithTemplate >= 18);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
