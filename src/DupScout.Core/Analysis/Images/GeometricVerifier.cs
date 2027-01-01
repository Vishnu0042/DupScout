using DupScout.Core.Analysis.Images;
using OpenCvSharp;
using OpenCvSharp.Features2D;

namespace DupScout.Core.Analysis.Images;

/// <summary>Outcome of local-feature matching + geometric verification of one image pair.</summary>
public readonly record struct GeoResult(bool Verified, int Matches, int Inliers, double Overlap, double RotationDeg, double Scale,
    bool Mirrored, string Model, double Agreement, double Structure, int Blocks = 0)
{
    public string Describe() => Matches == 0 ? "no usable local features"
        : $"{Inliers} of {Matches} features agree on one {Model} ({(Mirrored ? "mirrored, " : "")}rotation {RotationDeg:0}°, scale {Scale:0.00}), " +
          $"{Overlap * 100:0}% overlap, pixels agree {Agreement * 100:0}% of {Blocks} detailed blocks (structure {Structure:0.00})";
}

/// <summary>
/// Geometric verification: ORB local features are matched, RANSAC fits one global transform (similarity, or homography for perspective),
/// and the second image is *warped into the first one's frame*; the match is accepted only if the overlap really looks the same pixel-wise.
/// Feature counts alone never decide: many matches on repeated texture or a shared background fail the spatial-spread, transform-sanity
/// and aligned-pixel checks. Handles small rotations, crops, partial overlaps, overlays, mirroring and mild perspective.
/// </summary>
public static class GeometricVerifier
{
    public const int MaxSide = 640;
    const int Aligned = 128;                 // the aligned overlap is compared on this grid (same block test as ImageVerifier)
    const double RatioTest = 0.78;
    const int MinInliersSimilarity = 16, MinInliersHomography = 24;
    const double MinInlierRatio = 0.30;
    const double MinShown = 0.18;            // the overlap must be at least this share of the larger picture (a partial match, not a coincidence)
    const double MinContained = 0.55;        // ... and the smaller picture must lie mostly inside the larger one

    public sealed class Features : IDisposable
    {
        public int W, H;
        public KeyPoint[] Kps = Array.Empty<KeyPoint>();
        public Mat? Desc;
        public Mat? Gray;
        public Features? Flipped;
        byte[]? _raw;
        /// <summary>Raw 32-byte ORB descriptors (row-major), read once from <see cref="Desc"/> for the popcount matcher.</summary>
        public byte[] Raw { get { if (_raw == null) { Desc!.GetArray(out byte[] r); _raw = r; } return _raw; } }
        public void Dispose() { Desc?.Dispose(); Gray?.Dispose(); Flipped?.Dispose(); }
    }

    /// <summary>"orb" (the product), or "sift" / "akaze" for the detector comparison documented in TECHNICAL_DECISIONS.md. Not a user setting.</summary>
    public static string Detector { get; set; } = "orb";
    [ThreadStatic] static Feature2D? _f2d; [ThreadStatic] static string? _f2dMode;
    static Feature2D Orb
    {
        get
        {
            if (_f2d == null || _f2dMode != Detector)
            {
                _f2d?.Dispose(); _f2dMode = Detector;
                _f2d = Detector switch
                {
                    "sift" => SIFT.Create(nFeatures: 1500),
                    "akaze" => AKAZE.Create(),
                    _ => ORB.Create(nFeatures: 1500, scaleFactor: 1.2f, nLevels: 8, edgeThreshold: 15, firstLevel: 0, wtaK: 2, scoreType: ORBScoreType.Harris, patchSize: 31, fastThreshold: 8),
                };
            }
            return _f2d;
        }
    }

    [ThreadStatic] static ORB? _sig;

    /// <summary>
    /// Compact local-feature signature for candidate retrieval: up to 100 strongest ORB descriptors (32 bytes each) of a 320 px version.
    /// Empty when the picture has no texture. Rotation- and crop-tolerant, unlike the global hashes.
    /// </summary>
    public static byte[] Signature(string path) => Signatures(path).Normal;

    /// <summary>Signatures of the picture and of its horizontal mirror (the latter smaller): one decode, two ORB passes.</summary>
    public static (byte[] Normal, byte[] Flipped) Signatures(string path) => Signatures(WicDecoder.Load(path, SignatureSize, out _));

