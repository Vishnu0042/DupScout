using DupScout.Core.Models;

namespace DupScout.Core.Analysis.Images;

/// <summary>
/// Perceptual image similarity. Extract() decodes once (WIC, DCT-scaled for JPEG) to a ~128px working image and stores
/// <see cref="ImageFeatures"/>. Match() indexes canonical pHashes in a <see cref="HammingIndex"/> (sub-quadratic) and
/// finds resized / re-encoded / edited copies, rotations and mirrors, and crops that are windows of the other image.
/// Pair.Score = 1 - hamming/64 of the deciding pHash: a hash-distance-derived score, NOT a probability.
/// Not detected: crops with a different aspect ratio than the original or smaller than ~70% per axis, crops that are
/// also rotated, heavy colour/geometry edits (perspective, overlays), SVG/PSD (not decoded), formats without a WIC codec.
/// </summary>
public sealed class ImageAnalyzer : IContentAnalyzer
{
    public const string RelResized = "Resized", RelRecompressed = "Re-compressed / edited", RelRotated = "Rotated",
        RelMirrored = "Mirrored", RelCropped = "Cropped", RelSimilar = "Similar",
        RelPerspective = "Perspective", RelPartial = "Partial overlap";
    const double ColorLimit = 80;   // mean abs RGB-block difference (0..255) that counts as "wildly different colour"

    /// <summary>
    /// Most pictures one picture is paired with by each hash tier (same orientation, rotated / mirrored, crop window, wide hash); without it, 20,000 near-identical files made 200 million
    /// candidate records (about 10 GB). 128 is 8 x the local-feature cap and beyond a burst of look-alikes; the candidates then stay below about 4 x 128 per picture (some 25 KB).
    /// The nearest 96 are kept, and of the rest the 32 that come first in file order, so that all members of a bigger set link to the same few pictures and still form one group.
    /// </summary>
    public const int MaxNeighbours = 128;
    const int SharedNeighbours = 32;

    public string Kind => "image";
    public bool ReadsThroughGate => true;
    public int Version => ImageFeatures.FormatVersion;
    public FileCategory Category => FileCategory.Image;
    public bool Supports(string ext) => FileTypes.Images.Contains(ext);
    public string[] MatchPhases => new[] { "Finding candidate pairs", "Verifying candidate matches" };

