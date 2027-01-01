using DupScout.Core.Ai;
using DupScout.Core.Storage;
using DupScout.Tests.Engine;

namespace DupScout.Tests.Ai;

/// <summary>Person-related organisation is manual and local: names and assignments typed by the user, face boxes only, all clearable.</summary>
public class PeopleDataTests : IDisposable
{
    private readonly TestEnv _e = new();
    public void Dispose() => _e.Dispose();

    [Fact]
    public void Albums_and_labels_can_be_created_assigned_searched_renamed_and_deleted()
    {
        var s = _e.Store;
        long holiday = s.CreateCollection("album", "Holiday 2026"), anna = s.CreateCollection("person", "Anna");
        Assert.Equal(holiday, s.CreateCollection("album", "holiday 2026"));                         // names are unique per kind, case-insensitive
        Assert.NotEqual(holiday, anna);
        s.AddToCollection(holiday, new[] { @"C:\p\a.jpg", @"C:\p\b.jpg" }); s.AddToCollection(anna, new[] { @"C:\p\a.jpg" });
        s.AddToCollection(anna, new[] { @"C:\P\A.JPG" });                                           // same path, different case: no duplicate
        Assert.Equal(1, s.ListCollections("person").Single().Items); Assert.Equal(2, s.ListCollections("album").Single().Items);
        Assert.Equal(new[] { "Holiday 2026", "Anna" }.OrderBy(x => x), s.CollectionsOf(@"C:\p\a.jpg").Select(c => c.Name).OrderBy(x => x));
        s.RemoveFromCollection(holiday, new[] { @"C:\p\b.jpg" }); Assert.Single(s.CollectionPaths(holiday));
        s.RenameCollection(anna, "Anna K."); Assert.Equal("Anna K.", s.ListCollections("person").Single().Name);
        s.DeleteCollection(holiday); Assert.Empty(s.ListCollections("album")); Assert.Empty(s.CollectionPaths(holiday));
    }

    [Fact]
    public void Clearing_people_data_removes_face_boxes_and_person_labels_but_keeps_albums()
    {
        var s = _e.Store;
        var file = new DupScout.Core.Models.FileRecord { Path = @"C:\p\a.jpg", Size = 1, Extension = ".jpg", Category = DupScout.Core.Models.FileCategory.Image, ModifiedUtc = DateTime.UtcNow, CreatedUtc = DateTime.UtcNow };
        s.UpsertFiles(new[] { file }, 0, touchScan: false);
        s.PutFeatures(new[] { (file.Id, AiKinds.Faces, 1, 1L, 1L, (string?)null, AiBlob.Faces(new[] { new FaceBox(.1f, .1f, .2f, .2f, .9f) }), (DupScout.Core.Models.FileMeta?)null),
                              (file.Id, AiKinds.Objects, 1, 1L, 1L, (string?)null, AiBlob.Objects(new[] { new ObjectBox(0, .9f, 0, 0, 1, 1) }), (DupScout.Core.Models.FileMeta?)null) });
        s.AddToCollection(s.CreateCollection("person", "Anna"), new[] { file.Path }); s.AddToCollection(s.CreateCollection("album", "Trip"), new[] { file.Path });
        s.ClearPeopleData();
        Assert.Empty(s.LoadFeatureData(AiKinds.Faces, new HashSet<long> { file.Id }));
        Assert.Single(s.LoadFeatureData(AiKinds.Objects, new HashSet<long> { file.Id }));         // generic object results are not person data
        Assert.Empty(s.ListCollections("person")); Assert.Single(s.ListCollections("album"));
    }

    [Fact]
    public void Nothing_stored_could_identify_or_compare_faces()
    {
        // a stored face is a box and a detector score: 5 floats, no landmarks, no embedding
        var one = AiBlob.Faces(new[] { new FaceBox(.1f, .2f, .3f, .4f, .95f) });
        Assert.Equal(3 + 20, one.Length);
        var back = AiBlob.ReadFaces(one)!.Single(); Assert.Equal(.95f, back.Score, 3);
        using var c = _e.Db.Open();
        var cols = new List<string>();
        foreach (var t in new[] { "collections", "collection_items" })
        {
            using var cmd = c.CreateCommand(); cmd.CommandText = $"PRAGMA table_info({t})";
            using var r = cmd.ExecuteReader(); while (r.Read()) cols.Add(r.GetString(1));
        }
        Assert.All(cols, n => Assert.DoesNotMatch("(?i)embed|vector|template|descriptor|biometric|face", n));
    }
}