    /// <summary>5.2: the same signatures from a stream holding the file (one disk read serves the analysis step's two decodes).</summary>
    public static (byte[] Normal, byte[] Flipped) Signatures(Stream file) => Signatures(WicDecoder.Load(file, SignatureSize, out _));

    static (int, int) SignatureSize(ImageHeader h)
    {
        double k = Math.Min(1.0, 320.0 / Math.Max(h.Width, h.Height));
        return (Math.Max(32, (int)Math.Round(h.Width * k)), Math.Max(32, (int)Math.Round(h.Height * k)));
    }

    static (byte[] Normal, byte[] Flipped) Signatures(System.Windows.Media.Imaging.BitmapSource? bmp)
    {
        var none = (Array.Empty<byte>(), Array.Empty<byte>());
        if (bmp == null) return none;
        var bgra = WicDecoder.ToBgra(bmp, out int w, out int h);
        var luma = ImageHashing.Luma(bgra, w * h);
        var g = new byte[luma.Length];
        for (int i = 0; i < g.Length; i++) g[i] = (byte)Math.Clamp(luma[i] + 0.5f, 0, 255);
        using var gray = Mat.FromPixelData(h, w, MatType.CV_8UC1, g);
        _sig ??= ORB.Create(nFeatures: 100, scaleFactor: 1.2f, nLevels: 6, edgeThreshold: 15, firstLevel: 0, wtaK: 2, scoreType: ORBScoreType.Harris, patchSize: 31, fastThreshold: 10);
        byte[] Run(Mat m, int max)
        {
            using var desc = new Mat();
            _sig!.DetectAndCompute(m, null, out KeyPoint[] kps, desc);
            if (kps.Length < 12 || desc.Empty()) return Array.Empty<byte>();
            desc.GetArray(out byte[] raw);
            return raw.Length > max * ImageFeatures.OrbBytes ? raw[..(max * ImageFeatures.OrbBytes)] : raw;
        }
        var normal = Run(gray, ImageFeatures.MaxOrb);
        if (normal.Length == 0) return none;
        using var flipped = new Mat(); Cv2.Flip(gray, flipped, FlipMode.Y);
        return (normal, Run(flipped, ImageFeatures.MaxOrbFlip));
    }

    /// <summary>
    /// 5.2: an immutable copy of a feature set (picture size, keypoints, descriptor bytes, the 640-px gray picture) that several verification threads can share. A worker turns it back into
    /// its own <see cref="Features"/> with <see cref="FromSnapshot"/>: the same numbers, so the same verdicts, without reading, decoding or detecting again.
    /// </summary>
    public sealed record Snapshot(int W, int H, KeyPoint[] Kps, byte[] Desc, int DescRows, int DescCols, MatType DescType, byte[] Gray)
    {
        public long Bytes => Gray.LongLength + Desc.LongLength + Kps.LongLength * 28 + 64;
    }

    public static Snapshot Snap(Features f)
    {
        f.Gray!.GetArray(out byte[] gray);
        using var d = f.Desc!.Clone();                   // a clone is continuous
        var desc = new byte[d.Total() * d.ElemSize()];
        System.Runtime.InteropServices.Marshal.Copy(d.Data, desc, 0, desc.Length);
        return new Snapshot(f.W, f.H, (KeyPoint[])f.Kps.Clone(), desc, f.Desc.Rows, f.Desc.Cols, f.Desc.Type(), gray);
    }

    public static Features FromSnapshot(Snapshot s)
    {
        var f = new Features { W = s.W, H = s.H, Kps = (KeyPoint[])s.Kps.Clone() };
        f.Gray = Mat.FromPixelData(s.H, s.W, MatType.CV_8UC1, s.Gray).Clone();
        f.Desc = new Mat(s.DescRows, s.DescCols, s.DescType);
        System.Runtime.InteropServices.Marshal.Copy(s.Desc, 0, f.Desc.Data, s.Desc.Length);
        return f;
    }

    /// <summary>Decodes (WIC, scaled) and detects features. Null when the image cannot be read or has no texture.</summary>
    public static Features? Extract(string path) => Extract(path, out _);

    /// <param name="readable">True when the picture was decoded: a null result is then the stable "fewer than 12 usable features", not a failure to read the file.</param>
    public static Features? Extract(string path, out bool readable) => Extract(WicDecoder.Load(path, ExtractSize, out _), out readable);

