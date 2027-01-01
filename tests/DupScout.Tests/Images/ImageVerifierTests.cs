using DupScout.Core.Analysis.Images;
using DupScout.Core.Models;
using DupScout.Core.Scanning;

namespace DupScout.Tests.Images;

/// <summary>
/// The verification stage must confirm re-saved / re-lit / lightly overlaid copies and must refuse look-alikes:
/// different pictures with the same silhouette or the same screen layout. Pure arrays, no codecs.
/// </summary>
public class ImageVerifierTests
{
    const int N = ImageVerifier.Size;

    /// <summary>Photo-like texture: a few random low-frequency waves plus fine grain, 0..255.</summary>
    static float[] Texture(int seed, double grain = 18)
    {
        var r = new Random(seed); var a = new float[N * N];
        var waves = Enumerable.Range(0, 7).Select(_ => (fx: r.NextDouble() * 0.25, fy: r.NextDouble() * 0.25, ph: r.NextDouble() * 6.28, amp: 20 + r.NextDouble() * 30)).ToArray();
        for (int y = 0; y < N; y++) for (int x = 0; x < N; x++)
        {
            double v = 128; foreach (var w in waves) v += w.amp * Math.Sin(w.fx * x + w.fy * y + w.ph);
            a[y * N + x] = (float)Math.Clamp(v + (r.NextDouble() - 0.5) * 2 * grain, 0, 255);
        }
        return a;
    }

    static float[] Map(float[] s, Func<float, float> f) => s.Select(f).ToArray();
    static float Clamp(float v) => Math.Clamp(v, 0f, 255f);

    [Fact]
    public void Identical_and_resaved_copies_verify()
    {
        var a = Texture(1);
        Assert.True(ImageVerifier.Compare(a, a).Verified);
        var rnd = new Random(5);
        var noisy = Map(a, v => Clamp(v + (float)(rnd.NextDouble() - 0.5) * 8));            // recompression noise
        var v1 = ImageVerifier.Compare(a, noisy);
        Assert.True(v1.Verified, v1.Describe());
    }

    [Fact]
    public void Brightness_and_contrast_edits_verify()
    {
        var a = Texture(2);
        var edited = Map(a, v => Clamp((v - 128) * 0.8f + 128 + 22));
        var v = ImageVerifier.Compare(a, edited);
        Assert.True(v.Verified, v.Describe());
    }

    [Fact]
    public void A_watermark_over_a_small_area_still_verifies()
    {
        var a = Texture(3); var b = (float[])a.Clone();
        var rnd = new Random(9);
        for (int y = N - 28; y < N; y++) for (int x = N - 50; x < N; x++) b[y * N + x] = rnd.Next(0, 256);   // ~9% of the area replaced by noise
        var v = ImageVerifier.Compare(a, b);
        Assert.True(v.Verified, v.Describe());
    }

    [Fact]
    public void Different_pictures_with_the_same_silhouette_do_not_verify()
    {
        // two different "photos" of a bright object on a flat dark background: identical outline, different interior detail
        float[] Object(int seed)
        {
            var t = Texture(seed, 30); var o = new float[N * N];
            for (int y = 0; y < N; y++) for (int x = 0; x < N; x++)
            {
                double dx = (x - N / 2.0) / (N * 0.42), dy = (y - N / 2.0) / (N * 0.30);
                o[y * N + x] = dx * dx + dy * dy < 1 ? 70 + t[y * N + x] * 0.6f : 8;
            }
            return o;
        }
        var v = ImageVerifier.Compare(Object(11), Object(12));
        Assert.False(v.Verified, v.Describe());
    }

    [Fact]
    public void Two_screenshots_with_the_same_layout_but_different_content_do_not_verify()
    {
        float[] Screen(int seed)
        {
            var r = new Random(seed); var s = new float[N * N]; Array.Fill(s, 240f);
            void Rect(int x0, int y0, int x1, int y1, float v) { for (int y = y0; y < y1; y++) for (int x = x0; x < x1; x++) s[y * N + x] = v; }
            Rect(0, 0, N, 12, 60); Rect(0, 12, 28, N, 215);                                  // same title bar and sidebar
            for (int row = 0; row < 12; row++)                                               // different "text lines"
            {
                int y = 18 + row * 9, len = 20 + r.Next(60);
                for (int x = 34; x < 34 + len; x += 3) Rect(x, y, x + 2, y + 4, (float)(r.Next(20, 120)));
            }
            return s;
        }
        var v = ImageVerifier.Compare(Screen(21), Screen(22));
        Assert.False(v.Verified, v.Describe());
    }

    [Fact]
    public void Unrelated_pictures_do_not_verify_and_bland_images_cannot_be_verified()
    {
        Assert.False(ImageVerifier.Compare(Texture(31), Texture(32)).Verified);
        var flat = new float[N * N]; Array.Fill(flat, 100f);
        var v = ImageVerifier.Compare(flat, flat);
        Assert.False(v.Verified);                      // nothing to compare: never claim a match from emptiness
    }

    [Fact]
    public void Clusters_do_not_chain_unrelated_files_through_a_middleman()
    {
        // A~B and B~C but A and C never matched: one star around B is allowed (both matched B directly),
        // while D~E and F~G stay separate groups, and a lone weak pair never merges into a confirmed group.
        var files = Enumerable.Range(1, 7).ToDictionary(i => (long)i, i => new FileRecord { Id = i, Path = $@"C:\x\{i}.jpg", Size = 1 });
        var none = new Dictionary<long, List<FileRecord>>();
        SimilarPair P(long a, long b, string rel) => new(a, b, 0.95, rel, "t");
        var pairs = new[] { P(1, 2, "Resized"), P(2, 3, "Resized"), P(4, 5, "Resized"), P(6, 7, "Similar"), P(3, 6, "Similar") };
        var groups = GroupBuilder.BuildSimilar(FileCategory.Image, pairs, files, none, "image");
        var confirmed = groups.Where(g => g.Members.All(m => m.Relation == "Resized")).ToList();
        Assert.Equal(2, confirmed.Count);
        Assert.Contains(confirmed, g => g.Members.Select(m => m.File.Id).Order().SequenceEqual(new long[] { 1, 2, 3 }));
        Assert.Contains(confirmed, g => g.Members.Select(m => m.File.Id).Order().SequenceEqual(new long[] { 4, 5 }));
        Assert.DoesNotContain(confirmed, g => g.Members.Any(m => m.File.Id is 6 or 7));
        Assert.All(groups.Except(confirmed), g => Assert.True(g.NeedsReview));
    }
}
