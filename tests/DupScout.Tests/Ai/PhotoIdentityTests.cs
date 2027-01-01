using DupScout.Core.Ai;
using DupScout.Core.Ai.Faces;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;
using DupScout.Core.Storage;
using DupScout.Tests.Engine;

namespace DupScout.Tests.Ai;

/// <summary>
/// Decisions about faces (names, confirmations, "not this person", "not a face") follow their PHOTO, not just its path: a renamed or moved file keeps them, a different picture that now sits at the
/// same path does not inherit them, and resized or re-encoded copies (another content signature) never do. Decisions made by 5.0.0 have no signature and still work by path.
/// </summary>
public class PhotoIdentityTests : IDisposable
{
    private readonly TestEnv _e = new();
    public void Dispose() => _e.Dispose();

    static float[] Unit(Random r) { var v = new float[FaceBlob.Dim]; for (int i = 0; i < v.Length; i++) v[i] = (float)(r.NextDouble() * 2 - 1); return Norm(v); }
    static float[] Norm(float[] v) { double s = 0; foreach (var x in v) s += (double)x * x; var k = (float)(1 / Math.Sqrt(s)); return v.Select(x => x * k).ToArray(); }
    static float[] Near(float[] c, Random r, double noise) => Norm(c.Select(x => x + (float)((r.NextDouble() * 2 - 1) * noise)).ToArray());
    static FaceRecord Face(float[] emb, float cx = .5f, float cy = .5f) => new(.95f, cx - .1f, cy - .1f, .2f, .2f, new float[] { cx - .05f, cy - .03f, cx + .05f, cy - .03f, cx, cy, cx - .04f, cy + .05f, cx + .04f, cy + .05f }, 90, 80, emb);

    FileRecord Add(string path, string quick, params FaceRecord[] faces)
    {
        var f = new FileRecord { QuickHash = quick, Path = path, Size = 100, Extension = ".jpg", Category = FileCategory.Image, ModifiedUtc = DateTime.UtcNow, CreatedUtc = DateTime.UtcNow };
        _e.Store.UpsertFiles(new[] { f }, 0, touchScan: false);
        f.QuickHash = quick; _e.Store.SaveHashes(new[] { f });
        _e.Store.PutFeatures(new[] { (f.Id, AiKinds.People, 1, 100L, f.ModifiedUtc.Ticks, (string?)"q", FaceBlob.Write(faces), (FileMeta?)null) });
        return f;
    }
    void Sql(string sql) { using var c = _e.Db.Open(); using var cmd = c.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }

    const string Lib = @"C:\lib";
    static readonly List<string> Roots = new() { Lib };
    PeopleService Service() => new(_e.Store, NullLog.Instance);

    /// <summary>Four people, six photos each, one face per photo, content signatures q_{person}_{n}.</summary>
    (Dictionary<string, FileRecord> Files, float[][] Centres) Library()
    {
        var r = new Random(41); var centres = Enumerable.Range(0, 4).Select(_ => Unit(r)).ToArray(); var files = new Dictionary<string, FileRecord>();
        for (int p = 0; p < 4; p++) for (int k = 0; k < 6; k++) { var path = $@"C:\lib\p{p}_{k}.jpg"; files[path] = Add(path, $"q_{p}_{k}", Face(Near(centres[p], r, .06))); }
        return (files, centres);
    }

    /// <summary>A photo moved to another folder: the new file is indexed (new id), the old row disappears (its features go with it).</summary>
    void Move(Dictionary<string, FileRecord> files, string from, string to)
    {
        var f = files[from]; var faces = FaceBlob.Read(_e.Store.LoadFeatureData(AiKinds.People, new HashSet<long> { f.Id })[f.Id])!;
        Sql($"DELETE FROM files WHERE id={f.Id}");
        files[to] = Add(to, f.QuickHash!, faces.ToArray());
    }