    /// <summary>5.2: the same from a stream holding the file's bytes (hard-disk friendly verification reads under a gate and decodes outside it).</summary>
    public static Features? Extract(Stream file, out bool readable) => Extract(WicDecoder.Load(file, ExtractSize, out _), out readable);

    static (int, int) ExtractSize(ImageHeader h)
    {
        double k = Math.Min(1.0, (double)MaxSide / Math.Max(h.Width, h.Height));
        return (Math.Max(32, (int)Math.Round(h.Width * k)), Math.Max(32, (int)Math.Round(h.Height * k)));
    }

    static Features? Extract(System.Windows.Media.Imaging.BitmapSource? bmp, out bool readable)
    {
        readable = false;
        if (bmp == null) return null;
        readable = true;
        var bgra = WicDecoder.ToBgra(bmp, out int w, out int h);
        var luma = ImageHashing.Luma(bgra, w * h);
        var g = new byte[luma.Length];
        for (int i = 0; i < g.Length; i++) g[i] = (byte)Math.Clamp(luma[i] + 0.5f, 0, 255);
        var gray = Mat.FromPixelData(h, w, MatType.CV_8UC1, g).Clone();
        return Detect(gray, w, h);
    }

    static Features? Detect(Mat gray, int w, int h)
    {
        var f = new Features { W = w, H = h, Gray = gray };
        var desc = new Mat();
        Orb.DetectAndCompute(gray, null, out f.Kps, desc);
        if (f.Kps.Length < 12 || desc.Empty()) { desc.Dispose(); f.Dispose(); return null; }
        f.Desc = desc;
        return f;
    }

    static Features? Flip(Features f)
    {
        if (f.Flipped != null) return f.Flipped;
        var m = new Mat(); Cv2.Flip(f.Gray!, m, FlipMode.Y);
        return f.Flipped = Detect(m, f.W, f.H);
    }

    /// <summary>
    /// 5.2 (VerdictVersion 4): a PERSPECTIVE (homography) match is confirmed only when it also holds with the two pictures swapped. The check is not symmetric (ratio test, which
    /// side is mapped onto which), and the side used to depend on file numbering, i.e. on the timing of the folder walk: measured, the upperside and underside photographs of one moth
    /// were confirmed as a "perspective" copy in 3 of 4 cold scans and rejected in the 4th. The homography is the most flexible model, so it gets the second direction; similarity fits
    /// (resize / rotation / crop) do not: a crop maps into its original but not back, and requiring both directions for all fits cost crop recall and 40 % of the verification time
    /// (measured on photo3 TUNE). A perspective pair that fails the reverse check keeps the forward measurements, unverified.
    /// </summary>
    public static GeoResult CompareBoth(Features a, Features b)
    {
        var ab = Compare(a, b);
        if (!ab.Verified || ab.Model != "perspective") return ab;      // similarity fits (resize, rotation, crop) are left as they were: a crop maps one way only
        return Compare(b, a).Verified ? ab : ab with { Verified = false };
    }

    public static GeoResult Compare(Features a, Features b)
    {
        var best = Try(a, b, false);
        if (best.Verified) return best;
        var fb = Flip(b);
        if (fb != null) { var m = Try(a, fb, true); if (m.Verified || m.Inliers > best.Inliers) best = m; }
        return best;
    }

    /// <summary>
    /// Brute-force Hamming matching of 256-bit ORB descriptors with the ratio test, using hardware popcount (4 x 64-bit XOR + popcount per pair).
    /// Same rule as the OpenCV BFMatcher.KnnMatch(k=2) path it replaces (best distance &lt;= 70 and best &lt; 0.78 x second best), about 8x faster.
    /// </summary>
    static void MatchOrb(Features a, Features b, List<Point2f> src, List<Point2f> dst)
    {
        var qb = b.Raw; var tb = a.Raw; int nq = Math.Min(b.Kps.Length, qb.Length / 32), nt = Math.Min(a.Kps.Length, tb.Length / 32);
        if (nt < 2) return;
        var q = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>(qb.AsSpan(0, nq * 32));
        var t = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>(tb.AsSpan(0, nt * 32));
        for (int i = 0; i < nq; i++)
        {
            ulong q0 = q[i * 4], q1 = q[i * 4 + 1], q2 = q[i * 4 + 2], q3 = q[i * 4 + 3];
            int best = int.MaxValue, second = int.MaxValue, bi = -1;
            for (int j = 0; j < nt; j++)
            {
                int d = System.Numerics.BitOperations.PopCount(q0 ^ t[j * 4]) + System.Numerics.BitOperations.PopCount(q1 ^ t[j * 4 + 1])
                      + System.Numerics.BitOperations.PopCount(q2 ^ t[j * 4 + 2]) + System.Numerics.BitOperations.PopCount(q3 ^ t[j * 4 + 3]);
                if (d < best) { second = best; best = d; bi = j; } else if (d < second) second = d;
            }
            if (best <= 70 && best < RatioTest * second) { src.Add(b.Kps[i].Pt); dst.Add(a.Kps[bi].Pt); }
        }
    }

