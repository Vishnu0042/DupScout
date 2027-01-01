namespace DupScout.Core.Analysis.Images;

/// <summary>Outcome of the pixel-level check of one hash-candidate pair.</summary>
public readonly record struct Verification(bool Verified, double Structure, double Agreement, double Ssim, int TexturedBlocks)
{
    public string Describe() => TexturedBlocks == 0 ? "too little detail to verify"
        : $"structure {Structure:0.00}, {Agreement * 100:0}% of {TexturedBlocks} detailed blocks agree, SSIM {Ssim:0.00}";
}

/// <summary>
/// Second stage of image matching. Perceptual hashes (64 bits of an 8x8 low-frequency summary) are good at finding candidates but
/// cannot tell "the same picture" from "a different picture with the same layout" (same subject, same background, burst shots).
/// This compares the two 128x128 luma images block by block with a zero-mean normalised correlation (invariant to brightness and
/// contrast edits): a pair is verified only when most of the *detailed* blocks of both images show the same structure.
/// Flat blocks carry no evidence and are ignored; a watermark or overlay costs the blocks it covers, not the whole match.
/// Thresholds were calibrated on the accuracy dataset (docs/ACCURACY.md); they are constants here on purpose.
/// </summary>
public static class ImageVerifier
{
    public const int Size = 128;
    const int Blk = 8, Step = 4;
    const double DetailVar = 25;          // block variance (gray levels^2) above which a block counts as detailed (std 5)
    const double BlockCorr = 0.55;        // zero-mean normalised correlation for a block to "agree"
    const double C1 = 6.5025, C2 = 58.5225;

    public const double MinAgreement = 0.82;   // share of detailed blocks that must agree
    public const double MinStructure = 0.70;   // mean block correlation over detailed blocks
    public const int MinBlocks = 12;           // below this the image is too bland to verify

    public static Verification Compare(float[] a, float[] b) => Compare(a, b, Size);

    /// <summary>Compares two n x n luma images (n = Size normally; 64 when one side was upsampled from a thumbnail, e.g. crop windows).</summary>
    public static Verification Compare(float[] a, float[] b, int n) => Compare(a, b, n, null);

    /// <summary>Only blocks that lie completely inside <paramref name="valid"/> take part (aligned overlap of a warped image).</summary>
    public static Verification CompareMasked(float[] a, float[] b, bool[] valid, int n) => Compare(a, b, n, valid);

    static Verification Compare(float[] a, float[] b, int n, bool[]? valid)
    {
        int Per = (n - Blk) / Step + 1;
        double sumCorr = 0, sumSsim = 0; int detailed = 0, agree = 0, all = 0;
        for (int by = 0; by < Per; by++)
            for (int bx = 0; bx < Per; bx++)
            {
                int x0 = bx * Step, y0 = by * Step;
                if (valid != null)
                {
                    bool full = true;
                    for (int y = 0; y < Blk && full; y++) for (int x = 0; x < Blk; x++) if (!valid[(y0 + y) * n + x0 + x]) { full = false; break; }
                    if (!full) continue;
                }
                double ma = 0, mb = 0;
                for (int y = 0; y < Blk; y++) for (int x = 0; x < Blk; x++) { int i = (y0 + y) * n + x0 + x; ma += a[i]; mb += b[i]; }
                ma /= Blk * Blk; mb /= Blk * Blk;
                double va = 0, vb = 0, cv = 0;
                for (int y = 0; y < Blk; y++) for (int x = 0; x < Blk; x++)
                { int i = (y0 + y) * n + x0 + x; double da = a[i] - ma, db = b[i] - mb; va += da * da; vb += db * db; cv += da * db; }
                va /= Blk * Blk - 1; vb /= Blk * Blk - 1; cv /= Blk * Blk - 1;
                sumSsim += (2 * ma * mb + C1) * (2 * cv + C2) / ((ma * ma + mb * mb + C1) * (va + vb + C2)); all++;
                bool da_ = va > DetailVar, db_ = vb > DetailVar;
                if (!da_ && !db_) continue;                                   // flat in both: no evidence either way
                detailed++;
                double r = da_ && db_ ? cv / Math.Sqrt(va * vb) : 0;          // detail in one image only: structure is absent in the other
                sumCorr += Math.Max(r, 0);
                if (r >= BlockCorr) agree++;
            }
        if (detailed == 0 || all == 0) return new Verification(false, 0, 0, all == 0 ? 0 : sumSsim / all, 0);
        double structure = sumCorr / detailed, agreement = (double)agree / detailed;
        bool ok = detailed >= MinBlocks && agreement >= MinAgreement && structure >= MinStructure;
        return new Verification(ok, structure, agreement, sumSsim / all, detailed);
    }
}
