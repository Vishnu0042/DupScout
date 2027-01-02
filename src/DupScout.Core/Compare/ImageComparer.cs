using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using DupScout.Core.Analysis.Images;
using OpenCvSharp;
using OpenCvSharp.Features2D;

namespace DupScout.Core.Compare;

/// <summary>
/// Pairwise image comparison for the compare window: alignment (measured with ORB + RANSAC similarity/homography, plain-resize fallback is
/// labelled an estimate), SSIM / MAE / PSNR on the aligned overlap, difference map and changed regions, matched-feature list and an ordered
/// evidence list. Pure functions: no static mutable state, safe to call from many threads, cancellable between stages.
/// Memory: only reduced-size decodes (detection images &lt;= 960 px, frame &lt;= <see cref="CompareOptions.MaxWorkSide"/>) are ever held; the
/// real dimensions are read from the headers. Mats are disposed before returning.
/// </summary>
public static class ImageComparer
{
    /// <summary>
    /// The size the other picture is decoded at: never more than 40 megapixels, whatever the shapes of the two pictures are. Both sides shrink alike, so that no detail
    /// is lost in one direction only; only a side that is already at its 8 px floor leaves the other one to give.
    /// </summary>
    public static (int W, int H) BoundedDecodeSize(int w, int h)
    {
        const int Max = 40_000_000;
        if ((long)w * h <= Max) return (w, h);
        double k = Math.Sqrt(Max / ((double)w * h));
        w = Math.Max(8, (int)(w * k)); h = Math.Max(8, (int)(h * k));
        if ((long)w * h > Max) { if (h > w) h = Max / w; else w = Max / h; }
        return (w, h);
    }

    const int DetMax = 960, DetMin = 256;
    const double RatioTest = 0.78;
    const int MinInliersSim = 16, MinInliersHom = 24;
    const double MinInlierRatio = 0.30;

