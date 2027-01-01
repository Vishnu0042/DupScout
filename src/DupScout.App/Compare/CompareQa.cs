using System.IO;
using System.Windows;
using DupScout.Core.Models;

namespace DupScout.App.Compare;

/// <summary>QA aid for the <c>--compare a b --mode m</c> startup switch: opens the compare window for two files without needing scan results.</summary>
internal static class CompareQa
{
    public static void Open(Window owner, string a, string b, string? mode)
    {
        FileRecord Rec(string p)
        {
            var fi = new FileInfo(p);
            var ext = fi.Extension.ToLowerInvariant();
            var cat = DupScout.Core.Analysis.FileTypes.Classify(ext);
            var dims = Controls.ImageLoader.PixelSize(p);
            return new FileRecord { Path = p, Size = fi.Length, Extension = ext, ModifiedUtc = fi.LastWriteTimeUtc, CreatedUtc = fi.CreationTimeUtc, Category = cat,
                Meta = dims == null ? null : new FileMeta(dims.Value.W, dims.Value.H, null, ext.TrimStart('.').ToUpperInvariant()) };
        }
        var ma = new GroupMember { File = Rec(a), IsSuggestedKeeper = true };
        var mb = new GroupMember { File = Rec(b), Relation = "Similar" };
        var g = new DuplicateGroup { Id = -1, Kind = ma.File.Category == FileCategory.Image ? GroupKind.SimilarImage : GroupKind.Exact, Category = ma.File.Category, Members = { ma, mb } };
        var w = new CompareWindow(g, ma, mb, (_, _) => { }) { Owner = owner };
        w.Show();
        if (mode != null) w.SelectMode(mode);
    }
}