    static GeoResult Try(Features a, Features b, bool mirrored)
    {
        var src = new List<Point2f>(); var dst = new List<Point2f>();
        if (Detector == "orb") MatchOrb(a, b, src, dst);   // query = b, train = a: transform maps b -> a
        else
        {
            using var bf = new BFMatcher(Detector == "sift" ? NormTypes.L2 : NormTypes.Hamming, false);
            var knn = bf.KnnMatch(b.Desc!, a.Desc!, 2);
            foreach (var m in knn)
                if (m.Length == 2 && m[0].Distance < (Detector == "sift" ? 0.75 : RatioTest) * m[1].Distance)
                { src.Add(b.Kps[m[0].QueryIdx].Pt); dst.Add(a.Kps[m[0].TrainIdx].Pt); }
        }
        int n = src.Count;
        if (n < MinInliersSimilarity) return new GeoResult(false, n, 0, 0, 0, 1, mirrored, "none", 0, 0);

        using var ps = InputArray.Create(src); using var pd = InputArray.Create(dst);
        using var inl = new Mat();
        double thr = 3.0 * Math.Max(a.W, a.H) / 640.0;
        using var sim = Cv2.EstimateAffinePartial2D(ps, pd, inl, RobustEstimationAlgorithms.RANSAC, thr, 3000, 0.995, 10);
        int inSim = sim == null || sim.Empty() ? 0 : Cv2.CountNonZero(inl);
        GeoResult best = new(false, n, inSim, 0, 0, 1, mirrored, "similarity", 0, 0);
        if (inSim >= MinInliersSimilarity && (double)inSim / n >= MinInlierRatio)
        {
            var r = Judge(a, b, sim!, false, n, inSim, inl, src, dst, mirrored);
            if (r.Verified) return r;
            best = r;
        }
        // mild perspective: a homography, held to stricter evidence because it has more freedom to fit coincidences
        // a homography needs at least MinInliersHomography matches to pass, so fewer matches skip the (expensive) fit; 800 iterations are enough for the
        // 30% inlier ratio that is required (log(0.005)/log(1-0.3^4) = about 650), 3000 only made every failing pair 4x slower (measured: 80% of verification time)
        if (n < MinInliersHomography) return best;
        using var inlH = new Mat();
        using var hom = Cv2.FindHomography(ps, pd, HomographyMethods.Ransac, thr * 1.3, inlH, 800, 0.995);
        int inH = hom == null || hom.Empty() ? 0 : Cv2.CountNonZero(inlH);
        if (inH >= MinInliersHomography && (double)inH / n >= MinInlierRatio && inH > inSim)
        {
            var r = Judge(a, b, hom!, true, n, inH, inlH, src, dst, mirrored);
            if (r.Verified || r.Inliers > best.Inliers) best = r;
        }
        return best;
    }

