using DupScout.Core.Ai;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;
using DupScout.Tests.Engine;

namespace DupScout.Tests.Ai;

/// <summary>The catalogue the Photos page browses, built from stored results only (synthetic blobs: no model, no photo is read).</summary>
public class PhotoCatalogTests : IDisposable
{
    private readonly TestEnv _e = new();
    private readonly string _models = Path.Combine(Path.GetTempPath(), "dupscout-pc-" + Guid.NewGuid().ToString("N")[..8]);
    public void Dispose() { _e.Dispose(); try { Directory.Delete(_models, true); } catch { } }

    private FileRecord Add(string path, long size = 1000, int w = 640, int h = 480)
    {
        var f = new FileRecord { Path = path, Size = size, Extension = ".jpg", Category = FileCategory.Image, ModifiedUtc = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), CreatedUtc = DateTime.UtcNow, Meta = new FileMeta(w, h) };
        _e.Store.UpsertFiles(new[] { f }, 0, touchScan: false); return f;
    }
    private void Put(FileRecord f, string kind, byte[] data) =>
        _e.Store.PutFeatures(new[] { (f.Id, kind, 1, 1L, 1L, (string?)null, data, (FileMeta?)null) });

    [Fact]
    public void Catalog_lists_photos_with_people_pet_and_object_group_counts_and_face_boxes()
    {
        var dog = Add(@"C:\p\dog.jpg"); var party = Add(@"C:\p\party.jpg"); var plain = Add(@"C:\other\plain.jpg");
        Put(dog, AiKinds.Objects, AiBlob.Objects(new[] { new ObjectBox(16, .9f, 0, 0, .5f, .5f), new ObjectBox(0, .8f, .5f, .5f, .3f, .3f) }));      // dog (class 16) + person
        Put(party, AiKinds.Objects, AiBlob.Objects(new[] { new ObjectBox(0, .9f, 0, 0, .2f, .2f), new ObjectBox(0, .8f, .3f, 0, .2f, .2f), new ObjectBox(56, .7f, .5f, .5f, .2f, .2f) }));   // 2 people + chair
        Put(party, AiKinds.Faces, AiBlob.Faces(new[] { new FaceBox(.1f, .1f, .1f, .1f, .9f), new FaceBox(.4f, .1f, .1f, .1f, .9f) }));
        _e.Store.PutFeatures(new[] { (plain.Id, AiKinds.Dino, 1, 1L, 1L, (string?)null, AiBlob.Vector(new float[] { 1 }), (FileMeta?)new FileMeta(640, 480)) });     // the image size is stored with the first analysis
        var pi = new PhotoIntelligence(_e.Store, new ModelStore(_models), NullLog.Instance, new ToolLocator(null));

        var all = pi.Catalog(Array.Empty<string>(), classify: false);
        Assert.Equal(3, all.Count);
        var d = all.Single(p => p.Path == dog.Path); Assert.Equal(1, d.People); Assert.Equal(1, d.Pets); Assert.Contains("Pets and animals", d.Kinds); Assert.Contains("People", d.Kinds); Assert.Equal(0, d.Faces);
        var pa = all.Single(p => p.Path == party.Path); Assert.Equal(2, pa.People); Assert.Equal(0, pa.Pets); Assert.Equal(2, pa.Faces); Assert.Contains("Indoor things", pa.Kinds);
        var pl = all.Single(p => p.Path == plain.Path); Assert.Empty(pl.Kinds); Assert.Equal((640, 480), (pl.Width, pl.Height));

        Assert.Equal(2, pi.Catalog(new[] { @"C:\p" }, classify: false).Count);                      // folders restrict the list
        Assert.Equal(1, pi.CountPeople(dog.Path)); Assert.Equal(2, pi.ObjectsOf(party.Path).Count(o => o.Class == 0)); Assert.Empty(pi.ObjectsOf(@"C:\nowhere.jpg"));
        Assert.Equal(2, pi.FacesOf(party.Path).Count); Assert.Empty(pi.FacesOf(dog.Path));
    }

    [Fact]
    public void Face_data_summary_shows_exactly_what_is_stored_and_erasing_clears_it()
    {
        var a = Add(@"C:\p\a.jpg"); var b = Add(@"C:\p\b.jpg");
        Put(a, AiKinds.Faces, AiBlob.Faces(new[] { new FaceBox(.1f, .1f, .2f, .2f, .9f), new FaceBox(.5f, .5f, .2f, .2f, .95f) }));
        Put(b, AiKinds.Faces, AiBlob.Faces(Array.Empty<FaceBox>()));
        var pi = new PhotoIntelligence(_e.Store, new ModelStore(_models), NullLog.Instance, new ToolLocator(null));
        var s = pi.FaceData();
        Assert.Equal(3 + 2 * 20 + 3, s.Bytes);
        Assert.Equal(new PhotoStats(2, 0, 0, 0, 2), pi.Stats(Array.Empty<string>()));
        _e.Store.ClearPeopleData();
        var after = pi.FaceData(); Assert.Equal(0, after.FaceBoxes); Assert.Equal(0, after.PhotosWithFaces);
    }

    [Fact]
    public void Find_image_and_feature_ids_are_cheap_lookups()
    {
        var a = Add(@"C:\p\a.jpg");
        Assert.Equal(a.Id, _e.Store.FindImage(@"C:\P\A.JPG")!.Id);                        // case-insensitive like the file table
        Assert.Null(_e.Store.FindImage(@"C:\p\none.jpg"));
        Assert.Equal(0, _e.Store.FeatureCount(AiKinds.Dino));
        Put(a, AiKinds.Dino, AiBlob.Vector(new float[] { 1, 0, 0 }));
        Assert.Equal(new[] { a.Id }, _e.Store.FeatureIds(AiKinds.Dino)); Assert.Equal(1, _e.Store.FeatureCount(AiKinds.Dino));
    }
}