    [Fact]
    public void A_moved_or_renamed_photo_keeps_the_name_the_rejection_and_the_exclusion()
    {
        var (files, _) = Library(); var svc = Service(); svc.Rebuild(Roots);
        var person = svc.People(Roots).Single(p => svc.FacesOf(Roots, p.Id).All(f => f.Path.Contains(@"\p0_")));
        svc.Rename(Roots, person.Id, "Anna");
        var removed = svc.FacesOf(Roots, person.Id).First(f => f.Path.EndsWith("p0_0.jpg")); svc.Remove(Roots, removed, person.Id);
        var excluded = svc.FacesOf(Roots, person.Id).First(f => f.Path.EndsWith("p0_1.jpg")); svc.Exclude(excluded);
        var kept = svc.FacesOf(Roots, person.Id).First(f => f.Path.EndsWith("p0_2.jpg"));
        // three photos move to other folders (and one is renamed)
        Move(files, @"C:\lib\p0_0.jpg", @"C:\lib\sub\holiday\IMG_0001.jpg"); Move(files, @"C:\lib\p0_1.jpg", @"C:\lib\sub\moved1.jpg"); Move(files, @"C:\lib\p0_2.jpg", @"C:\lib\renamed.jpg");
        svc.Invalidate(); svc.Rebuild(Roots);
        var anna = svc.People(Roots).Single(p => p.Name == "Anna");
        var members = svc.FacesOf(Roots, anna.Id).Select(f => f.Path).ToList();
        Assert.Contains(@"C:\lib\renamed.jpg", members);                                              // the confirmed face followed its photo
        Assert.DoesNotContain(@"C:\lib\sub\holiday\IMG_0001.jpg", members);                          // the removed face never rejoins, even from another folder
        Assert.Contains(svc.Unsorted(Roots), f => f.Path.EndsWith("IMG_0001.jpg"));
        Assert.Contains(svc.Excluded(Roots), f => f.Path.EndsWith("moved1.jpg"));                    // the exclusion followed too
        Assert.DoesNotContain(members, p => p.EndsWith("moved1.jpg"));
        // and the stored rows now point at the new paths
        Assert.Contains(_e.Store.LoadFaceLinks(), l => l.Path == @"C:\lib\renamed.jpg" && l.Sig == "100:q_0_2");
        Assert.DoesNotContain(_e.Store.LoadFaceLinks(), l => l.Source != LinkSource.Auto && l.Path.EndsWith("p0_2.jpg"));
        Assert.All(_e.Store.LoadFaceRejects(), r => Assert.Equal(@"C:\lib\sub\holiday\IMG_0001.jpg", r.Path));
    }

    [Fact]
    public void A_different_picture_at_the_same_path_does_not_inherit_the_decision()
    {
        var (files, centres) = Library(); var svc = Service(); svc.Rebuild(Roots);
        var person = svc.People(Roots).Single(p => svc.FacesOf(Roots, p.Id).All(f => f.Path.Contains(@"\p1_")));
        svc.Rename(Roots, person.Id, "Ben");
        var target = svc.FacesOf(Roots, person.Id).First(f => f.Path.EndsWith("p1_3.jpg")); svc.Exclude(target);
        // the file at that path is replaced by another photograph (other content signature) showing a face with a similar position
        var old = files[@"C:\lib\p1_3.jpg"]; Sql($"DELETE FROM files WHERE id={old.Id}");
        Add(@"C:\lib\p1_3.jpg", "q_replaced", Face(Near(centres[3], new Random(5), .06)));
        svc.Invalidate(); svc.Rebuild(Roots);
        Assert.DoesNotContain(svc.Excluded(Roots), f => f.Path.EndsWith("p1_3.jpg"));                // the new picture was not excluded by a decision about the old one
        Assert.Equal(5, svc.People(Roots).Single(p => p.Name == "Ben").Faces);
    }