    public static ImageComparison Compare(string pathA, string pathB, CompareOptions? options = null, CancellationToken ct = default)
    {
        var o = options ?? new CompareOptions();
        var sw = Stopwatch.StartNew();
        var stages = new Dictionary<string, double>();
        double last = 0;
        void Mark(string n) { double t = sw.Elapsed.TotalMilliseconds; stages[n] = Math.Round(t - last, 1); last = t; ct.ThrowIfCancellationRequested(); }

        var ha = WicDecoder.ReadHeader(pathA); var hb = WicDecoder.ReadHeader(pathB);
        if (ha is not { } hA || hA.Width < 1 || hA.Height < 1) return ImageComparison.Failed(pathA, pathB, "Image A could not be read.");
        if (hb is not { } hB || hB.Width < 1 || hB.Height < 1) return ImageComparison.Failed(pathA, pathB, "Image B could not be read.");
        long sizeA = SafeLength(pathA), sizeB = SafeLength(pathB);
        var ev = new List<EvidenceLine>();
        Mark("headers");

        // ---- 1. file-level facts ----------------------------------------------------------------------------------------
        bool identical = false;
        if (o.ComputeHashes)
        {
            if (sizeA == sizeB && sizeA > 0)
            {
                string? sa = o.Sha256A ?? Sha(pathA), sb = o.Sha256B ?? Sha(pathB);
                if (sa != null && sb != null)
                {
                    identical = string.Equals(sa, sb, StringComparison.OrdinalIgnoreCase);
                    ev.Add(identical
                        ? new EvidenceLine(EvidenceKind.Measured, "sha256", "SHA-256 identical: the two files are byte-for-byte the same", EvidenceEffect.Supports)
                        : new EvidenceLine(EvidenceKind.Measured, "sha256", "Same file size but SHA-256 differs: not byte-identical", EvidenceEffect.Info));
                }
            }
            else if (sizeA != sizeB)
                ev.Add(new EvidenceLine(EvidenceKind.Measured, "size", $"File sizes differ ({Bytes(sizeA)} vs {Bytes(sizeB)}): not byte-identical", EvidenceEffect.Info));
        }
        else if (o.Sha256A != null && o.Sha256B != null)
        {
            identical = string.Equals(o.Sha256A, o.Sha256B, StringComparison.OrdinalIgnoreCase);
            if (identical) ev.Add(new EvidenceLine(EvidenceKind.Measured, "sha256", "SHA-256 identical (from the scan): the two files are byte-for-byte the same", EvidenceEffect.Supports));
        }
        Mark("hash");

        // ---- 2. independent side work (perceptual hash, scan engine's own verifier) runs concurrently with the pipeline ---------------
        var side = Task.Run(() =>
        {
            int pd = o.ComputeHashes ? PHashDistance(pathA, pathB) : -1;
            ct.ThrowIfCancellationRequested();
            string? line = null; bool ok = false; var eff = EvidenceEffect.Info;
            if (o.RunScanVerifier && !identical)
            {
                try
                {
                    using var fa = GeometricVerifier.Extract(pathA); using var fb = GeometricVerifier.Extract(pathB);
                    if (fa != null && fb != null)
                    {
                        var g = GeometricVerifier.Compare(fa, fb);
                        ok = g.Verified;
                        line = (ok ? "Scan verifier: geometric check passed (" : "Scan verifier: geometric check did not pass (") + g.Describe() + ")";
                        eff = ok ? EvidenceEffect.Supports : EvidenceEffect.Against;
                    }
                    else line = "Scan verifier: not enough local features in one of the images to verify geometry";
                }
                catch (OperationCanceledException) { throw; }
                catch { line = null; }
            }
            return (pd, line, ok, eff);
        }, ct);

        // ---- 3. alignment ----------------------------------------------------------------------------------------------------
        Model? model = null; List<MatchPair> pairs = new(); int totalMatches = 0, inliers = 0;
        string fallbackWhy = "";
        if (identical && hA.Width == hB.Width && hA.Height == hB.Height)
        {
            model = new Model { M = M3.Identity, Measured = true, Inliers = 0, Matches = 0, Identity = true };
        }
        else
        {
            int longA = Math.Max(hA.Width, hA.Height), longB = Math.Max(hB.Width, hB.Height);
            int D = Math.Clamp(Math.Min(longA, longB), DetMin, DetMax);
            var taskA = Task.Run(() => MakeDet(pathA, hA, (double)D / longA, false), ct);
            var taskB = Task.Run(() => MakeDet(pathB, hB, (double)D / longB, false), ct);
            using var da = taskA.GetAwaiter().GetResult();
            using var db = taskB.GetAwaiter().GetResult();
            Mark("detect");
            if (da == null || db == null || da.Desc == null || db.Desc == null)
                fallbackWhy = "too little texture to find local features";
            else
            {
                var normal = Align(da, db, false);
                Fit? best = normal;
                if (normal == null || !normal.Accepted)
                {
                    using var dbf = MakeDet(pathB, hB, (double)D / longB, true);
                    if (dbf?.Desc != null)
                    {
                        var mir = Align(da, dbf, true);
                        if (mir != null && (best == null || mir.Accepted && !best.Accepted || (mir.Accepted == best.Accepted && mir.Inliers > best.Inliers))) best = mir;
                    }
                }
                if (best != null)
                {
                    totalMatches = best.Pairs.Count; inliers = best.Inliers;
                    pairs = ToMatchPairs(best, da, hA, hB, o.MaxMatchesShown);
                    if (best.Accepted)
                    {
                        var m = M3.Scale(1.0 / da.Kx, 1.0 / da.Ky) * best.M * (best.Mirrored ? M3.FlipX(best.BWidth) : M3.Identity) * M3.Scale(db.Kx, db.Ky);
                        model = new Model { M = m, Measured = true, Perspective = best.Homography, Mirrored = best.Mirrored, Inliers = best.Inliers, Matches = best.Pairs.Count };
                    }
                    else fallbackWhy = $"only {best.Pairs.Count} candidate matches, {best.Inliers} geometrically consistent";
                }
                else fallbackWhy = "no candidate feature matches";
            }
        }
        Mark("align");

        // ---- 4. fallback: assume a plain stretch when the framing matches -------------------------------------------------------
        bool stretched = false;
        if (model == null)
        {
            double arA = (double)hA.Width / hA.Height, arB = (double)hB.Width / hB.Height;
            stretched = true;
            model = new Model { M = M3.Scale((double)hA.Width / hB.Width, (double)hA.Height / hB.Height), Measured = false, Matches = totalMatches, Inliers = inliers, StretchAspectDelta = Math.Abs(arA / arB - 1) };
        }

        // ---- 5. reference choice + frame ---------------------------------------------------------------------------------------
        var polyBinA = model.M.MapCorners(hB.Width, hB.Height);                       // B's corners in A (pixel edges)
        var invM = model.M.Inverse();
        var polyAinB = invM?.MapCorners(hA.Width, hA.Height) ?? Array.Empty<(double, double)>();
        char refSide = ChooseReference(o.Reference, hA, hB, polyBinA, polyAinB);
        M3 mNat = refSide == 'A' ? model.M : (invM ?? M3.Identity);                   // other native -> reference native
        var refHdr = refSide == 'A' ? hA : hB; var othHdr = refSide == 'A' ? hB : hA;
        string refPath = refSide == 'A' ? pathA : pathB, othPath = refSide == 'A' ? pathB : pathA;
        var quad = mNat.MapCorners(othHdr.Width, othHdr.Height);
        double quadArea = Poly.Area(quad);
        double refArea = (double)refHdr.Width * refHdr.Height, othArea = (double)othHdr.Width * othHdr.Height;
        double mScale = Math.Sqrt(Math.Max(1e-12, quadArea / othArea));                 // reference px per other px (linear)
        if (mScale < 1e-4) mScale = 1;
        int refLong = Math.Max(refHdr.Width, refHdr.Height);
        double fs = Math.Min(1.0, (double)Math.Max(64, o.MaxWorkSide) / refLong);
        fs = Math.Min(fs, 1.0 / Math.Max(1.0, mScale));
        fs = Math.Max(fs, Math.Min(1.0, (double)Math.Min(refLong, 256) / refLong));
        int fw = Math.Max(8, (int)Math.Round(refHdr.Width * fs)), fh = Math.Max(8, (int)Math.Round(refHdr.Height * fs));
        // not when the 8 px floor set the width: a 1 px wide picture then got scale 8, and the other picture was decoded at its full height
        if (fw == (int)Math.Round(refHdr.Width * fs)) fs = (double)fw / refHdr.Width;

        double od = Math.Min(1.0, fs * mScale);
        int ow = Math.Max(8, (int)Math.Round(othHdr.Width * od)), oh = Math.Max(8, (int)Math.Round(othHdr.Height * od));
        (ow, oh) = BoundedDecodeSize(ow, oh);

        var othTask = Task.Run(() => DecodeBgr(othPath, ow, oh), ct);
        using var refBgr = DecodeBgr(refPath, fw, fh);
        using var othBgr = othTask.GetAwaiter().GetResult();
        if (refBgr == null || othBgr == null) return ImageComparison.Failed(pathA, pathB, "An image could not be decoded for comparison.");
        Mark("decode");
        using var refF = refBgr.Width == fw && refBgr.Height == fh ? refBgr.Clone() : Resized(refBgr, fw, fh);

        var toFrame = M3.Scale((double)fw / refHdr.Width, (double)fh / refHdr.Height) * mNat * (M3.Scale((double)othBgr.Width / othHdr.Width, (double)othBgr.Height / othHdr.Height).Inverse() ?? M3.Identity);
        bool affine = toFrame.IsAffine;
        double lin = Math.Sqrt(Math.Abs(toFrame.A * toFrame.E - toFrame.B * toFrame.D));
        using var warped = new Mat(); using var cover = new Mat();
        using (var wm = toFrame.ToMat(affine))
        using (var ones = new Mat(othBgr.Rows, othBgr.Cols, MatType.CV_8UC1, Scalar.All(255)))
        {
            var interp = lin > 1.2 ? InterpolationFlags.Cubic : InterpolationFlags.Linear;
            if (affine)
            {
                Cv2.WarpAffine(othBgr, warped, wm, new Size(fw, fh), interp, BorderTypes.Constant, Scalar.All(0));
                Cv2.WarpAffine(ones, cover, wm, new Size(fw, fh), InterpolationFlags.Nearest, BorderTypes.Constant, Scalar.All(0));
            }
            else
            {
                Cv2.WarpPerspective(othBgr, warped, wm, new Size(fw, fh), interp, BorderTypes.Constant, Scalar.All(0));
                Cv2.WarpPerspective(ones, cover, wm, new Size(fw, fh), InterpolationFlags.Nearest, BorderTypes.Constant, Scalar.All(0));
            }
        }
        using var valid = new Mat();
        using (var k = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3))) Cv2.Erode(cover, valid, k, null, 4);
        long coverPx = Cv2.CountNonZero(cover), validPx = Cv2.CountNonZero(valid);
        double overlapFraction = (double)coverPx / ((double)fw * fh);
        var clipped = Poly.ClipRect(quad, -0.5, -0.5, refHdr.Width - 0.5, refHdr.Height - 0.5);
        double otherCoverage = quadArea > 0 ? Math.Min(1, Poly.Area(clipped.ToArray()) / quadArea) : 0;
        Mark("warp");

        char othSide = refSide == 'A' ? 'B' : 'A';

        // ---- 7. photometry, SSIM, MAE/PSNR, difference ----------------------------------------------------------------------------
        double gain = 1, offset = 0; bool photo = false;
        int ssimWidth = fw, ssimHeight = fh; double ssim = double.NaN; float[] ssimMap = Array.Empty<float>(); double mae = double.NaN, psnr = double.NaN;
        byte[] diffBytes = Array.Empty<byte>();
        if (validPx > 64)
        {
            int ssimW = fw, ssimH = fh; double ssimL = double.NaN; float[] ssimMapL = Array.Empty<float>(); double maeL = double.NaN, psnrL = double.NaN;
            double tSsim = 0, tDiff = 0;
            void SsimWork()
            {
                var t0 = sw.Elapsed.TotalMilliseconds;
                using var refGray = new Mat(); using var othGray = new Mat();
                Cv2.CvtColor(refF, refGray, ColorConversionCodes.BGR2GRAY); Cv2.CvtColor(warped, othGray, ColorConversionCodes.BGR2GRAY);
                (ssimL, ssimMapL, ssimW, ssimH) = Ssim(refGray, othGray, valid, o.MaxSsimSide);
                using var ad = new Mat(); Cv2.Absdiff(refF, warped, ad);
                var mm = Cv2.Mean(ad, valid); maeL = (mm.Val0 + mm.Val1 + mm.Val2) / 3;
                using var adf = new Mat(); ad.ConvertTo(adf, MatType.CV_32FC3); Cv2.Multiply(adf, adf, adf);
                var ms = Cv2.Mean(adf, valid); double mse = (ms.Val0 + ms.Val1 + ms.Val2) / 3;
                psnrL = mse < 1e-9 ? 99 : Math.Min(99, 10 * Math.Log10(255.0 * 255.0 / mse));
                tSsim = sw.Elapsed.TotalMilliseconds - t0;
            }
            void DiffWork()
            {
            var t1 = sw.Elapsed.TotalMilliseconds;
            using var rb = new Mat(); using var ob = new Mat();
            Cv2.GaussianBlur(refF, rb, new Size(5, 5), 1.0); Cv2.GaussianBlur(warped, ob, new Size(5, 5), 1.0);
            if (o.NormalizePhotometry && model.Measured)
            {
                var (gs, bs) = FitPhotometry(rb, ob, valid);
                gain = (gs[0] + gs[1] + gs[2]) / 3; offset = (bs[0] + bs[1] + bs[2]) / 3;
                photo = Math.Abs(gain - 1) >= 0.04 || Math.Abs(offset) >= 4;
                if (photo)
                {
                    var ch = Cv2.Split(ob);
                    for (int c = 0; c < 3; c++) { ch[c].ConvertTo(ch[c], MatType.CV_8UC1, gs[c], bs[c]); }
                    Cv2.Merge(ch, ob);
                    foreach (var c in ch) c.Dispose();
                }
            }
            using var d3 = new Mat(); Cv2.Absdiff(rb, ob, d3);
            var dch = Cv2.Split(d3);
            using var dmax = new Mat(); Cv2.Max(dch[0], dch[1], dmax); Cv2.Max(dmax, dch[2], dmax);
            foreach (var c in dch) c.Dispose();
            Cv2.BitwiseAnd(dmax, valid, dmax);
            diffBytes = ImageComparison.ToBytes(dmax);
            tDiff = sw.Elapsed.TotalMilliseconds - t1;
            }
            Parallel.Invoke(SsimWork, DiffWork);
            (ssim, ssimMap, mae, psnr) = (ssimL, ssimMapL, maeL, psnrL);
            ssimWidth = ssimW; ssimHeight = ssimH;
            Mark("ssim+diff"); stages["  ssim"] = Math.Round(tSsim, 1); stages["  diff"] = Math.Round(tDiff, 1);
        }
        else
        {
            diffBytes = new byte[fw * fh];
        }

        // ---- 8. pixel agreement on the aligned overlap (same block test the scan uses) ---------------------------------------------------
        Verification verif = default; bool haveVerif = false;
        if (validPx > 256)
        {
            var bb = Cv2.BoundingRect(valid);
            if (bb.Width >= 16 && bb.Height >= 16)
            {
                using var rg = new Mat(); using var og = new Mat();
                Cv2.CvtColor(refF, rg, ColorConversionCodes.BGR2GRAY); Cv2.CvtColor(warped, og, ColorConversionCodes.BGR2GRAY);
                using var rc = new Mat(rg, bb); using var oc = new Mat(og, bb); using var vc = new Mat(valid, bb);
                const int G = ImageVerifier.Size;
                using var rs = new Mat(); using var os = new Mat(); using var vs = new Mat();
                Cv2.Resize(rc, rs, new Size(G, G), 0, 0, InterpolationFlags.Area); Cv2.Resize(oc, os, new Size(G, G), 0, 0, InterpolationFlags.Area);
                Cv2.Resize(vc, vs, new Size(G, G), 0, 0, InterpolationFlags.Nearest);
                var fa = new float[G * G]; var fb = new float[G * G]; var va = new bool[G * G];
                byte[] rbts = ImageComparison.ToBytes(rs), obts = ImageComparison.ToBytes(os), vbts = ImageComparison.ToBytes(vs);
                for (int i = 0; i < fa.Length; i++) { fa[i] = rbts[i]; fb[i] = obts[i]; va[i] = vbts[i] != 0; }
                verif = ImageVerifier.CompareMasked(fa, fb, va, G); haveVerif = true;
            }
        }
        Mark("verify");

        // ---- 9. transform description + assemble ----------------------------------------------------------------------------------------
        var (vOk, vPlausible) = Judgement(verif, haveVerif, overlapFraction);
        var transform = Describe(model, mNat, quad, refHdr, othHdr, refSide, othSide, stretched, stretched && !(vOk || vPlausible), fallbackWhy);
        var refBgra = ToBgra(refF, null);
        var othBgra = ToBgra(warped, cover);
        var result = new ImageComparison
        {
            PathA = pathA, PathB = pathB, WidthA = hA.Width, HeightA = hA.Height, WidthB = hB.Width, HeightB = hB.Height, SizeA = sizeA, SizeB = sizeB,
            FormatA = hA.Format, FormatB = hB.Format,
            Reference = refSide, RefWidth = refHdr.Width, RefHeight = refHdr.Height, FrameWidth = fw, FrameHeight = fh, FrameScale = fs,
            Transform = transform, ReferenceBgra = refBgra, OtherAlignedBgra = othBgra, OverlapMask = ImageComparison.ToBytes(valid),
            OverlapFraction = overlapFraction, OtherCoverage = otherCoverage,
            Ssim = ssim, SsimMap = ssimMap, SsimWidth = ssimWidth, SsimHeight = ssimHeight, Mae = mae, Psnr = psnr,
            PhotometricGain = gain, PhotometricOffset = offset, PhotometricCorrected = photo,
            DiffMap = diffBytes, Matches = pairs, TotalMatches = totalMatches, InlierMatches = inliers,
            ByteIdentical = identical, Options = o,
        };
        result.Diff = result.Analyze(o.DiffThreshold);
        Mark("regions");

        var (phashDist, scanLine, scanVerified, scanEffect) = side.GetAwaiter().GetResult();
        Mark("side-join");

        BuildEvidence(result, ev, o, phashDist, scanLine, scanEffect, scanVerified, verif, haveVerif, model, stretched, fallbackWhy, identical);
        result.ElapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 1);
        result.StageMs = stages;
        return result;
    }

    // ================================================================================================================================
    // Evidence
    // ================================================================================================================================

    static void BuildEvidence(ImageComparison r, List<EvidenceLine> ev, CompareOptions o, int phashDist, string? scanLine, EvidenceEffect scanEffect,
        bool scanVerified, Verification v, bool haveV, Model model, bool stretched, string fallbackWhy, bool identical)
    {
        var inv = CultureInfo.InvariantCulture;
        var t = r.Transform;
        bool samePlace = t.Kind is TransformKind.Identity or TransformKind.Resize;
        if (phashDist >= 0)
            ev.Add(new EvidenceLine(EvidenceKind.Measured, "phash",
                $"Perceptual hash distance {phashDist}/64" + (phashDist <= 8 ? "" : samePlace ? " (large for same-framing copies)" : " (global hash; not meaningful for crops, rotations or edits)"),
                phashDist <= 8 ? EvidenceEffect.Supports : samePlace ? EvidenceEffect.Against : EvidenceEffect.Info));
        else if (o.ComputeHashes) ev.Add(new EvidenceLine(EvidenceKind.Measured, "phash", "Perceptual hash: one image is too flat to hash", EvidenceEffect.Weak));

        if (r.TotalMatches > 0 || !stretched)
            ev.Add(new EvidenceLine(EvidenceKind.Measured, "orb",
                r.TotalMatches == 0 ? "Feature matching skipped: the files are byte-identical" :
                $"ORB: {r.TotalMatches} matches, {r.InlierMatches} RANSAC inliers ({(r.TotalMatches == 0 ? 0 : 100.0 * r.InlierMatches / r.TotalMatches).ToString("0", inv)}%)" +
                (model.Measured ? "" : " - not enough consistent matches to trust"),
                model.Measured ? EvidenceEffect.Supports : EvidenceEffect.Weak));
        else
            ev.Add(new EvidenceLine(EvidenceKind.Measured, "orb", $"ORB: {(string.IsNullOrEmpty(fallbackWhy) ? "no matches" : fallbackWhy)}", EvidenceEffect.Weak));
        if (scanLine != null) ev.Add(new EvidenceLine(EvidenceKind.Measured, "scan-verifier", scanLine, scanEffect));

        ev.Add(new EvidenceLine(t.Basis, "transform", t.Description, t.Kind == TransformKind.Unaligned ? EvidenceEffect.Weak : EvidenceEffect.Info));

        if (r.PhotometricCorrected)
            ev.Add(new EvidenceLine(EvidenceKind.Measured, "photometry",
                $"Brightness/contrast differ: gain {r.PhotometricGain.ToString("0.00", inv)}, offset {r.PhotometricOffset.ToString("+0;-0", inv)} (removed before the difference map; SSIM below is not corrected)"));

        if (!double.IsNaN(r.Ssim))
            ev.Add(new EvidenceLine(EvidenceKind.Measured, "ssim",
                $"SSIM {r.Ssim.ToString("0.000", inv)} over {(r.OverlapFraction * 100).ToString("0", inv)}% overlap (frame {r.FrameWidth}x{r.FrameHeight}); MAE {r.Mae.ToString("0.0", inv)}/255, PSNR {r.Psnr.ToString("0.0", inv)} dB",
                r.Ssim >= 0.9 ? EvidenceEffect.Supports : r.Ssim < 0.5 ? EvidenceEffect.Against : EvidenceEffect.Info));
        else ev.Add(new EvidenceLine(EvidenceKind.Measured, "ssim", "No overlapping area could be compared", EvidenceEffect.Against));

        var (verified, plausible) = Judgement(v, haveV, r.OverlapFraction);
        if (haveV)
        {
            ev.Add(new EvidenceLine(EvidenceKind.Measured, "agreement",
                v.TexturedBlocks == 0 ? "Pixel structure: too little detail in the overlap to verify" :
                $"Pixel structure agrees in {(v.Agreement * 100).ToString("0", inv)}% of {v.TexturedBlocks} detailed blocks (mean correlation {v.Structure.ToString("0.00", inv)})",
                verified ? EvidenceEffect.Supports : v.TexturedBlocks == 0 ? EvidenceEffect.Weak : EvidenceEffect.Against));
        }

        var d = r.Diff;
        if (d != null && d.Mask.Length > 0)
        {
            ev.Add(new EvidenceLine(EvidenceKind.Measured, "diff", $"{(d.ChangedFraction * 100).ToString("0.0", inv)}% of the overlap differs at threshold {d.Threshold}" + (d.Regions.Count > 0 ? $" in {d.Regions.Count} region(s)" : "")));
            foreach (var reg in d.Regions.Where(x => x.LikelyWatermark))
            {
                var n = r.Normalize(reg.Rect);
                ev.Add(new EvidenceLine(EvidenceKind.Estimated, "watermark",
                    $"Estimate: compact changed region at the {reg.Location} (x {(n.X * 100).ToString("0", inv)}-{(n.Right * 100).ToString("0", inv)}%, y {(n.Y * 100).ToString("0", inv)}-{(n.Bottom * 100).ToString("0", inv)}%) looks like a watermark, logo or caption. Heuristic only; check it visually.", EvidenceEffect.Info));
            }
        }

        // overall
        MatchStrength s; string summary;
        if (identical) { s = MatchStrength.ByteIdentical; summary = "Byte-identical files (SHA-256 equal)."; }
        else if (verified && (model.Measured || stretched))
        {
            s = MatchStrength.Strong;
            summary = model.Measured
                ? $"Strong evidence: {r.InlierMatches} consistent feature matches fit one {(t.Perspective ? "perspective" : "geometric")} transform and pixel structure agrees after alignment."
                : "Strong pixel evidence: with a plain stretch to the same size the picture content agrees (alignment was assumed, not measured).";
        }
        else if (scanVerified || (plausible && (model.Measured || (!double.IsNaN(r.Ssim) && r.Ssim >= 0.6))))
        {
            s = MatchStrength.Moderate;
            summary = "Moderate evidence: the images are probably related, but the aligned pixels do not agree everywhere (edits, overlays or a partial overlap). Check visually.";
        }
        else
        {
            s = MatchStrength.Weak;
            summary = "Weak evidence: " + (r.TotalMatches > 0 ? $"only {r.InlierMatches} of {r.TotalMatches} feature matches are geometrically consistent" : "no usable local-feature match") +
                      (haveV && v.TexturedBlocks > 0 ? $" and pixel structure agrees in just {(v.Agreement * 100).ToString("0", inv)}% of detailed blocks" : "") +
                      ". These may be different photos; do not rely on this comparison.";
            ev.Add(new EvidenceLine(EvidenceKind.Estimated, "weak", summary, EvidenceEffect.Weak));
        }
        // A turn by exactly 90 / 180 / 270 degrees is very often the SAME photo stored with and without an EXIF orientation tag (WIC, like the scan, reads the raw
        // pixels): on a real 18,000-photo folder 484 of 486 such groups had differing orientation tags. Say what the tags are; it is measured, the conclusion is not.
        if (t.Kind is TransformKind.Rotation && Math.Abs(Math.Abs(t.AngleDegrees) % 90) is < 3 or > 87)
        {
            try
            {
                int? oa = JpegReader.Read(r.PathA).Exif.Orientation, ob = JpegReader.Read(r.PathB).Exif.Orientation;
                string N(int? o) => o switch { null or 1 => "none (upright)", 3 => "turn 180 degrees", 6 => "turn 90 degrees clockwise", 8 => "turn 90 degrees counter-clockwise", var x => $"value {x}" };
                ev.Add(new EvidenceLine(EvidenceKind.Measured, "exif-orientation", $"EXIF orientation tag: first file {N(oa)}, second file {N(ob)}",
                    (oa ?? 1) != (ob ?? 1) ? EvidenceEffect.Supports : EvidenceEffect.Info));
                if ((oa ?? 1) != (ob ?? 1))
                    ev.Add(new EvidenceLine(EvidenceKind.Estimated, "exif-orientation-note",
                        "The tags differ, so a photo viewer most likely shows both files the same way: this is probably one photo saved once with the turn stored in the tag and once with the pixels turned.", EvidenceEffect.Info));
            }
            catch { /* metadata is optional */ }
        }
        r.Strength = s; r.StrengthSummary = summary; r.Evidence = ev;
    }

    /// <summary>Pixel-agreement verdict on the aligned overlap. Small overlaps (crops) must agree more strongly, as in the scan's GeometricVerifier.</summary>
    static (bool Verified, bool Plausible) Judgement(Verification v, bool have, double overlapFraction)
    {
        if (!have) return (false, false);
        bool strict = overlapFraction < 0.6;
        double needA = strict ? 0.88 : ImageVerifier.MinAgreement, needS = strict ? 0.80 : ImageVerifier.MinStructure; int needB = strict ? 40 : ImageVerifier.MinBlocks;
        return (v.TexturedBlocks >= needB && v.Agreement >= needA && v.Structure >= needS,
                v.TexturedBlocks >= ImageVerifier.MinBlocks && v.Agreement >= 0.6 && v.Structure >= 0.5);
    }

    // ================================================================================================================================
    // Transform description
    // ================================================================================================================================

    static DetectedTransform Describe(Model model, M3 mNat, (double X, double Y)[] quadEdges, ImageHeader refH, ImageHeader othH, char refSide, char othSide, bool stretched, bool unconfirmedStretch, string why)
    {
        var inv = CultureInfo.InvariantCulture;
        var basis = model.Measured ? EvidenceKind.Measured : EvidenceKind.Estimated;
        var quad = quadEdges.Select(p => new PointD(p.X + 0.5, p.Y + 0.5)).ToArray();     // 0..W edge coordinates
        double refW = refH.Width, refHt = refH.Height;
        double scaleRel = 1 / Math.Sqrt(Math.Max(1e-12, Poly.Area(quadEdges) / ((double)othH.Width * othH.Height)));   // other px per reference px
        bool mirrored = model.Mirrored;
        // rotation from the linear part (mirror removed)
        double a = mNat.A, b = mNat.B, c = mNat.D, d = mNat.E;
        double det = a * d - b * c;
        if (det < 0) { a = -a; c = -c; }                    // undo the flip: M * diag(-1,1)
        double phi = Math.Atan2(c, a) * 180 / Math.PI;
        double angle = -phi; if (angle <= -180) angle += 360; if (angle > 180) angle -= 360;
        if (!mirrored && det < 0) mirrored = true;
        if (model.Perspective)
        {   // approximate rotation/scale from the mapped top edge
            double dx = quad[1].X - quad[0].X, dy = quad[1].Y - quad[0].Y;
            angle = -Math.Atan2(dy, dx) * 180 / Math.PI; if (mirrored) angle = -angle;
        }
        bool rotated = Math.Abs(angle) >= 0.75 && !stretched;

        // crop: other's quad lies inside the reference frame and covers noticeably less than all of it
        double tol = 0.025;
        double minX = quad.Min(p => p.X), maxX = quad.Max(p => p.X), minY = quad.Min(p => p.Y), maxY = quad.Max(p => p.Y);
        bool inside = minX >= -tol * refW && minY >= -tol * refHt && maxX <= refW * (1 + tol) && maxY <= refHt * (1 + tol);
        double areaFrac = Poly.Area(quadEdges) / (refW * refHt);
        bool crop = inside && areaFrac < 0.93 && !stretched;
        RectD? cropRect = null;
        bool partial = false;
        if (crop) cropRect = new RectD(Math.Max(0, minX), Math.Max(0, minY), Math.Min(refW, maxX) - Math.Max(0, minX), Math.Min(refHt, maxY) - Math.Max(0, minY));
        else if (!inside && !stretched && model.Measured)
        {
            double cx0 = Math.Max(0, minX), cy0 = Math.Max(0, minY), cx1 = Math.Min(refW, maxX), cy1 = Math.Min(refHt, maxY);
            if (cx1 > cx0 && cy1 > cy0 && (cx1 - cx0) * (cy1 - cy0) < 0.93 * refW * refHt) { partial = true; cropRect = new RectD(cx0, cy0, cx1 - cx0, cy1 - cy0); }
        }
        bool resized = Math.Abs(scaleRel - 1) > 0.02;

        TransformKind kind =
            stretched && (unconfirmedStretch || model.StretchAspectDelta > 0.12) ? TransformKind.Unaligned :
            model.Perspective ? TransformKind.Perspective :
            rotated ? TransformKind.Rotation :
            mirrored ? TransformKind.Mirror :
            crop ? TransformKind.Crop :
            partial ? TransformKind.PartialOverlap :
            resized ? TransformKind.Resize : TransformKind.Identity;

        string O = othSide.ToString(), R = refSide.ToString();
        string desc;
        if (kind == TransformKind.Unaligned)
            desc = $"Could not align {O} to {R} ({(string.IsNullOrEmpty(why) ? "no geometric match" : why)}); {O} is only stretched to {R}'s size for display, so differences shown are not meaningful";
        else if (stretched)
            desc = $"Estimate: {O} treated as a plain {(resized ? $"{(scaleRel * 100).ToString("0", inv)}%-scale " : "")}copy of {R} (same aspect ratio) - geometry not measured: {(string.IsNullOrEmpty(why) ? "too little detail" : why)}";
        else
        {
            var adj = new List<string>();
            if (mirrored) adj.Add("mirrored");
            if (model.Perspective) adj.Add("perspective-distorted");
            if (rotated) adj.Add($"rotated {Math.Abs(angle).ToString("0.0", inv)}° {(angle >= 0 ? "clockwise" : "counter-clockwise")}");
            string noun = crop ? "crop" : partial ? "partial overlap" : resized ? "resize" : "copy";
            var tail = new List<string>();
            if (resized && (crop || partial || adj.Count > 0)) tail.Add($"at {(scaleRel * 100).ToString("0", inv)}% scale");
            if ((crop || partial) && cropRect is { } cr)
                tail.Add($"covering x {(cr.X / refW * 100).ToString("0", inv)}-{(cr.Right / refW * 100).ToString("0", inv)}%, y {(cr.Y / refHt * 100).ToString("0", inv)}-{(cr.Bottom / refHt * 100).ToString("0", inv)}% of {R}");
            if (kind == TransformKind.Identity) desc = $"{O} has the same framing and size as {R}";
            else if (kind == TransformKind.Resize) desc = scaleRel < 1 ? $"{O} is a {(scaleRel * 100).ToString("0", inv)}%-scale resize of {R}" : $"{O} is a {(scaleRel * 100).ToString("0", inv)}%-scale enlargement of {R}";
            else desc = $"{O} is a {string.Join(", ", adj)}{(adj.Count > 0 ? " " : "")}{noun} of {R}{(tail.Count > 0 ? " (" + string.Join(", ", tail) + ")" : "")}";
        }
        if (stretched || !model.Measured) basis = EvidenceKind.Estimated;
        return new DetectedTransform(kind, rotated ? angle : 0, stretched ? scaleRel : scaleRel, cropRect, quad, mirrored, mNat.ToArray(), basis, desc, model.Inliers, model.Perspective);
    }

    static char ChooseReference(ReferenceChoice choice, ImageHeader a, ImageHeader b, (double X, double Y)[] bInA, (double X, double Y)[] aInB)
    {
        if (choice == ReferenceChoice.A) return 'A';
        if (choice == ReferenceChoice.B) return 'B';
        bool bIsInA = Inside(bInA, a.Width, a.Height), aIsInB = aInB.Length > 0 && Inside(aInB, b.Width, b.Height);
        double areaB = Poly.Area(bInA), areaA = (double)a.Width * a.Height;
        bool bSmaller = areaB < 0.93 * areaA, aSmaller = aInB.Length > 0 && Poly.Area(aInB) < 0.93 * (double)b.Width * b.Height;
        if (bIsInA && bSmaller && !(aIsInB && aSmaller)) return 'A';        // B shows only part of A
        if (aIsInB && aSmaller && !(bIsInA && bSmaller)) return 'B';        // A shows only part of B
        long pa = (long)a.Width * a.Height, pb = (long)b.Width * b.Height;
        return pb > pa ? 'B' : 'A';
    }

    static bool Inside((double X, double Y)[] poly, int w, int h)
    {
        if (poly.Length == 0) return false;
        double tx = 0.025 * w, ty = 0.025 * h;
        return poly.All(p => p.X + 0.5 >= -tx && p.Y + 0.5 >= -ty && p.X + 0.5 <= w + tx && p.Y + 0.5 <= h + ty);
    }

    // ================================================================================================================================
    // Feature matching and model fitting
    // ================================================================================================================================

    sealed class Model
    {
        public M3 M;                 // native B -> native A
        public bool Measured, Perspective, Mirrored, Identity;
        public int Inliers, Matches;
        public double StretchAspectDelta;
    }

    sealed class Det : IDisposable
    {
        public Mat Gray = null!; public Mat? Desc; public KeyPoint[] Kps = Array.Empty<KeyPoint>();
        public int W, H; public double Kx, Ky;
        public void Dispose() { Gray.Dispose(); Desc?.Dispose(); }
    }

    sealed class Fit
    {
        public M3 M;                 // detection B(maybe flipped) -> detection A
        public bool Homography, Mirrored, Accepted;
        public int Inliers, BWidth;
        public List<(Point2f A, Point2f B, float Dist, bool Inl)> Pairs = new();
    }

    static Det? MakeDet(string path, ImageHeader hdr, double k, bool flip)
    {
        using var orb = ORB.Create(nFeatures: 3000, scaleFactor: 1.2f, nLevels: 12, edgeThreshold: 15, firstLevel: 0, wtaK: 2,
            scoreType: ORBScoreType.Harris, patchSize: 31, fastThreshold: 8);
        int tw = Math.Max(16, (int)Math.Round(hdr.Width * k)), th = Math.Max(16, (int)Math.Round(hdr.Height * k));
        int dw = Math.Min(tw, hdr.Width), dh = Math.Min(th, hdr.Height);
        var bmp = WicDecoder.Load(path, _ => (dw, dh), out _);
        if (bmp == null) return null;
        var bgra = WicDecoder.ToBgra(bmp, out int w, out int h);
        var luma = ImageHashing.Luma(bgra, w * h);
        var g = new byte[luma.Length];
        for (int i = 0; i < g.Length; i++) g[i] = (byte)Math.Clamp(luma[i] + 0.5f, 0, 255);
        var gray = Mat.FromPixelData(h, w, MatType.CV_8UC1, g).Clone();
        if (w != tw || h != th)
        {
            var big = new Mat(); Cv2.Resize(gray, big, new Size(tw, th), 0, 0, InterpolationFlags.Cubic); gray.Dispose(); gray = big;
        }
        if (flip) { var f = new Mat(); Cv2.Flip(gray, f, FlipMode.Y); gray.Dispose(); gray = f; }
        var det = new Det { Gray = gray, W = gray.Width, H = gray.Height, Kx = (double)gray.Width / hdr.Width, Ky = (double)gray.Height / hdr.Height };
        var desc = new Mat();
        orb.DetectAndCompute(gray, null, out det.Kps, desc);
        if (det.Kps.Length < 12 || desc.Empty()) { desc.Dispose(); return det; }   // Desc stays null: caller treats as "no features"
        det.Desc = desc;
        return det;
    }

    static Fit? Align(Det a, Det b, bool mirrored)
    {
        using var bf = new BFMatcher(NormTypes.Hamming, false);
        var knn = bf.KnnMatch(b.Desc!, a.Desc!, 2);          // query = b, train = a: transform maps b -> a
        var src = new List<Point2f>(); var dst = new List<Point2f>(); var dist = new List<float>();
        foreach (var m in knn)
            if (m.Length == 2 && m[0].Distance < RatioTest * m[1].Distance && m[0].Distance <= 70)
            { src.Add(b.Kps[m[0].QueryIdx].Pt); dst.Add(a.Kps[m[0].TrainIdx].Pt); dist.Add(m[0].Distance); }
        int n = src.Count;
        var fit = new Fit { Mirrored = mirrored, BWidth = b.W, M = M3.Identity };
        if (n == 0) return null;
        for (int i = 0; i < n; i++) fit.Pairs.Add((dst[i], src[i], dist[i], false));
        if (n < MinInliersSim) return fit;

        using var ps = InputArray.Create(src); using var pd = InputArray.Create(dst);
        double thr = 3.0 * Math.Max(a.W, a.H) / 640.0;
        using var inl = new Mat();
        using var sim = Cv2.EstimateAffinePartial2D(ps, pd, inl, RobustEstimationAlgorithms.RANSAC, thr, 3000, 0.995, 10);
        int inSim = sim == null || sim.Empty() ? 0 : Cv2.CountNonZero(inl);
        using var inlH = new Mat();
        using var hom = Cv2.FindHomography(ps, pd, HomographyMethods.Ransac, thr, inlH, 3000, 0.995);
        int inH = hom == null || hom.Empty() ? 0 : Cv2.CountNonZero(inlH);

        bool useHom = inH >= MinInliersHom && inH >= Math.Max(MinInliersHom, 1.12 * inSim) && (double)inH / n >= MinInlierRatio;
        bool simOk = inSim >= MinInliersSim && (double)inSim / n >= MinInlierRatio;
        if (useHom && sim != null && !sim.Empty())
        {   // a homography that stays within 1% of the image diagonal of the best similarity is just absorbing noise: keep the simpler, honest model
            var hm = M3.FromMat(hom!); var sm = M3.FromMat(sim);
            double diag = Math.Sqrt((double)b.W * b.W + (double)b.H * b.H), maxDisp = 0;
            foreach (var (x, y) in new[] { (0.0, 0.0), (b.W - 1.0, 0.0), (b.W - 1.0, b.H - 1.0), (0.0, b.H - 1.0), (b.W / 2.0, b.H / 2.0) })
            {
                var p1 = hm.Apply(x, y); var p2 = sm.Apply(x, y);
                maxDisp = Math.Max(maxDisp, Math.Sqrt((p1.X - p2.X) * (p1.X - p2.X) + (p1.Y - p2.Y) * (p1.Y - p2.Y)));
            }
            if (maxDisp < 0.01 * diag * Math.Max(1.0, Math.Sqrt(Math.Abs(sm.A * sm.E - sm.B * sm.D)))) useHom = false;
        }
        if (!simOk && !useHom)
        {
            fit.Inliers = Math.Max(inSim, inH);
            return fit;
        }
        var candidates = new List<(M3 M, Mat Mask, int In, bool Hom)>();
        if (simOk) candidates.Add((M3.FromMat(sim!), inl, inSim, false));
        if (useHom) candidates.Insert(0, (M3.FromMat(hom!), inlH, inH, true));
        foreach (var cnd in candidates)
        {
            var f2 = new Fit { Mirrored = mirrored, BWidth = b.W, M = cnd.M, Homography = cnd.Hom, Inliers = cnd.In };
            for (int i = 0; i < n; i++) f2.Pairs.Add((dst[i], src[i], dist[i], inl.Empty() ? false : cnd.Mask.At<byte>(i) != 0));
            f2.Accepted = Judge(f2, a, b, dst);
            if (f2.Accepted) return f2;
            if (cnd.In > fit.Inliers) { fit = f2; }
        }
        return fit;
    }

    static bool Judge(Fit f, Det a, Det b, List<Point2f> dst)
    {
        var P = f.M.MapCorners(b.W, b.H);
        double areaP = Poly.Area(P), areaA = (double)a.W * a.H, areaB = (double)b.W * b.H;
        if (f.Homography)
        {
            if (!Poly.IsConvex(P)) return false;
            double r = areaP / areaB; if (r < 0.04 || r > 25) return false;
        }
        else
        {
            double s = Math.Sqrt(areaP / areaB);
            if (s < 0.15 || s > 6.5) return false;
        }
        var clip = Poly.ClipRect(P, -0.5, -0.5, a.W - 0.5, a.H - 0.5);
        double overlap = clip.Count >= 3 ? Poly.Area(clip.ToArray()) : 0;
        if (overlap / Math.Max(areaA, areaP) < 0.10 || overlap / Math.Max(1, Math.Min(areaA, areaP)) < 0.5) return false;
        var pts = new List<Point2f>();
        for (int i = 0; i < f.Pairs.Count; i++) if (f.Pairs[i].Inl) pts.Add(f.Pairs[i].A);
        if (pts.Count < 3) return false;
        var hull = Cv2.ConvexHull(pts.ToArray());
        double hullArea = Math.Abs(Cv2.ContourArea(hull));
        return hullArea >= 0.10 * overlap && hullArea >= 0.01 * areaA;
    }

    static List<MatchPair> ToMatchPairs(Fit f, Det a, ImageHeader hA, ImageHeader hB, int cap)
    {
        var pairs = f.Pairs;
        var inl = pairs.Where(p => p.Inl).OrderBy(p => p.Dist).ToList();
        var outl = pairs.Where(p => !p.Inl).OrderBy(p => p.Dist).ToList();
        int takeIn = Math.Min(inl.Count, (int)(cap * 0.7)), takeOut = Math.Min(outl.Count, cap - takeIn);
        takeIn = Math.Min(inl.Count, cap - takeOut);
        // spread the inliers across the list instead of only the strongest ones
        var sel = new List<(Point2f A, Point2f B, float Dist, bool Inl)>();
        for (int i = 0; i < takeIn; i++) sel.Add(inl[(int)((long)i * inl.Count / Math.Max(1, takeIn))]);
        sel.AddRange(outl.Take(takeOut));
        double kxA = (double)a.W / hA.Width, kyA = (double)a.H / hA.Height;
        // B detection scale is not available here: recompute from the fit (B detection width) - same factor for x and y by construction
        double kb = (double)f.BWidth / hB.Width;
        var res = new List<MatchPair>(sel.Count);
        foreach (var p in sel)
        {
            double ax = (p.A.X + 0.5) / kxA - 0.5, ay = (p.A.Y + 0.5) / kyA - 0.5;
            double bxd = f.Mirrored ? f.BWidth - 1 - p.B.X : p.B.X;
            double bx = (bxd + 0.5) / kb - 0.5, by = (p.B.Y + 0.5) / kb - 0.5;
            res.Add(new MatchPair((float)ax, (float)ay, (float)bx, (float)by, p.Inl, p.Dist));
        }
        return res;
    }

    // ================================================================================================================================
    // Pixel maths
    // ================================================================================================================================

    static (double, float[], int, int) Ssim(Mat refGray0, Mat othGray0, Mat valid0, int maxSide)
    {
        // capped working size: SSIM and its map are computed at <= maxSide on the longest side (area-resampled), then reported with their own size
        Mat refGray = refGray0, othGray = othGray0, valid = valid0; bool own = false;
        if (Math.Max(refGray0.Cols, refGray0.Rows) > maxSide)
        {
            double k = (double)maxSide / Math.Max(refGray0.Cols, refGray0.Rows);
            var sz = new Size(Math.Max(16, (int)Math.Round(refGray0.Cols * k)), Math.Max(16, (int)Math.Round(refGray0.Rows * k)));
            refGray = new Mat(); othGray = new Mat(); valid = new Mat(); own = true;
            Cv2.Resize(refGray0, refGray, sz, 0, 0, InterpolationFlags.Area); Cv2.Resize(othGray0, othGray, sz, 0, 0, InterpolationFlags.Area);
            Cv2.Resize(valid0, valid, sz, 0, 0, InterpolationFlags.Nearest);
        }
        try { return SsimCore(refGray, othGray, valid); }
        finally { if (own) { refGray.Dispose(); othGray.Dispose(); valid.Dispose(); } }
    }

    static (double, float[], int, int) SsimCore(Mat refGray, Mat othGray, Mat valid)
    {
        using var x = new Mat(); using var y = new Mat();
        refGray.ConvertTo(x, MatType.CV_32F); othGray.ConvertTo(y, MatType.CV_32F);
        const double C1 = 6.5025, C2 = 58.5225;
        var k = new Size(11, 11);
        using var mx = new Mat(); using var my = new Mat();
        Cv2.GaussianBlur(x, mx, k, 1.5); Cv2.GaussianBlur(y, my, k, 1.5);
        using var xx = new Mat(); using var yy = new Mat(); using var xy = new Mat();
        Cv2.Multiply(x, x, xx); Cv2.Multiply(y, y, yy); Cv2.Multiply(x, y, xy);
        using var sxx = new Mat(); using var syy = new Mat(); using var sxy = new Mat();
        Cv2.GaussianBlur(xx, sxx, k, 1.5); Cv2.GaussianBlur(yy, syy, k, 1.5); Cv2.GaussianBlur(xy, sxy, k, 1.5);
        using var mxx = new Mat(); using var myy = new Mat(); using var mxy = new Mat();
        Cv2.Multiply(mx, mx, mxx); Cv2.Multiply(my, my, myy); Cv2.Multiply(mx, my, mxy);
        using var vx = new Mat(); using var vy = new Mat(); using var cxy = new Mat();
        Cv2.Subtract(sxx, mxx, vx); Cv2.Subtract(syy, myy, vy); Cv2.Subtract(sxy, mxy, cxy);
        // num = (2 mx my + C1)(2 cxy + C2) ; den = (mx^2 + my^2 + C1)(vx + vy + C2)
        using var n1 = new Mat(); using var n2 = new Mat(); using var d1 = new Mat(); using var d2 = new Mat();
        mxy.ConvertTo(n1, MatType.CV_32F, 2, C1); cxy.ConvertTo(n2, MatType.CV_32F, 2, C2);
        Cv2.Add(mxx, myy, d1); Cv2.Add(d1, new Scalar(C1), d1);
        Cv2.Add(vx, vy, d2); Cv2.Add(d2, new Scalar(C2), d2);
        using var num = new Mat(); using var den = new Mat(); using var map = new Mat();
        Cv2.Multiply(n1, n2, num); Cv2.Multiply(d1, d2, den); Cv2.Divide(num, den, map);
        // the Gaussian window reaches 5 px beyond a pixel: only pixels whose window is fully inside the overlap count
        using var inner = new Mat();
        using (var ke = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3))) Cv2.Erode(valid, inner, ke, null, 4);
        if (Cv2.CountNonZero(inner) < 64) valid.CopyTo(inner);
        double mean = Cv2.Mean(map, inner).Val0;
        using var nanMask = new Mat(); Cv2.BitwiseNot(valid, nanMask);
        map.SetTo(new Scalar(float.NaN), nanMask);
        var arr = new float[map.Rows * map.Cols];
        System.Runtime.InteropServices.Marshal.Copy(map.Data, arr, 0, arr.Length);
        return (mean, arr, map.Cols, map.Rows);
    }

    /// <summary>Per-channel least-squares gain/offset that maps the other image onto the reference over the overlap (three rounds, outliers trimmed).
    /// Sampled on a coarse grid (about 40k samples per channel): cheap and plenty for two parameters.</summary>
    static (double[] Gain, double[] Offset) FitPhotometry(Mat refB, Mat othB, Mat valid)
    {
        var gains = new double[] { 1, 1, 1 }; var offs = new double[3];
        int w = refB.Cols, h = refB.Rows;
        int step = Math.Max(2, (int)Math.Sqrt((double)w * h / 40000));
        byte[] rb = ImageComparison.ToBytes(refB), ob = ImageComparison.ToBytes(othB), vb = ImageComparison.ToBytes(valid);
        var xs = new double[(w / step + 1) * (h / step + 1)]; var ys = new double[xs.Length]; var res = new double[xs.Length];
        for (int c = 0; c < 3; c++)
        {
            int n = 0;
            for (int y = step / 2; y < h; y += step)
                for (int x = step / 2; x < w; x += step)
                {
                    int i = y * w + x;
                    if (vb[i] == 0) continue;
                    xs[n] = ob[i * 3 + c]; ys[n] = rb[i * 3 + c]; n++;
                }
            if (n < 200) continue;
            double g = 1, b = 0; bool[] keep = new bool[n]; Array.Fill(keep, true);
            for (int round = 0; round < 3; round++)
            {
                double sx = 0, sy = 0, sxx = 0, sxy = 0; int cnt = 0;
                for (int i = 0; i < n; i++) if (keep[i]) { sx += xs[i]; sy += ys[i]; sxx += xs[i] * xs[i]; sxy += xs[i] * ys[i]; cnt++; }
                double den = cnt * sxx - sx * sx;
                if (Math.Abs(den) < 1e-6) break;
                g = (cnt * sxy - sx * sy) / den; b = (sy - g * sx) / cnt;
                for (int i = 0; i < n; i++) res[i] = Math.Abs(ys[i] - (g * xs[i] + b));
                var sorted = res.AsSpan(0, n).ToArray(); Array.Sort(sorted);
                double cut = sorted[(int)(n * 0.85)] + 1e-6;
                int kept = 0; for (int i = 0; i < n; i++) { keep[i] = res[i] <= cut; if (keep[i]) kept++; }
                if (kept < 100) break;
            }
            gains[c] = Math.Clamp(g, 0.4, 2.5); offs[c] = Math.Clamp(b, -80, 80);
        }
        return (gains, offs);
    }

    static byte[] ToBgra(Mat bgr, Mat? alpha)
    {
        int n = bgr.Rows * bgr.Cols;
        var o = new byte[n * 4];
        using var c = bgr.Clone();
        var src = new byte[n * 3]; System.Runtime.InteropServices.Marshal.Copy(c.Data, src, 0, src.Length);
        byte[]? al = null;
        if (alpha != null) { using var ac = alpha.Clone(); al = new byte[n]; System.Runtime.InteropServices.Marshal.Copy(ac.Data, al, 0, n); }
        for (int i = 0; i < n; i++)
        {
            o[i * 4] = src[i * 3]; o[i * 4 + 1] = src[i * 3 + 1]; o[i * 4 + 2] = src[i * 3 + 2];
            o[i * 4 + 3] = al == null ? (byte)255 : al[i];
        }
        return o;
    }

    static Mat? DecodeBgr(string path, int w, int h)
    {
        var bmp = WicDecoder.Load(path, _ => (w, h), out _);
        if (bmp == null) return null;
        var bgra = WicDecoder.ToBgra(bmp, out int bw, out int bh);
        var bgr = new byte[bw * bh * 3];
        for (int i = 0; i < bw * bh; i++)
        {
            int a = bgra[i * 4 + 3];
            if (a == 255) { bgr[i * 3] = bgra[i * 4]; bgr[i * 3 + 1] = bgra[i * 4 + 1]; bgr[i * 3 + 2] = bgra[i * 4 + 2]; }
            else
            {
                float k = a / 255f, inv = 255f * (1 - k);
                bgr[i * 3] = (byte)(bgra[i * 4] * k + inv); bgr[i * 3 + 1] = (byte)(bgra[i * 4 + 1] * k + inv); bgr[i * 3 + 2] = (byte)(bgra[i * 4 + 2] * k + inv);
            }
        }
        return Mat.FromPixelData(bh, bw, MatType.CV_8UC3, bgr).Clone();
    }

    static Mat Resized(Mat m, int w, int h) { var r = new Mat(); Cv2.Resize(m, r, new Size(w, h), 0, 0, InterpolationFlags.Area); return r; }

    static int PHashDistance(string a, string b)
    {
        try
        {
            ulong? Hash(string p)
            {
                var bmp = WicDecoder.Load(p, h => (Math.Clamp(h.Width, 64, 128), Math.Clamp(h.Height, 64, 128)), out var hdr);
                if (bmp == null) return null;
                var bgra = WicDecoder.ToBgra(bmp, out int w, out int h2);
                var f = ImageHashing.Compute(bgra, w, h2, hdr.Width, hdr.Height);
                return f.Flat ? null : f.P[0];
            }
            var x = Hash(a); var y = Hash(b);
            return x == null || y == null ? -1 : BitOperations.PopCount(x.Value ^ y.Value);
        }
        catch { return -1; }
    }

    static string? Sha(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);
            return Convert.ToHexString(SHA256.HashData(fs));
        }
        catch { return null; }
    }

    static long SafeLength(string p) { try { return new FileInfo(p).Length; } catch { return 0; } }

    internal static string Bytes(long n) => n >= 1 << 20 ? (n / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture) + " MB" : n >= 1024 ? (n / 1024.0).ToString("0", CultureInfo.InvariantCulture) + " KB" : n + " B";
}
