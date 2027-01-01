using DupScout.Core.Ai;

namespace DupScout.Tests.Ai;

/// <summary>Models and sample photos live outside the repository (C:\dev\dupscout-testdata or $DUPSCOUT_TESTDATA); tests that need them skip themselves.</summary>
public static class AiTestData
{
    public static string Root => Environment.GetEnvironmentVariable("DUPSCOUT_TESTDATA") ?? @"C:\dev\dupscout-testdata";
    public static string Models => Path.Combine(Root, "models");
    public static string ModelFolder(string id) => Path.Combine(Models, id);   // dev copies: <testdata>\models\<catalogue id>\<files as named in the catalogue>
    public static bool HasModel(string id) => ModelCatalog.Find(id)!.Files.All(f => File.Exists(Path.Combine(ModelFolder(id), f.Name)));
    public static string Sources => Path.Combine(Root, "sources", "images");

    /// <summary>A ModelStore whose folder is a copy-free view: files are imported (and checksum-verified) into a temp dir.</summary>
    public static ModelStore InstallInto(string dir, params string[] ids)
    {
        var store = new ModelStore(dir);
        foreach (var id in ids) store.Import(id, ModelFolder(id));
        return store;
    }

    public static IEnumerable<string> Pictures(string sub, int max) =>
        Directory.Exists(Path.Combine(Sources, sub)) ? Directory.EnumerateFiles(Path.Combine(Sources, sub), "*.*", SearchOption.AllDirectories)
            .Where(f => new[] { ".jpg", ".jpeg", ".png" }.Contains(Path.GetExtension(f).ToLowerInvariant())).OrderBy(f => f, StringComparer.Ordinal).Take(max) : Enumerable.Empty<string>();
}