    [Fact]
    public void A_resized_or_reencoded_copy_never_inherits_a_decision()
    {
        var (files, _) = Library(); var svc = Service(); svc.Rebuild(Roots);
        var person = svc.People(Roots).Single(p => svc.FacesOf(Roots, p.Id).All(f => f.Path.Contains(@"\p2_")));
        var face = svc.FacesOf(Roots, person.Id).First(f => f.Path.EndsWith("p2_0.jpg")); svc.Exclude(face);
        // a resized copy of the same photograph: same face, different size and content signature
        var faces = FaceBlob.Read(_e.Store.LoadFeatureData(AiKinds.People, new HashSet<long> { files[@"C:\lib\p2_0.jpg"].Id })[files[@"C:\lib\p2_0.jpg"].Id])!;
        Add(@"C:\lib\p2_0_small.jpg", "q_other", faces.ToArray());
        svc.Invalidate(); svc.Rebuild(Roots);
        Assert.Contains(svc.Excluded(Roots), f => f.Path.EndsWith("p2_0.jpg"));
        Assert.DoesNotContain(svc.Excluded(Roots), f => f.Path.EndsWith("p2_0_small.jpg"));          // weak evidence: the copy is judged on its own
    }

    [Fact]
    public void Two_identical_copies_share_one_decision_and_a_deleted_copy_loses_nothing()
    {
        var (files, _) = Library(); var svc = Service(); svc.Rebuild(Roots);
        var faces = FaceBlob.Read(_e.Store.LoadFeatureData(AiKinds.People, new HashSet<long> { files[@"C:\lib\p3_0.jpg"].Id })[files[@"C:\lib\p3_0.jpg"].Id])!;
        Add(@"C:\lib\p3_0 - copy.jpg", "q_3_0", faces.ToArray());                                      // byte-identical copy (same signature)
        svc.Invalidate(); svc.Rebuild(Roots);
        var person = svc.People(Roots).Single(p => svc.FacesOf(Roots, p.Id).All(f => f.Path.Contains(@"\p3_")));
        svc.Rename(Roots, person.Id, "Cy");
        Sql($"DELETE FROM files WHERE id={files[@"C:\lib\p3_0.jpg"].Id}");                            // the user deletes the original, keeps the copy
        svc.Invalidate(); svc.Rebuild(Roots);
        var cy = svc.People(Roots).Single(p => p.Name == "Cy");
        Assert.Contains(svc.FacesOf(Roots, cy.Id), f => f.Path.EndsWith("p3_0 - copy.jpg") && f.Source == LinkSource.User);   // the confirmation moved to the surviving copy
    }

    [Fact]
    public void A_decision_on_one_copy_follows_the_surviving_copy_even_though_that_copy_holds_an_automatic_link()
    {
        var (files, _) = Library(); var svc = Service(); svc.Rebuild(Roots);
        var faces = FaceBlob.Read(_e.Store.LoadFeatureData(AiKinds.People, new HashSet<long> { files[@"C:\lib\p3_0.jpg"].Id })[files[@"C:\lib\p3_0.jpg"].Id])!;
        Add(@"C:\lib\p3_0 - copy.jpg", "q_3_0", faces.ToArray());
        svc.Invalidate(); svc.Rebuild(Roots);                                                          // both copies now hold automatic links
        var person = svc.People(Roots).Single(p => svc.FacesOf(Roots, p.Id).All(f => f.Path.Contains(@"\p3_")));
        var original = svc.FacesOf(Roots, person.Id).First(f => f.Path.EndsWith("p3_0.jpg")); svc.Exclude(original);      // only the ORIGINAL is judged "not a face"
        Sql($"DELETE FROM files WHERE id={files[@"C:\lib\p3_0.jpg"].Id}");                            // the user removes it as a duplicate
        svc.Invalidate(); svc.Rebuild(Roots);
        Assert.Contains(svc.Excluded(Roots), f => f.Path.EndsWith("p3_0 - copy.jpg"));                 // the judgement moved to the copy that is left
    }

