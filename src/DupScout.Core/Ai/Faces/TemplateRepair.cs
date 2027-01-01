using DupScout.Core.Storage;

namespace DupScout.Core.Ai.Faces;

/// <summary>
/// Face templates are encrypted for the Windows account that made them. After a new Windows profile, a reinstalled Windows or a database copied from another computer they cannot be read; DupScout then reports the photos as
/// unreadable and never guesses. The only remedy used to be "erase all face data", which also deletes every name and correction. This drops ONLY the unreadable templates: the photos are analysed again by the next People
/// analysis, and the names, groups, confirmations, exclusions and rejections (stored by photo and face position, not by template) are untouched and re-attach to the new faces.
/// </summary>
public static class TemplateRepair
{
    /// <summary>Returns how many photos had unreadable face data and lost just that. Call <c>PeopleService.Invalidate()</c> afterwards so the open page forgets its snapshot.</summary>
    public static int DiscardUnreadable(Store store, IReadOnlyList<string> roots)
    {
        var files = store.ListImages(roots);
        var data = store.LoadFeatureData(AiKinds.People, files.Select(f => f.Id).ToHashSet());
        var bad = new List<long>();
        foreach (var (id, blob) in data) if (blob.Length > 0 && FaceBlob.Read(blob) == null) bad.Add(id);
        store.ClearFeatureRows(AiKinds.People, bad);
        return bad.Count;
    }
}
