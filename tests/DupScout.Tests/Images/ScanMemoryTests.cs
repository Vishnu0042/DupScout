using DupScout.Core.Analysis;
using DupScout.Core.Analysis.Images;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;
using DupScout.Core.Storage;
using DupScout.Tests.Engine;

namespace DupScout.Tests.Images;

/// <summary>
/// 5.1.1 scan-memory work (docs/history/V5_1_1_SCALE_REPORT.md): the changes that cut the scan's live memory must not change a single nomination, verdict or group.
/// </summary>
[Collection("EmbeddingConfig")]       // allocates a few hundred MB of LSH tables: runs alone
public class ScanMemoryTests
{
    // ---------- OrbLsh: 2-byte check instead of the 4-byte key ----------

    /// <summary>The implementation of 5.1.0 (28-bit keys stored as int), kept here only to prove that the compact version nominates exactly the same pictures.</summary>
    private sealed class OldOrbLsh
    {
        private readonly int[][] _pos, _start, _keys, _imgs; private readonly byte[]?[] _sigs;
        public OldOrbLsh(byte[]?[] signatures)
        {
            _sigs = signatures; int T = OrbLsh.Tables, B = OrbLsh.Bits;
            _pos = new int[T][]; _start = new int[T][]; _keys = new int[T][]; _imgs = new int[T][];
            var rnd = new Random(20261206);
            for (int t = 0; t < T; t++)
            {
                var pos = Enumerable.Range(0, 256).OrderBy(_ => rnd.Next()).Take(B).ToArray(); _pos[t] = pos;
                var count = new int[(1 << 20) + 1];
                for (int i = 0; i < signatures.Length; i++) { var s = signatures[i]; if (s == null) continue; for (int d = 0; d + 32 <= s.Length; d += 32) count[Bucket(Key(s, d, pos)) + 1]++; }
                for (int k = 0; k < 1 << 20; k++) count[k + 1] += count[k];
                var keys = new int[count[^1]]; var imgs = new int[count[^1]]; var fill = new int[1 << 20];
                for (int i = 0; i < signatures.Length; i++)
                {
                    var s = signatures[i]; if (s == null) continue;
                    for (int d = 0; d + 32 <= s.Length; d += 32) { int key = Key(s, d, pos); int b = Bucket(key); int at = count[b] + fill[b]++; keys[at] = key; imgs[at] = i; }
                }
                _start[t] = count; _keys[t] = keys; _imgs[t] = imgs;
            }
        }
        private static int Bucket(int key) => (int)(((uint)key * 2654435761u) >> 12);
        private static int Key(byte[] s, int off, int[] pos) { uint k = 0; for (int i = 0; i < pos.Length; i++) k = (k << 1) | (uint)((s[off + (pos[i] >> 3)] >> (pos[i] & 7)) & 1); return (int)k; }
        public Dictionary<int, int> Votes(int self, byte[]? query = null)
        {
            var votes = new Dictionary<int, int>(); var last = new Dictionary<int, int>();
            var s = query ?? _sigs[self]; if (s == null) return votes;
            for (int d = 0; d < s.Length / 32; d++)
                for (int t = 0; t < _pos.Length; t++)
                {
                    int key = Key(s, d * 32, _pos[t]); int b = Bucket(key); int a = _start[t][b], e1 = _start[t][b + 1];
                    if (e1 - a > OrbLsh.MaxBucket) continue;
                    for (int e = a; e < e1; e++)
                    {
                        if (_keys[t][e] != key) continue;
                        int j = _imgs[t][e]; if (j == self || (last.TryGetValue(j, out var l) && l == d)) continue;
                        last[j] = d; votes[j] = votes.GetValueOrDefault(j) + 1;
                    }
                }
            return votes;
        }
    }

    [Theory]
    [InlineData(false)]    // one 4-byte entry (image index << 12 | check)
    [InlineData(true)]     // image index and check in separate arrays (libraries of a million pictures and more)
    public void The_compact_LSH_gives_exactly_the_votes_of_the_32_bit_key_version(bool wideEntries)
    {
        OrbLsh.ForceWideEntries = wideEntries;
        try { LshEquivalence(); } finally { OrbLsh.ForceWideEntries = false; }
    }