    /// <summary>
    /// Version of the verification logic whose verdicts are cached per pair (<see cref="IPairVerdictStore"/>). BUMP IT whenever a change can alter what
    /// <c>ImageVerifier</c>, <c>GeometricVerifier</c>, the thumbnail decode or <c>VerifyPair</c>/<c>CropSearch</c> conclude about the same two files; a test pins
    /// the source of the verifier files and of this file (all but the constant line itself) and fails until this number moves. Candidate selection (hashes, LSH, caps)
    /// does not change a verdict, only which pairs get one, but it lives in this file, so touching it also asks for a conscious re-pin.
    /// </summary>
    public const int VerdictVersion = 4;
    /// <summary>
    /// The engine number stored with every verdict; changing it makes all earlier verdicts unusable (they are deleted after the next completed scan).
    /// High half: verification logic version and feature format. Low half: a hash of the OpenCvSharp assembly version (its geometry results can change with a library update).
    /// </summary>
    public long VerdictEngine { get; init; } = ((long)(VerdictVersion * 1000 + ImageFeatures.FormatVersion) << 32) | OpenCvStamp;
    private static uint OpenCvStamp
    {
        get
        {
            var asm = typeof(OpenCvSharp.Cv2).Assembly;
            string v = (asm.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false).FirstOrDefault() as System.Reflection.AssemblyInformationalVersionAttribute)?.InformationalVersion ?? asm.GetName().Version?.ToString() ?? "";
            uint h = 2166136261; foreach (char ch in v) h = (h ^ ch) * 16777619;   // FNV-1a: stable across processes, unlike string.GetHashCode
            return h;
        }
    }
    /// <summary>Upper bound of cached image verdicts (about 150 bytes each); least recently used rows go first.</summary>
    public const int MaxCachedVerdicts = 1_000_000;
    const int VerdictFlushBatch = 256;
    /// <summary>Largest picture file read into memory once by <see cref="Extract"/> (per worker; larger files are decoded twice from disk as in 5.1.3).</summary>
    public const long ReadOnceLimit = 64L << 20;

    public FeatureResult? Extract(AnalysisInput input, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            // 5.2: the file is read from disk ONCE and both decodes (128 px for the hashes, 320 px for the local-feature signature) run from memory; 5.1.3 read it twice.
            // Same decoder, same bytes in, same output (pinned by ImageReadOnceTests). Files above 64 MB keep the two-read path.
            // hard-disk friendly: only the read holds the gate; a file over the limit is decoded from disk while holding it (two reads, as in 5.1.3)
            var gate = input.FileReadGate;
            gate?.Wait(ct);
            MemoryStream? mem = null; System.Windows.Media.Imaging.BitmapSource? bmp; ImageHeader hdr = default; byte[]? orb = null, orbFlip = null;
            try
            {
                mem = WicDecoder.ReadAll(input.File.Path, ReadOnceLimit);
                if (mem == null)
                {
                    bmp = WicDecoder.Load(input.File.Path, h => (Math.Clamp(h.Width, 64, 128), Math.Clamp(h.Height, 64, 128)), out hdr);
                    if (bmp != null) { try { (orb, orbFlip) = GeometricVerifier.Signatures(input.File.Path); } catch { } }
                }
                else bmp = null;
            }
            finally { gate?.Release(); }
            using var _ = mem;
            if (mem != null) bmp = WicDecoder.Load(mem, h => (Math.Clamp(h.Width, 64, 128), Math.Clamp(h.Height, 64, 128)), out hdr);
            if (bmp == null) return null;
            ct.ThrowIfCancellationRequested();
            var bgra = WicDecoder.ToBgra(bmp, out int w, out int h2);
            var f = ImageHashing.Compute(bgra, w, h2, hdr.Width, hdr.Height);
            if (!f.Flat)    // local features: candidate retrieval for rotations / heavy crops
            {
                if (mem != null) { try { (f.Orb, f.OrbFlip) = GeometricVerifier.Signatures(mem); } catch { } }
                else if (orb != null) (f.Orb, f.OrbFlip) = (orb, orbFlip!);
            }
            return new FeatureResult(f.Serialize(), new FileMeta(hdr.Width, hdr.Height, Format: $"{hdr.Format} {hdr.Width}x{hdr.Height}"));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { input.Log.Warn($"image extract failed: {input.File.Path}: {ex.GetType().Name}"); return null; }
    }

    /// <summary>Diagnostics of the last Match call (candidate counts and stage times); read by the accuracy harness.</summary>
    public static string LastMatchStats { get; private set; } = "";

    private static bool IsIdOrdered(IReadOnlyList<FeatureItem> items) { for (int i = 1; i < items.Count; i++) if (items[i].FileId < items[i - 1].FileId) return false; return true; }

    private readonly record struct Cand(long A, long B, int Kind, int Orient, int Dist, int IA, int IB, int K, int J);

    private sealed class Local(OrbLsh.Scratch? scratch)
    {
        public readonly List<int> Hits = new(); public readonly List<Cand> Out = new(); public readonly OrbLsh.Scratch? Scratch = scratch;
        /// <summary>The hits of one tier for the current picture: the best (distance, orientation or window) per other picture.</summary>
        public readonly Dictionary<int, (int Dist, int Detail, int Orient)> Near = new();
        public void Note(int j, int dist, int detail, int orient)
        {
            if (!Near.TryGetValue(j, out var cur) || (dist, detail, orient).CompareTo(cur) < 0) Near[j] = (dist, detail, orient);
        }
    }

    /// <summary>The pictures of <see cref="Local.Near"/> that become candidates: all of them up to <see cref="MaxNeighbours"/>. The picture a reference search is about always stays.</summary>
    private static IEnumerable<(int J, int Dist, int Orient)> Nearest(Local loc, List<FeatureItem> recs, long? focus, int k)
    {
        if (loc.Near.Count <= MaxNeighbours || recs[k].FileId == focus) return loc.Near.Select(x => (x.Key, x.Value.Dist, x.Value.Orient));
        var all = loc.Near.Select(x => (Other: recs[x.Key].FileId == focus ? 0 : 1, x.Value.Dist, x.Value.Detail, J: x.Key, x.Value.Orient)).ToList();
        all.Sort();
        const int near = MaxNeighbours - SharedNeighbours;
        return all.Take(near).Concat(all.Skip(near).OrderBy(x => x.J).Take(SharedNeighbours)).Select(x => (x.J, x.Dist, x.Orient));
    }

    public IReadOnlyList<SimilarPair> Match(IReadOnlyList<FeatureItem> items, MatchContext ctx, CancellationToken ct)
    {
        var s = ctx.Settings;
        ctx.BeginPhase?.Invoke(0, items.Count);
        int R = Math.Clamp(s.ImageMaxHamming, 0, 32);
        int Ro = Math.Max(0, R - 2);                 // orientation queries slightly stricter (8 orientations = 8x the chance of a chance hit)
        int Rc = Math.Min(R + 2, 32);                // crop windows are grid-aligned only approximately, so they need more slack

        // Everything below is index based (which side of a pair queries, ranking ties, the nominee caps). Work in file-id order, so that the order in which the scan
        // happened to enumerate the folders (parallel walkers) can never change a candidate, a verdict or its direction.
        if (!IsIdOrdered(items)) items = items.OrderBy(x => x.FileId).ToList();
        var feats = new List<ImageFeatures>(items.Count); var recs = new List<FeatureItem>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            if ((i & 1023) == 0) ct.ThrowIfCancellationRequested();
            var f = ImageFeatures.Parse(items[i].Data);
            if (f == null || f.Flat) continue;
            feats.Add(f); recs.Add(items[i]);
        }
        int n = feats.Count;
        if (n < 2) { ctx.Progress?.Report(1); return Array.Empty<SimilarPair>(); }

        bool geo = s.GeometricVerification;
        int Rw = geo ? Math.Max(R, 16) : R;           // wide tier: candidates only, the geometry decides
        int Rcw = geo ? Math.Max(Rc, 14) : Rc;
        var index = new HammingIndex(feats.Select(f => f.P[0]).ToArray(), Rw);
        bool crops = s.DetectCrops, rots = s.DetectRotationsAndMirrors;
        HammingIndex? widx = null; int[] wOwner = Array.Empty<int>(), wSlot = Array.Empty<int>();
        if (crops)
        {
            var wh = new List<ulong>(); var ow = new List<int>(); var sl = new List<int>();
            for (int i = 0; i < n; i++)
                for (int w = 0; w < ImageFeatures.WindowCount; w++)
                    if (feats[i].WindowValid(w)) { wh.Add(feats[i].WinP[w]); ow.Add(i); sl.Add(w); }
            wOwner = ow.ToArray(); wSlot = sl.ToArray();
            widx = new HammingIndex(wh.ToArray(), Rcw);
        }

        OrbLsh? lsh = geo ? new OrbLsh(feats.Select(f => f.OrbCount >= 12 ? f.Orb : null).ToArray()) : null;
        var swAll = System.Diagnostics.Stopwatch.StartNew();
        var all = new List<Cand>();
        long done = 0; int lastPct = -1;
        var opts = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1) };
        Parallel.ForEach(System.Collections.Concurrent.Partitioner.Create(0, n, 64), opts, () => new Local(lsh == null ? null : new OrbLsh.Scratch(n)), (range, _, loc) =>
        {
            for (int k = range.Item1; k < range.Item2; k++)
            {
                var fk = feats[k];
                // 1. same orientation
                loc.Hits.Clear(); loc.Near.Clear(); index.Query(fk.P[0], R, loc.Hits);
                foreach (int j in loc.Hits)
                {
                    if (j == k || SameBytes(recs[k], recs[j])) continue;
                    var fj = feats[j]; int p = ImageFeatures.Hamming(fk.P[0], fj.P[0]);
                    int dh = ImageFeatures.Hamming(fk.D[0], fj.D[0]), ah = ImageFeatures.Hamming(fk.AHash, fj.AHash), wh = ImageFeatures.Hamming(fk.WHash, fj.WHash);
                    if (dh > R + 4) continue;
                    if (ah > R + 12 || wh > R + 12) continue;
                    if (p * 2 > R && ImageHashing.ColorDistance(fk.Color, fj.Color, 0) > ColorLimit) continue;
                    loc.Note(j, p, dh + ah + wh, 0);
                }
                // the lower index is always the query side (what TryReuse assumes), whichever of the two found the other
                foreach (var (j, p, _) in Nearest(loc, recs, ctx.FocusFileId, k)) loc.Out.Add(Make(recs, Math.Min(k, j), Math.Max(k, j), 0, 0, p));
                // 2. rotated / mirrored: k transformed by o ~ j
                if (rots)
                {
                    loc.Near.Clear();
                    for (int o = 1; o < ImageFeatures.Orientations; o++)
                    {
                        loc.Hits.Clear(); index.Query(fk.P[o], Ro, loc.Hits);
                        foreach (int j in loc.Hits)
                        {
                            if (j == k || SameBytes(recs[k], recs[j])) continue;
                            var fj = feats[j]; int p = ImageFeatures.Hamming(fk.P[o], fj.P[0]);
                            if (ImageFeatures.Hamming(fk.D[o], fj.D[0]) > Ro + 4) continue;
                            if (p * 2 > Ro && ImageHashing.ColorDistance(fk.Color, fj.Color, o) > ColorLimit) continue;
                            loc.Note(j, p, 0, o);
                        }
                    }
                    foreach (var (j, p, o) in Nearest(loc, recs, ctx.FocusFileId, k)) loc.Out.Add(Make(recs, k, j, 1, o, p));
                }
                // 3. k is a crop: its full-image hash matches a window of image j
                if (widx != null)
                {
                    loc.Hits.Clear(); loc.Near.Clear(); widx.Query(fk.P[0], Rc, loc.Hits);
                    foreach (int wpos in loc.Hits)
                    {
                        int j = wOwner[wpos];
                        if (j == k || SameBytes(recs[k], recs[j])) continue;
                        var fj = feats[j]; int slot = wSlot[wpos];
                        if (ImageFeatures.Hamming(fk.D[0], fj.WinD[slot]) > Rc + 4) continue;
                        if (!SimilarAspect(fk, fj)) continue;   // windows keep the owner's aspect ratio
                        loc.Note(j, ImageFeatures.Hamming(fk.P[0], fj.WinP[slot]), 0, slot);
                    }
                    foreach (var (j, p, slot) in Nearest(loc, recs, ctx.FocusFileId, k)) loc.Out.Add(Make(recs, k, j, 2, slot, p));
                }
                // 4. wide tier (geometric verification only): looser hash radius, plus local-feature retrieval for rotations / heavy crops / partial overlaps
                if (geo)
                {
                    if (lsh != null)
                    {
                        lsh.Query(k, loc.Scratch!, loc.Hits);
                        var found = new HashSet<int>(loc.Hits);
                        if (fk.OrbFlipCount >= 12) { lsh.Query(k, loc.Scratch!, loc.Hits, fk.OrbFlip); foreach (int j in loc.Hits) found.Add(j); }   // mirrored copies
                        // strongest evidence first, at most VerifyCap per picture: in a library full of look-alikes (bursts, forwarded copies) every
                        // nominee is a real neighbour, and verifying all of them takes hours (measured on 18,000 photos: 1.1 million pairs)
                        var ranked = new List<(int Sig, int J)>();
                        foreach (int j in found)
                        {
                            if (SameBytes(recs[k], recs[j])) continue;
                            int sig = Math.Max(OrbLsh.SigMatches(fk.Orb, feats[j].Orb), fk.OrbFlipCount >= 12 ? OrbLsh.SigMatches(fk.OrbFlip, feats[j].Orb) : 0);
                            if (sig >= OrbLsh.SigGate) ranked.Add((sig, j));
                        }
                        if (ranked.Count > OrbLsh.VerifyCap) { ranked.Sort((x, y) => y.Sig.CompareTo(x.Sig)); ranked.RemoveRange(OrbLsh.VerifyCap, ranked.Count - OrbLsh.VerifyCap); }
                        foreach (var (_, j) in ranked) loc.Out.Add(Make(recs, k, j, 3, 0, 32));
                    }
                    loc.Hits.Clear(); loc.Near.Clear(); index.Query(fk.P[0], Rw, loc.Hits);
                    foreach (int j in loc.Hits)
                    {
                        if (j == k || SameBytes(recs[k], recs[j])) continue;
                        var fj = feats[j]; int p = ImageFeatures.Hamming(fk.P[0], fj.P[0]);
                        if (p <= R) continue;                                   // already a standard candidate
                        int dh = ImageFeatures.Hamming(fk.D[0], fj.D[0]);
                        if (dh > Rw + 8) continue;
                        loc.Note(j, p, dh, 1);
                    }
                    foreach (var (j, p, _) in Nearest(loc, recs, ctx.FocusFileId, k)) loc.Out.Add(Make(recs, Math.Min(k, j), Math.Max(k, j), 3, 1, p));
                    if (widx != null)
                    {
                        loc.Hits.Clear(); widx.Query(fk.P[0], Rcw, loc.Hits);
                        // a loose window-hash radius matches thousands of windows in a big library; keep the candidates the local features also support
                        // (pictures without usable features are ranked by hash distance alone), strongest first, at most VerifyCap per picture
                        var win = new Dictionary<int, int>();
                        foreach (int wpos in loc.Hits)
                        {
                            int j = wOwner[wpos];
                            if (j == k || SameBytes(recs[k], recs[j])) continue;
                            int dist = ImageFeatures.Hamming(fk.P[0], feats[j].WinP[wSlot[wpos]]);
                            if (dist <= Rc) continue;
                            if (!win.TryGetValue(j, out var cur) || dist < cur) win[j] = dist;
                        }
                        var rankedW = new List<(int Sig, int Dist, int J)>();
                        foreach (var (j, dist) in win)
                        {
                            bool haveSig = fk.OrbCount >= 12 && feats[j].OrbCount >= 12;
                            int sig = haveSig ? OrbLsh.SigMatches(fk.Orb, feats[j].Orb) : 0;
                            if (!haveSig || sig >= OrbLsh.SigGate) rankedW.Add((sig, dist, j));
                        }
                        rankedW.Sort((x, y) => x.Sig != y.Sig ? y.Sig.CompareTo(x.Sig) : x.Dist.CompareTo(y.Dist));
                        for (int r = 0; r < Math.Min(rankedW.Count, OrbLsh.VerifyCap); r++) loc.Out.Add(Make(recs, k, rankedW[r].J, 3, 2, rankedW[r].Dist));
                    }
                }
            }
            long d = Interlocked.Add(ref done, range.Item2 - range.Item1);
            int pct = (int)(d * 100 / n);
            if (ctx.Progress != null && pct != Volatile.Read(ref lastPct)) { Volatile.Write(ref lastPct, pct); ctx.Progress.Report(pct / 100.0); }
            return loc;
        }, loc => { lock (all) all.AddRange(loc.Out); });
        ct.ThrowIfCancellationRequested();

        // best candidate per unordered pair: same-orientation > rotation/mirror > crop, then smaller distance
        all.Sort((x, y) =>
        {
            int c = x.A.CompareTo(y.A); if (c != 0) return c;
            c = x.B.CompareTo(y.B); if (c != 0) return c;
            c = x.Kind.CompareTo(y.Kind); if (c != 0) return c;
            c = x.Dist.CompareTo(y.Dist); if (c != 0) return c;
            c = x.Orient.CompareTo(y.Orient); if (c != 0) return c;
            return (x.K == x.IA).CompareTo(y.K == y.IA);   // last tie-break: the same pair found from both sides must always pick the same side (the sort is unstable and threads add candidates in any order), or two scans of the same files could verify the same pair in opposite directions
        });
        long tHash = swAll.ElapsedMilliseconds;
        var uniq = new List<Cand>();
        for (int i = 0; i < all.Count; i++)
            if ((i == 0 || all[i - 1].A != all[i].A || all[i - 1].B != all[i].B) && (ctx.FocusFileId is not long fid || all[i].A == fid || all[i].B == fid)) uniq.Add(all[i]);

        // stage 2: hashes only nominate candidates; the pixels decide (ImageVerifier), and where the plain pixel comparison fails the
        // geometry decides (local features + RANSAC + aligned-pixel check, GeometricVerifier). Wide-tier candidates go straight to geometry.
        var ver = new (Verification? V, bool ViaCrop)[uniq.Count];
        var geoRes = new GeoResult?[uniq.Count];
        var geoUnavailable = new bool[uniq.Count];
        using var thumbs = new ThumbCache(ctx.FileReadGate);
        ctx.BeginPhase?.Invoke(1, uniq.Count);
        ctx.Log.Info($"images: {n} unique, {uniq.Count} candidate pairs to verify (hash std {uniq.Count(c => c.Kind < 3)}, wide/lsh {uniq.Count(c => c.Kind == 3)}: lsh {uniq.Count(c => c.Kind == 3 && c.Orient == 0)}, wide hash {uniq.Count(c => c.Kind == 3 && c.Orient == 1)}, wide crop-window {uniq.Count(c => c.Kind == 3 && c.Orient == 2)}); candidate stage {tHash} ms");
        long verified = 0; int lastVPct = -1;

        // verdict cache: a pair whose two files are unchanged and whose check is identical is not verified again (the result is what a fresh check gives)
        var store = ctx.Verdicts;
        int mode = (s.VerifyImages ? 1 : 0) | (geo ? 2 : 0);
        Dictionary<(long A, long B), byte[]>? known = null;
        if (store != null && s.VerifyImages && GeometricVerifier.Detector == "orb" && uniq.Count > 0)
        {
            try
            {
                var wanted = new Dictionary<(long A, long B), (FileStamp A, FileStamp B)>(uniq.Count);
                foreach (var u in uniq) if (Stamp(recs[u.IA].File) is { } wa && Stamp(recs[u.IB].File) is { } wb) wanted[(u.A, u.B)] = (wa, wb);
                known = store.Load(Kind, VerdictEngine, wanted);   // the store compares both stamps with the files' current ones and returns only rows that are still valid
            }
            catch (Exception ex) { ctx.Log.Warn($"images: verdict cache unavailable ({ex.GetType().Name}: {ex.Message}); verifying every pair"); }
        }
        var reused = new bool[uniq.Count];
        var fresh = new System.Collections.Concurrent.ConcurrentQueue<PairVerdictRow>();
        long stored = 0;
        void FlushFresh()
        {
            var rows = new List<PairVerdictRow>();
            while (fresh.TryDequeue(out var r)) rows.Add(r);
            if (rows.Count == 0) return;
            try { store!.Put(Kind, VerdictEngine, rows); Interlocked.Add(ref stored, rows.Count); }
            catch (Exception ex) { ctx.Log.Warn($"images: could not save {rows.Count} verdicts ({ex.GetType().Name}: {ex.Message})"); }
        }

        var shared = new SharedFeatures(ctx.SharedFeatureBytes);
        int cvThreads = OpenCvSharp.Cv2.GetNumThreads();
        OpenCvSharp.Cv2.SetNumThreads(1);   // the loop below already runs one worker per core; OpenCV's own thread pool on top of it only oversubscribes the CPU
        try {
        if (uniq.Count > 0)
        Parallel.ForEach(System.Collections.Concurrent.Partitioner.Create(0, uniq.Count, 16),
            new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = opts.MaxDegreeOfParallelism },
            () => new FeatCache(ctx.FileReadGate, shared), (range, _, fc) =>
            {
                ctx.WaitIfPaused?.Invoke();       // 5.1.3: Pause also holds the verification step (it reads pictures again)
                for (int i = range.Item1; i < range.Item2; i++)
                {
                    var c = uniq[i];
                    if (known != null && TryReuse(known, c, mode) is { } rv)
                    {
                        ver[i] = (rv.Pixel, rv.ViaCrop); geoRes[i] = rv.Geo; geoUnavailable[i] = rv.GeoUnavailable; reused[i] = true;
                        continue;
                    }
                    if (c.Kind < 3)
                        ver[i] = s.VerifyImages ? VerifyPair(c, recs, thumbs, SimilarAspect(feats[c.IA], feats[c.IB]), KIsSmaller(feats, recs, c))
                                                : (new Verification(true, 0, 0, 0, 0), false);
                    // a pixel match is final only when it is very strong (re-saved / resized copies); everything weaker, e.g. sparse screens that
                    // share a layout, must also pass the geometry. If the picture has no usable local features the pixel verdict stands.
                    bool geoStable = true;   // "no usable features" is a property of the pictures; "could not be read" is not and is never cached
                    if (geo && ver[i].V is not { Verified: true, Agreement: >= StrongAgreement, Structure: >= StrongStructure })
                    {
                        ct.ThrowIfCancellationRequested();
                        var fa = fc.Get(recs[c.IA].File.Path, out bool ra); var fb = fc.Get(recs[c.IB].File.Path, out bool rb);
                        if (fa != null && fb != null) geoRes[i] = GeometricVerifier.CompareBoth(fa, fb);
                        else { geoUnavailable[i] = true; geoStable = ra && rb; }
                    }
                    // only a verdict that is complete and not caused by a failure to read a file is kept (an unreadable image is re-checked next time)
                    if (known != null && geoStable && !(c.Kind < 3 && ver[i].V == null) && Stamp(recs[c.IA].File) is { } sa && Stamp(recs[c.IB].File) is { } sb)
                    {
                        fresh.Enqueue(new PairVerdictRow(c.A, c.B, sa, sb,
                            new ImageVerdict(mode, c.Kind, c.Kind == 3 ? 0 : c.Orient, c.Kind is 0 or 3 || c.K == c.IA, ver[i].V, ver[i].ViaCrop, geoRes[i], geoUnavailable[i]).Serialize()));
                        if (fresh.Count >= VerdictFlushBatch) FlushFresh();
                    }
                }
                if (ctx.Progress != null)
                {
                    long vd = Interlocked.Add(ref verified, range.Item2 - range.Item1); int vp = (int)(vd * 100 / uniq.Count);
                    if (vp != Volatile.Read(ref lastVPct)) { Volatile.Write(ref lastVPct, vp); ctx.Progress.Report(vp / 100.0); }
                }
                return fc;
            }, fc => fc.Dispose());
        }
        finally
        {
            OpenCvSharp.Cv2.SetNumThreads(cvThreads);
            if (known != null) FlushFresh();   // verdicts that were finished are kept even when the scan is cancelled; a pair interrupted midway never reaches the queue
        }
        ct.ThrowIfCancellationRequested();
        if (known != null)
        {
            try { store!.Maintain(Kind, VerdictEngine, Enumerable.Range(0, uniq.Count).Where(i => reused[i]).Select(i => (uniq[i].A, uniq[i].B)).ToList(), MaxCachedVerdicts); }
            catch (Exception ex) { ctx.Log.Warn($"images: verdict cache maintenance failed ({ex.GetType().Name}: {ex.Message})"); }
            ctx.Log.Info($"images: verdict cache: {reused.Count(x => x)} of {uniq.Count} pairs reused, {Interlocked.Read(ref stored)} new verdicts saved");
        }

        var result = new List<SimilarPair>();
        for (int i = 0; i < uniq.Count; i++)
        {
            var c = uniq[i]; var v = ver[i].V; var g = geoRes[i];
            string how = c.Kind == 2 ? "pHash+dHash (crop window)" : "pHash+dHash";
            bool pixelFinal = v is { Verified: true } pv && (!geo || geoUnavailable[i] || (pv.Agreement >= StrongAgreement && pv.Structure >= StrongStructure));
            if (pixelFinal && ver[i].ViaCrop && !crops) continue;
            if (pixelFinal)
                result.Add(new SimilarPair(c.A, c.B, 1.0 - c.Dist / 64.0, ver[i].ViaCrop ? RelCropped : Relation(c, feats[c.IA], feats[c.IB], crops), $"{(ver[i].ViaCrop ? "pHash+dHash (crop alignment)" : how)}, verified: {v.Value.Describe()}"));
            else if (g is { Verified: true } gv)
            {
                var rel = GeoRelation(gv);
                // the user's switches apply to the geometric tier as well: no rotations / mirrors / crops reported when they are off
                if ((rel is RelRotated or RelMirrored || (gv.Mirrored && !rots)) && !rots) continue;
                if (rel is RelCropped or RelPartial && !crops) continue;
                result.Add(new SimilarPair(c.A, c.B, Math.Min(1.0, Math.Max(gv.Agreement, gv.Structure)), rel, $"local features + RANSAC (geometry), verified: {gv.Describe()}"));
            }
            else if (c.Kind < 3)   // hash-close but the pictures do not match (or could not be checked): a look-alike, never a confirmed copy
                result.Add(new SimilarPair(c.A, c.B, 1.0 - c.Dist / 64.0, RelSimilar,
                    v is { } nv ? $"{how}, NOT verified: {nv.Describe()}{(g is { Matches: > 0 } gg ? "; geometry: " + gg.Describe() : "")}" : $"{how}, not verified (image could not be re-read)"));
            // wide-tier candidates that fail geometry are dropped: nothing about them is worth showing
        }
        // pictures that look alike but were taken at different moments (EXIF capture time) are different photographs: no duplicate claim, they stay as look-alikes for review
        CaptureTime.Reset(); var pathOf = items.ToDictionary(x => x.FileId, x => x.File.Path); int demoted = 0;
        for (int i = 0; i < result.Count; i++)
        {
            var r = result[i]; if (r.Relation == RelSimilar) continue; string why;
            if (CaptureTime.DifferentMoments(pathOf[r.A], pathOf[r.B], out why) || CaptureTime.DifferentBurstFrames(pathOf[r.A], pathOf[r.B], out why)) { result[i] = r with { Relation = RelSimilar, Method = r.Method + "; NOT confirmed: " + why }; demoted++; }
        }
        if (demoted > 0) ctx.Log.Info($"images: {demoted} look-alike pair(s) were taken at different moments (EXIF) and are not reported as copies");
        LastMatchStats = $"images {n}; candidates {uniq.Count} (hash std {uniq.Count(c => c.Kind < 3)}, wide/lsh {uniq.Count(c => c.Kind == 3)}: lsh {uniq.Count(c => c.Kind == 3 && c.Orient == 0)}, wide hash {uniq.Count(c => c.Kind == 3 && c.Orient == 1)}, wide crop-window {uniq.Count(c => c.Kind == 3 && c.Orient == 2)}); pixel stage + geometry {swAll.ElapsedMilliseconds - tHash} ms (hash stage {tHash} ms); geometry runs {geoRes.Count(g => g != null)}, geometry verified {geoRes.Count(g => g is { Verified: true })}; no-feature fallbacks {geoUnavailable.Count(x => x)}; verdicts reused {reused.Count(x => x)}, saved {Interlocked.Read(ref stored)}";
        ctx.Progress?.Report(1);
        return result;
    }

    private static FileStamp? Stamp(FileRecord f) => f.QuickHash == null ? null : new FileStamp(f.Size, f.ModifiedUtc.Ticks, f.QuickHash);

    /// <summary>The stored verdict for this candidate if it is still valid: both files unchanged and the check (settings, candidate kind, orientation, query side) identical.</summary>
    private static ImageVerdict? TryReuse(Dictionary<(long A, long B), byte[]> known, Cand c, int mode)
    {
        if (!known.TryGetValue((c.A, c.B), out var payload)) return null;   // the store already checked both files' stamps
        var v = ImageVerdict.Parse(payload);
        if (v == null || v.Mode != mode || v.Kind != c.Kind) return null;
        // wide-tier candidates all go straight to geometry (orientation and query side are irrelevant); ordinary candidates are always checked with the
        // lower file id as the query side (Match works in id order), so only rotation / mirror (orientation) and crop-window candidates depend on direction
        if (c.Kind is 1 or 2 && (v.Orient != c.Orient || v.KIsA != (c.K == c.IA))) return null;
        if (c.Kind == 0 && v.Orient != 0) return null;
        return v;
    }

    /// <summary>Is the query side the smaller picture? Equal areas are decided by file id (never by enumeration order).</summary>
    private static bool KIsSmaller(List<ImageFeatures> feats, List<FeatureItem> recs, Cand c)
    {
        long ak = (long)feats[c.K].Width * feats[c.K].Height, aj = (long)feats[c.J].Width * feats[c.J].Height;
        return ak != aj ? ak < aj : recs[c.K].FileId < recs[c.J].FileId;
    }

    /// <summary>
    /// 5.2: feature sets shared by all verification threads, least recently used dropped first, bounded in bytes. Measured (readsim, 2,130 real photographs with 15,862 candidate pairs):
    /// picture reads in verification fall from 7.39x to 1.94x the pictures' bytes at 128 MB. Entries are immutable snapshots; each thread rebuilds its own Features from one.
    /// </summary>
    private sealed class SharedFeatures(long budget)
    {
        private readonly object _gate = new();
        private readonly LinkedList<(string Path, GeometricVerifier.Snapshot? S, bool Readable, long Bytes)> _l = new();
        private readonly Dictionary<string, LinkedListNode<(string Path, GeometricVerifier.Snapshot? S, bool Readable, long Bytes)>> _m = new(StringComparer.OrdinalIgnoreCase);
        private long _used;
        public bool TryGet(string path, out GeometricVerifier.Snapshot? s, out bool readable)
        {
            lock (_gate)
            {
                if (_m.TryGetValue(path, out var n)) { _l.Remove(n); _l.AddFirst(n); s = n.Value.S; readable = n.Value.Readable; return true; }
                s = null; readable = false; return false;
            }
        }
        public void Put(string path, GeometricVerifier.Snapshot? s, bool readable)
        {
            if (budget <= 0 || !readable) return;                // a read failure is never cached (the next pair tries again, as before)
            long bytes = (s?.Bytes ?? 0) + 256;
            lock (_gate)
            {
                if (_m.ContainsKey(path)) return;
                _m[path] = _l.AddFirst((path, s, readable, bytes)); _used += bytes;
                while (_used > budget && _l.Last != null) { var x = _l.Last.Value; _used -= x.Bytes; _m.Remove(x.Path); _l.RemoveLast(); }
            }
        }
    }

    /// <summary>Per-thread, small LRU of ORB feature sets (native memory, so owned by exactly one thread and disposed on eviction); misses go to the shared snapshots before the file.</summary>
    private sealed class FeatCache(SemaphoreSlim? readGate, SharedFeatures shared) : IDisposable
    {
        private const int Cap = 24;
        private readonly LinkedList<(string Path, GeometricVerifier.Features? F, bool Readable)> _l = new();
        /// <param name="readable">False when the picture could not be decoded (a null result is then a failure, not "too few features").</param>
        public GeometricVerifier.Features? Get(string path, out bool readable)
        {
            for (var n = _l.First; n != null; n = n.Next)
                if (string.Equals(n.Value.Path, path, StringComparison.OrdinalIgnoreCase)) { _l.Remove(n); _l.AddFirst(n); readable = n.Value.Readable; return n.Value.F; }
            GeometricVerifier.Features? f = null; bool ok = false;
            if (shared.TryGet(path, out var snap, out ok)) f = snap == null ? null : GeometricVerifier.FromSnapshot(snap);
            else
            {
                try { f = ReadThenDecode(readGate, path, m => GeometricVerifier.Extract(m, out ok), () => GeometricVerifier.Extract(path, out ok)); } catch { ok = false; }   // hard-disk friendly: one picture read at a time, decoded in parallel
                shared.Put(path, f == null ? null : GeometricVerifier.Snap(f), ok);
            }
            _l.AddFirst((path, f, ok));
            if (_l.Count > Cap) { _l.Last!.Value.F?.Dispose(); _l.RemoveLast(); }
            readable = ok;
            return f;
        }
        public void Dispose() { foreach (var e in _l) e.F?.Dispose(); _l.Clear(); }
    }

    private static string GeoRelation(GeoResult g)
    {
        if (g.Model == "perspective") return RelPerspective;
        if (g.Mirrored) return RelMirrored;
        double r = Math.Abs(g.RotationDeg);
        if (r >= 2 && r <= 358) return RelRotated;
        if (g.Overlap < 0.40) return RelPartial;
        if (g.Overlap < 0.88) return RelCropped;
        return RelRecompressed;
    }

    /// <summary>
    /// 5.2: with a read gate (hard-disk friendly) only the read of the file holds it: the bytes come into memory under the gate and are decoded after it was released, so pictures are still
    /// read one at a time while decoding runs on every verification thread. Without a gate, or for a file over <see cref="ReadOnceLimit"/>, the decode reads the file directly (gated as a whole).
    /// Decoding from memory gives the same pixels as decoding from the file (ImageReadOnceTests).
    /// </summary>
    private static T ReadThenDecode<T>(SemaphoreSlim? gate, string path, Func<Stream, T> fromMemory, Func<T> fromFile)
    {
        if (gate == null) return fromFile();
        MemoryStream? mem;
        gate.Wait();
        try { mem = WicDecoder.ReadAll(path, ReadOnceLimit); if (mem == null) return fromFile(); }
        finally { gate.Release(); }
        using (mem) return fromMemory(mem);
    }

    private const double StrongAgreement = 0.93, StrongStructure = 0.88;
    private const int MaxThumbs = 3000;

    /// <summary>Decoded working images (same decode as Extract) for the verification stage; bounded, cleared when full.</summary>
    private sealed class ThumbCache(SemaphoreSlim? readGate) : IDisposable
    {
        public readonly record struct Thumb(byte[] Gray, int W, int H);
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Thumb?> _m = new(StringComparer.OrdinalIgnoreCase);
        public Thumb? Get(string path)
        {
            if (_m.TryGetValue(path, out var t)) return t;
            t = ReadThenDecode(readGate, path, Load, () => Load(path));   // hard-disk friendly: one picture read at a time, decoded in parallel
            if (_m.Count >= MaxThumbs) _m.Clear();   // ponytail: crude bound, switch to LRU if verification thrashes
            _m[path] = t;
            return t;
        }
        private static Thumb? Load(string path) => Load(WicDecoder.Load(path, h => (Math.Clamp(h.Width, 64, 128), Math.Clamp(h.Height, 64, 128)), out _));
        private static Thumb? Load(Stream file) => Load(WicDecoder.Load(file, h => (Math.Clamp(h.Width, 64, 128), Math.Clamp(h.Height, 64, 128)), out _));
        private static Thumb? Load(System.Windows.Media.Imaging.BitmapSource? bmp)
        {
            try
            {
                if (bmp == null) return null;
                var bgra = WicDecoder.ToBgra(bmp, out int w, out int h);
                var g = ImageHashing.Luma(bgra, w * h);
                var b = new byte[g.Length];
                for (int i = 0; i < b.Length; i++) b[i] = (byte)Math.Clamp(g[i] + 0.5f, 0, 255);
                return new Thumb(b, w, h);
            }
            catch { return null; }
        }
        public void Dispose() => _m.Clear();
    }

    private static float[] Square(ThumbCache.Thumb t, double x0, double y0, double x1, double y1)
    {
        var f = new float[t.Gray.Length];
        for (int i = 0; i < f.Length; i++) f[i] = t.Gray[i];
        return ImageHashing.Resample(f, t.W, t.H, x0, y0, x1, y1, ImageVerifier.Size, ImageVerifier.Size);
    }

    private static (Verification? V, bool ViaCrop) VerifyPair(Cand c, List<FeatureItem> recs, ThumbCache cache, bool aspectClose, bool kSmaller)
    {
        var tk = cache.Get(recs[c.K].File.Path); var tj = cache.Get(recs[c.J].File.Path);
        if (tk is not { } k || tj is not { } j) return (null, false);
        float[] a = Square(k, 0, 0, k.W, k.H);
        if (c.Kind == 2) return (CropSearch(a, j), false);   // k is a crop of j: find where, then verify that window
        var b = Square(j, 0, 0, j.W, j.H);
        if (c.Kind == 1) a = ImageHashing.Orient(a, ImageVerifier.Size, c.Orient);
        var v = ImageVerifier.Compare(a, b);
        if (v.Verified || c.Kind != 0 || !aspectClose) return (v, false);
        // a near-full-size crop is hash-identical to its original, so it arrives here as an "ordinary" pair: try it as a crop (smaller one = the crop)
        var alt = kSmaller ? CropSearch(a, j) : CropSearch(Square(j, 0, 0, j.W, j.H), k);
        // a pair that already failed as a full-image match is only rescued as a crop on clearly stronger evidence (a search over many windows flatters look-alikes)
        return alt is { Verified: true, Agreement: >= 0.92, Structure: >= 0.80 } ? (alt, true) : (v, false);
    }

    /// <summary>
    /// Finds the window of <paramref name="j"/> (same aspect, 55-95% per axis) that best explains the crop <paramref name="a"/>:
    /// coarse global correlation at 32x32 over all positions/scales, then block verification at full size around the best two.
    /// The hash grid only says "some window matched"; it is too coarse to align pixels.
    /// </summary>
    private const int CropSize = 64;
    private static Verification? CropSearch(float[] a, ThumbCache.Thumb j)
    {
        const int C = 32;
        var jf = new float[j.Gray.Length]; for (int i = 0; i < jf.Length; i++) jf[i] = j.Gray[i];
        var a32 = ImageHashing.Resample(a, ImageVerifier.Size, ImageVerifier.Size, 0, 0, ImageVerifier.Size, ImageVerifier.Size, C, C);
        var a64 = ImageHashing.Resample(a, ImageVerifier.Size, ImageVerifier.Size, 0, 0, ImageVerifier.Size, ImageVerifier.Size, CropSize, CropSize);   // a window is upsampled from a thumbnail: compare where both sides are equally sharp
        var cand = new List<(double Score, double X, double Y, double S)>();
        for (double sc = 0.55; sc <= 0.951; sc += 0.05)
            for (double fy = 0; fy <= 1 - sc + 1e-9; fy += 0.05)
                for (double fx = 0; fx <= 1 - sc + 1e-9; fx += 0.05)
                {
                    var w32 = ImageHashing.Resample(jf, j.W, j.H, fx * j.W, fy * j.H, (fx + sc) * j.W, (fy + sc) * j.H, C, C);
                    cand.Add((Zncc(a32, w32), fx, fy, sc));
                }
        Verification? best = null; double bx = 0, by = 0, bs = 0;
        void Try(double fx, double fy, double sc)
        {
            double s2 = Math.Clamp(sc, 0.5, 1), x0 = Math.Clamp(fx, 0, 1 - s2), y0 = Math.Clamp(fy, 0, 1 - s2);
            var b = ImageHashing.Resample(jf, j.W, j.H, x0 * j.W, y0 * j.H, (x0 + s2) * j.W, (y0 + s2) * j.H, CropSize, CropSize);
            var v = ImageVerifier.Compare(a64, b, CropSize);
            if (best is not { } cur || v.Agreement + v.Structure > cur.Agreement + cur.Structure) { best = v; bx = x0; by = y0; bs = s2; }
        }
        foreach (var (_, fx, fy, sc) in cand.OrderByDescending(x => x.Score).Take(2))
            for (int ds = -1; ds <= 1; ds++) for (int dy = -1; dy <= 1; dy++) for (int dx = -1; dx <= 1; dx++)
                Try(fx + dx * 0.025, fy + dy * 0.025, sc + ds * 0.025);
        if (best is { Verified: true, Agreement: >= 0.93 }) return best;
        double cx = bx, cy = by, cs = bs;   // second stage: half-step neighbourhood of the best window
        for (int ds = -1; ds <= 1; ds++) for (int dy = -1; dy <= 1; dy++) for (int dx = -1; dx <= 1; dx++)
            Try(cx + dx * 0.0125, cy + dy * 0.0125, cs + ds * 0.0125);
        return best;
    }

    private static double Zncc(float[] x, float[] y)
    {
        double mx = 0, my = 0; for (int i = 0; i < x.Length; i++) { mx += x[i]; my += y[i]; } mx /= x.Length; my /= x.Length;
        double sxy = 0, sxx = 0, syy = 0;
        for (int i = 0; i < x.Length; i++) { double dx = x[i] - mx, dy = y[i] - my; sxy += dx * dy; sxx += dx * dx; syy += dy * dy; }
        return sxx < 1e-6 || syy < 1e-6 ? 0 : sxy / Math.Sqrt(sxx * syy);
    }

    private static bool SameBytes(FeatureItem a, FeatureItem b) =>
        a.File.Sha256 != null && string.Equals(a.File.Sha256, b.File.Sha256, StringComparison.OrdinalIgnoreCase);

    private static Cand Make(List<FeatureItem> recs, int k, int j, int kind, int orient, int dist)
    {
        long a = recs[k].FileId, b = recs[j].FileId;
        return a < b ? new Cand(a, b, kind, orient, dist, k, j, k, j) : new Cand(b, a, kind, orient, dist, j, k, k, j);
    }

    private static string Relation(Cand c, ImageFeatures fa, ImageFeatures fb, bool crops)
    {
        if (c.Kind == 2) return RelCropped;
        if (c.Kind == 1) return c.Orient >= 4 ? RelMirrored : RelRotated;
        if (fa.Width == fb.Width && fa.Height == fb.Height) return RelRecompressed;
        if (crops)
        {   // a near-full-size crop also matches canonically; call it a crop when a window of the bigger image explains the smaller one clearly better
            var (big, small) = (long)fa.Width * fa.Height >= (long)fb.Width * fb.Height ? (fa, fb) : (fb, fa);
            int best = 64;
            for (int w = 0; w < ImageFeatures.WindowCount; w++) if (big.WindowValid(w)) best = Math.Min(best, ImageFeatures.Hamming(small.P[0], big.WinP[w]));
            if (best + 3 <= c.Dist && SimilarAspect(fa, fb)) return RelCropped;
        }
        return SimilarAspect(fa, fb, 0.03) ? RelResized : RelSimilar;
    }

    private static bool SimilarAspect(ImageFeatures a, ImageFeatures b, double tol = 0.06)
    {
        double ra = (double)a.Width / Math.Max(1, a.Height), rb = (double)b.Width / Math.Max(1, b.Height);
        return Math.Abs(ra - rb) <= tol * Math.Max(ra, rb);
    }
}