    [Fact]
    public void Decisions_made_without_a_signature_by_5_0_0_still_apply_by_path_and_gain_a_signature()
    {
        var (files, _) = Library(); var svc = Service(); svc.Rebuild(Roots);
        var person = svc.People(Roots).Single(p => svc.FacesOf(Roots, p.Id).All(f => f.Path.Contains(@"\p0_")));
        var face = svc.FacesOf(Roots, person.Id).First(f => f.Path.EndsWith("p0_4.jpg"));
        _e.Store.SetUserLink(face.Path, face.Index, face.Box.X + face.Box.W / 2, face.Box.Y + face.Box.H / 2, null, LinkSource.Excluded);        // no signature, as 5.0.0 wrote it
        svc.Invalidate(); svc.Rebuild(Roots);
        Assert.Contains(svc.Excluded(Roots), f => f.Path.EndsWith("p0_4.jpg"));
        Assert.Contains(_e.Store.LoadFaceLinks(), l => l.Source == LinkSource.Excluded && l.Path.EndsWith("p0_4.jpg") && l.Sig == "100:q_0_4");
    }

    [Fact]
    public void A_database_made_by_5_0_0_gets_the_signature_columns_without_losing_rows()
    {
        // the 5.0.0 tables, exactly as shipped
        Sql("CREATE TABLE people(id INTEGER PRIMARY KEY, name TEXT, created INTEGER NOT NULL, hidden INTEGER NOT NULL DEFAULT 0);" +
            "CREATE TABLE face_links(path TEXT NOT NULL COLLATE NOCASE, face_idx INTEGER NOT NULL, cx REAL NOT NULL, cy REAL NOT NULL, person_id INTEGER, source INTEGER NOT NULL, conf REAL, PRIMARY KEY(path, face_idx)) WITHOUT ROWID;" +
            "CREATE TABLE face_rejects(path TEXT NOT NULL COLLATE NOCASE, face_idx INTEGER NOT NULL, cx REAL NOT NULL DEFAULT 0, cy REAL NOT NULL DEFAULT 0, person_id INTEGER NOT NULL, PRIMARY KEY(path, face_idx, person_id)) WITHOUT ROWID;" +
            "INSERT INTO people(id,name,created) VALUES(7,'Old name',1); INSERT INTO face_links VALUES('C:\\x.jpg',0,.5,.5,7,1,NULL); INSERT INTO face_rejects VALUES('C:\\x.jpg',1,.2,.2,7);");
        var links = _e.Store.LoadFaceLinks(); var rejects = _e.Store.LoadFaceRejects();       // first use: the ensure step adds the columns
        Assert.Single(links); Assert.Null(links[0].Sig); Assert.Equal(7, links[0].PersonId);
        Assert.Single(rejects); Assert.Null(rejects[0].Sig);
        _e.Store.SetUserLink(@"C:\y.jpg", 0, .5f, .5f, 7, LinkSource.User, "100:abc"); Assert.Contains(_e.Store.LoadFaceLinks(), l => l.Sig == "100:abc");
        Assert.Equal("Old name", _e.Store.ListPeopleRows().Single().Name);
    }

    [Fact]
    public void Members_of_a_confirmed_duplicate_group_count_as_one_photograph_for_grouping()
    {
        var (files, _) = Library(); var svc = Service();
        // a stranger appears in a photo and in a resized copy of it (another content signature, so only the duplicate scan knows they are one photograph)
        var stranger = Unit(new Random(900));
        Add(@"C:\lib\party.jpg", "q_party", Face(stranger)); Add(@"C:\lib\party_small.jpg", "q_party_small", Face(stranger));
        svc.Rebuild(Roots);
        Assert.Equal(5, svc.People(Roots).Count);                                                      // without evidence: two photos, so the stranger became a person
        Sql("INSERT INTO scans(id,started_utc,status,roots,options) VALUES(1,0,'Completed','[]','{}');" +
            "INSERT INTO groups(id,scan_id,kind,category,summary,needs_review,reclaimable,member_count) VALUES(1,1,1,1,'Resized',0,0,2);" +
            "INSERT INTO group_members(group_id,file_id,relation) SELECT 1,id,'Resized' FROM files WHERE path LIKE '%party%';");
        svc.Invalidate(); svc.Rebuild(Roots);
        Assert.Equal(4, svc.People(Roots).Count);                                                      // with a confirmed group: one photograph, so no person
        // an unconfirmed group (needs review) is not evidence
        Sql("UPDATE groups SET needs_review=1");
        svc.Invalidate(); svc.Rebuild(Roots);
        Assert.Equal(5, svc.People(Roots).Count);
    }
}