    private static void LshEquivalence()
    {
        // 2,000 signatures of 100 random descriptors: 200,000 stored keys per table in 2^20 buckets, so many buckets hold different keys and the comparison inside a bucket matters.
        // 300 pictures are noisy copies of another one (about 6 % of the bits flipped), so real votes exist too.
        var rnd = new Random(77); var sigs = new byte[]?[2000];
        for (int i = 0; i < sigs.Length; i++)
        {
            if (i % 10 == 9 && i > 0 && i < 1800 && sigs[i - 5 + (i % 7)] is { } src)
            {
                var c = (byte[])src.Clone();
                for (int k = 0; k < c.Length * 8 / 16; k++) { int bit = rnd.Next(c.Length * 8); c[bit >> 3] ^= (byte)(1 << (bit & 7)); }
                sigs[i] = c; continue;
            }
            if (i % 50 == 3) { sigs[i] = null; continue; }
            var s = new byte[100 * 32]; rnd.NextBytes(s); sigs[i] = s;
        }
        var oldImpl = new OldOrbLsh(sigs); var impl = new OrbLsh(sigs); var sc = new OrbLsh.Scratch(sigs.Length);
        int compared = 0, withVotes = 0;
        for (int i = 0; i < sigs.Length; i += 3)
        {
            var expected = oldImpl.Votes(i);
            var got = impl.RawVotes(i, sc).ToDictionary(x => x.Image, x => x.Votes);
            Assert.Equal(expected.OrderBy(k => k.Key).Select(k => (k.Key, k.Value)), got.OrderBy(k => k.Key).Select(k => (k.Key, k.Value)));
            compared++; if (expected.Values.Any(v => v >= OrbLsh.MinVotes)) withVotes++;
        }
        Assert.True(compared > 600 && withVotes >= 20, $"the test must exercise real nominations ({withVotes} of {compared} queries had one)");
    }

    // ---------- feature blobs read when asked for ----------