    static GeoResult Judge(Features a, Features b, Mat t, bool homography, int matches, int inliers, Mat mask,
        List<Point2f> src, List<Point2f> dst, bool mirrored)
    {
        string model = homography ? "perspective" : "similarity";
        double rot = 0, scale = 1;
        if (!homography)
        {
            double a0 = t.At<double>(0, 0), a1 = t.At<double>(1, 0);
            scale = Math.Sqrt(a0 * a0 + a1 * a1); rot = Math.Atan2(a1, a0) * 180 / Math.PI;
            if (scale < 0.25 || scale > 4) return new GeoResult(false, matches, inliers, 0, rot, scale, mirrored, model, 0, 0);
        }
        // the inliers must be spread over the image, not clustered in one patch (repeated texture, logo, shared background corner)
        var pts = new List<Point2f>();
        for (int i = 0; i < src.Count; i++) if (mask.At<byte>(i) != 0) pts.Add(dst[i]);
        var hull = Cv2.ConvexHull(pts.ToArray());
        double hullArea = Math.Abs(Cv2.ContourArea(hull));
        double aArea = (double)a.W * a.H;

        // warp b into a's frame and compare only where b covers a
        using var warped = new Mat(); using var cover = new Mat();
        using var ones = new Mat(b.H, b.W, MatType.CV_8UC1, Scalar.All(255));
        if (homography)
        {
            var corners = new[] { new Point2f(0, 0), new Point2f(b.W, 0), new Point2f(b.W, b.H), new Point2f(0, b.H) };
            var mapped = Cv2.PerspectiveTransform(corners, t);
            if (!Cv2.IsContourConvex(mapped.Select(p => new Point((int)p.X, (int)p.Y)).ToArray())) return new GeoResult(false, matches, inliers, 0, rot, scale, mirrored, model, 0, 0);
            Cv2.WarpPerspective(b.Gray!, warped, t, new Size(a.W, a.H), InterpolationFlags.Linear, BorderTypes.Constant, Scalar.All(0));
            Cv2.WarpPerspective(ones, cover, t, new Size(a.W, a.H), InterpolationFlags.Nearest, BorderTypes.Constant, Scalar.All(0));
        }
        else
        {
            Cv2.WarpAffine(b.Gray!, warped, t, new Size(a.W, a.H), InterpolationFlags.Linear, BorderTypes.Constant, Scalar.All(0));
            Cv2.WarpAffine(ones, cover, t, new Size(a.W, a.H), InterpolationFlags.Nearest, BorderTypes.Constant, Scalar.All(0));
        }
        double overlapPx = Cv2.CountNonZero(cover);
        double bMapped = homography ? Math.Abs(Cv2.ContourArea(Cv2.PerspectiveTransform(new[] { new Point2f(0, 0), new Point2f(b.W, 0), new Point2f(b.W, b.H), new Point2f(0, b.H) }, t)))
                                    : (double)b.W * b.H * scale * scale;
        double overlap = overlapPx / Math.Max(aArea, bMapped);                   // share of the larger picture that is shown by both
        double contained = overlapPx / Math.Max(1, Math.Min(aArea, bMapped));    // share of the smaller picture that lies inside the larger
        if (overlap < MinShown || contained < MinContained || hullArea < 0.15 * overlapPx || hullArea < 0.02 * aArea) return new GeoResult(false, matches, inliers, overlap, rot, scale, mirrored, model, 0, 0);

        using var aS = new Mat(); using var wS = new Mat(); using var cS = new Mat();
        Cv2.Resize(a.Gray!, aS, new Size(Aligned, Aligned), 0, 0, InterpolationFlags.Area);
        Cv2.Resize(warped, wS, new Size(Aligned, Aligned), 0, 0, InterpolationFlags.Area);
        Cv2.Erode(cover, cover, null, null, 2);                                  // keep clear of the warp border
        Cv2.Resize(cover, cS, new Size(Aligned, Aligned), 0, 0, InterpolationFlags.Nearest);
        var fa = new float[Aligned * Aligned]; var fb = new float[Aligned * Aligned]; var valid = new bool[Aligned * Aligned];
        aS.GetArray(out byte[] ab); wS.GetArray(out byte[] wb); cS.GetArray(out byte[] cb);
        for (int i = 0; i < fa.Length; i++) { fa[i] = ab[i]; fb[i] = wb[i]; valid[i] = cb[i] != 0; }
        var v = ImageVerifier.CompareMasked(fa, fb, valid, Aligned);
        // Evidence required of the aligned pixels. A homography has more freedom to fit coincidences, and a small overlap is also what two
        // *different* shots of the same scene share (a neighbouring frame, a panorama): both need near-perfect agreement, as a true crop gives.
        double needAgree = homography ? 0.88 : 0.82, needStruct = 0.70;
        int needBlocks = ImageVerifier.MinBlocks;
        if (overlap < 0.60) { needAgree = Math.Max(needAgree, 0.90); needStruct = 0.85; needBlocks = 100; }   // a small shared region must show a lot of detail that agrees
        bool ok = v.TexturedBlocks >= needBlocks && v.Agreement >= needAgree && v.Structure >= needStruct;
        return new GeoResult(ok, matches, inliers, overlap, rot, scale, mirrored, model, v.Agreement, v.Structure, v.TexturedBlocks);
    }
}