    [Fact]
    public void Blob_reader_and_lengths_equal_the_bulk_loader_and_a_missing_row_is_empty()
    {
        using var e = new TestEnv();
        var recs = Enumerable.Range(0, 30).Select(i => new FileRecord { Path = Path.Combine(e.Files, $"x{i}.jpg"), Size = 100 + i, Extension = ".jpg", Category = FileCategory.Image, ModifiedUtc = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc) }).ToList();
        e.Store.UpsertFiles(recs, 0, touchScan: false);
        var rnd = new Random(5);
        var rows = recs.Select((f, i) => { var d = i % 7 == 0 ? Array.Empty<byte>() : new byte[50 + i * 13]; rnd.NextBytes(d); return (f.Id, "image", 3, f.Size, f.ModifiedUtc.Ticks, (string?)"q", d, (FileMeta?)null); }).ToList();
        e.Store.PutFeatures(rows);
        var bulk = e.Store.LoadFeatureData("image", recs.Select(f => f.Id).ToHashSet());
        var lengths = e.Store.LoadFeatureLengths("image");
        using var reader = e.Store.OpenFeatureBlobReader("image");
        Assert.Equal(30, lengths.Count);
        foreach (var f in recs)
        {
            Assert.Equal(bulk[f.Id].Length, lengths[f.Id]);
            Assert.Equal(bulk[f.Id], reader.Get(f.Id));
        }
        Assert.Empty(reader.Get(long.MaxValue));                                  // a vanished row reads as "no features"
        Assert.Empty(e.Store.LoadFeatureLengths("some-other-kind"));
        Parallel.For(0, 200, i => Assert.Equal(bulk[recs[i % 30].Id], reader.Get(recs[i % 30].Id)));   // one connection shared by many threads
    }

    // ---------- the matcher reads each blob once, and gives the same pairs from lazy items ----------

    private sealed record CountingItem(long FileId, FileRecord File, byte[] Blob) : FeatureItem(FileId, File, Array.Empty<byte>())
    {
        public int Reads;
        public override byte[] Data { get { Interlocked.Increment(ref Reads); return Blob; } }
    }

    [Fact]
    public void ImageAnalyzer_reads_every_blob_once_and_lazy_items_give_the_same_pairs_as_eager_ones()
    {
        using var e = new TestEnv();
        for (int i = 0; i < 4; i++)
        {
            var img = ImageFactory.Render(700 + i, 480, 360);
            ImageFactory.Save(img, Path.Combine(e.Files, $"o{i}.jpg"), 92);
            ImageFactory.Save(ImageFactory.Resize(img, 240, 180), Path.Combine(e.Files, $"o{i}_small.jpg"), 80);
            ImageFactory.Save(ImageFactory.Rotate(img, 90), Path.Combine(e.Files, $"o{i}_rot.jpg"), 90);
            ImageFactory.Save(ImageFactory.Crop(img, 0.1, 0.1, 0.75, 0.75), Path.Combine(e.Files, $"o{i}_crop.jpg"), 90);
        }
        for (int i = 0; i < 3; i++) ImageFactory.Save(ImageFactory.Render(9100 + i, 400, 300), Path.Combine(e.Files, $"u{i}.jpg"), 90);
        var a = new ImageAnalyzer(); long id = 1;
        var eager = Directory.GetFiles(e.Files).OrderBy(x => x).Select(f => ImageFactory.Extract(a, f, id++)).ToList();
        var lazy = eager.Select(x => new CountingItem(x.FileId, x.File, x.Data)).ToList();
        string Run(IReadOnlyList<FeatureItem> items) => string.Join("\n", a.Match(items, new MatchContext { Settings = new SimilaritySettings(), Log = NullLog.Instance }, CancellationToken.None)
            .OrderBy(p => p.A).ThenBy(p => p.B).Select(p => $"{p.A}-{p.B}|{p.Score:R}|{p.Relation}|{p.Method}"));
        var expected = Run(eager);
        Assert.NotEqual("", expected);
        Assert.Equal(expected, Run(lazy));
        Assert.All(lazy, x => Assert.Equal(1, x.Reads));      // the contract the scan relies on: Match parses each blob once and never asks again
    }

    // ---------- page size of new databases ----------

    [Fact]
    public void A_new_database_uses_2_KB_pages_and_an_existing_one_keeps_its_page_size()
    {
        string dir = Path.Combine(Path.GetTempPath(), "dupscout-pagesize-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
        try
        {
            long Scalar(Database db, string sql) { using var c = db.Open(); return Convert.ToInt64(Database.Scalar(c, sql)); }
            var fresh = new Database(Path.Combine(dir, "new.db"));
            Assert.Equal(Database.NewDatabasePageSize, Scalar(fresh, "PRAGMA page_size"));
            Assert.Equal(5, Scalar(fresh, "PRAGMA user_version"));
            using (var c = fresh.Open()) Assert.Equal("wal", Database.Scalar(c, "PRAGMA journal_mode"));

            // a database made by 5.1.0 or earlier (4 KB pages) is opened as it is
            string old = Path.Combine(dir, "old.db");
            using (var raw = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={old};Pooling=False")) { raw.Open(); Database.Exec(raw, "PRAGMA journal_mode=WAL; CREATE TABLE marker(x INTEGER); INSERT INTO marker VALUES(42);"); }
            var legacy = new Database(old);
            Assert.Equal(4096, Scalar(legacy, "PRAGMA page_size"));
            Assert.Equal(42, Scalar(legacy, "SELECT x FROM marker"));
            Assert.Equal(5, Scalar(legacy, "PRAGMA user_version"));
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void Feature_blobs_round_trip_in_a_new_database_and_take_less_room_than_with_4_KB_pages()
    {
        string dir = Path.Combine(Path.GetTempPath(), "dupscout-pagesize2-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
        try
        {
            long Fill(string name, bool legacyPages)
            {
                string path = Path.Combine(dir, name);
                if (legacyPages) using (var raw = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False")) { raw.Open(); Database.Exec(raw, "PRAGMA page_size=4096; PRAGMA journal_mode=WAL;"); }
                using var store = new Store(new Database(path));
                var recs = Enumerable.Range(0, 600).Select(i => new FileRecord { Path = Path.Combine(dir, $"f{i}.jpg"), Size = 10 + i, Extension = ".jpg", Category = FileCategory.Image, ModifiedUtc = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc) }).ToList();
                store.UpsertFiles(recs, 0, touchScan: false);
                var rnd = new Random(9); var blobs = recs.Select(_ => { var b = new byte[5500]; rnd.NextBytes(b); return b; }).ToList();
                store.PutFeatures(recs.Select((f, i) => (f.Id, "image", 3, f.Size, f.ModifiedUtc.Ticks, (string?)"q", blobs[i], (FileMeta?)null)).ToList());
                var back = store.LoadFeatureData("image", recs.Select(f => f.Id).ToHashSet());
                for (int i = 0; i < recs.Count; i++) Assert.Equal(blobs[i], back[recs[i].Id]);
                using (var c = store.OpenRead()) Database.Exec(c, "PRAGMA wal_checkpoint(TRUNCATE)");
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                return new FileInfo(path).Length;
            }
            long small = Fill("new.db", false), big = Fill("legacy.db", true);
            Assert.True(small < big * 0.85, $"new database {small:N0} bytes, 4 KB-page database {big:N0} bytes");
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); try { Directory.Delete(dir, true); } catch { } }
    }

    // ---------- verdict cap for very large libraries ----------

    private sealed class RecordingStore : DupScout.Core.Analysis.IPairVerdictStore
    {
        public int LastCap = -1;
        public Dictionary<(long A, long B), byte[]> Load(string kind, long engine, IReadOnlyDictionary<(long A, long B), (DupScout.Core.Analysis.FileStamp A, DupScout.Core.Analysis.FileStamp B)> wanted) => new();
        public void Put(string kind, long engine, IReadOnlyList<DupScout.Core.Analysis.PairVerdictRow> rows) { }
        public void Maintain(string kind, long engine, IReadOnlyCollection<(long A, long B)> used, int maxRows) => LastCap = maxRows;
    }

    [Theory]
    [InlineData(18_000, 1_000_000, 1_000_000)]       // an ordinary library keeps the analyzer's cap
    [InlineData(40_000, 1_000_000, 1_000_000)]       // 40,000 x 25 is exactly the cap
    [InlineData(86_495, 1_000_000, 2_162_375)]       // the measured 100,000-file library: 1.95 million candidate pairs must fit
    [InlineData(86_495, 3_000_000, 3_000_000)]       // never lowers what the analyzer asks for
    public void The_verdict_cap_grows_with_the_library_and_never_lowers_the_analyzers(int pictures, int analyzerCap, int expected)
    {
        var inner = new RecordingStore();
        new DupScout.Core.Scanning.ScaledVerdictCap(inner, pictures).Maintain("image", 1, Array.Empty<(long, long)>(), analyzerCap);
        Assert.Equal(expected, inner.LastCap);
    }
}
