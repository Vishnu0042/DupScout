using System.Buffers.Binary;
using System.Security.Cryptography;

namespace DupScout.Core.Ai.Faces;

/// <summary>
/// One face found in a photo (all positions 0..1 of the upright picture). <see cref="Embedding"/> is the unit-length 128-number face template
/// (null when the face was too small to describe reliably). Landmarks: right eye, left eye, nose, right mouth corner, left mouth corner (x,y each).
/// </summary>
public sealed record FaceRecord(float Score, float X, float Y, float W, float H, float[] Landmarks, float SizePx, float Sharpness, float[]? Embedding)
{
    public FaceBox Box => new(X, Y, W, H, Score);
    public float CenterX => X + W / 2;
    public float CenterY => Y + H / 2;

    /// <summary>How far the head is turned, 0 (frontal) to about 1 (profile): the nose's offset between the eyes.</summary>
    public float Turn
    {
        get
        {
            var l = Landmarks; if (l.Length < 10) return 1;
            float ex = l[2] - l[0], ey = l[3] - l[1], eye = MathF.Sqrt(ex * ex + ey * ey); if (eye < 1e-6f) return 1;
            float mx = (l[0] + l[2]) / 2, my = (l[1] + l[3]) / 2;
            float proj = ((l[4] - mx) * ex + (l[5] - my) * ey) / eye;     // nose along the eye line, from the eye midpoint
            return MathF.Min(1.5f, MathF.Abs(proj) / eye * 2);
        }
    }
}

/// <summary>Quality grading of a face for identity work. Good faces may start or join groups; weak faces are only attached to a group they clearly match; unusable faces have no template.</summary>
public enum FaceGrade { Unusable, Weak, Good }

public static class FaceQuality
{
    public const float MinEmbedPx = 28, GoodPx = 44, GoodScore = 0.85f, GoodSharp = 25f, GoodTurn = 0.62f;
    public static FaceGrade Grade(FaceRecord f)
    {
        if (f.Embedding == null) return FaceGrade.Unusable;
        return f.SizePx >= GoodPx && f.Score >= GoodScore && f.Sharpness >= GoodSharp && f.Turn <= GoodTurn ? FaceGrade.Good : FaceGrade.Weak;
    }
    /// <summary>0..1, for choosing a representative picture of a person.</summary>
    public static float Rank(FaceRecord f) => Math.Min(1f, f.SizePx / 160f) * 0.4f + Math.Min(1f, f.Sharpness / 150f) * 0.3f + (1f - Math.Min(1f, f.Turn)) * 0.2f + f.Score * 0.1f;
}

/// <summary>
/// Binary form of a photo's faces in the feature cache. Face templates are personal data: the whole blob is encrypted with the Windows account (DPAPI, current user),
/// so a copy of the database file is unreadable on another account or computer. Unreadable data counts as "not analysed" and is never guessed.
/// </summary>
public static class FaceBlob
{
    const byte Protected = 0xF1, Plain = 0xF0;
    static readonly byte[] Entropy = "DupScout.faces.v1"u8.ToArray();
    public const int Dim = 128;
    /// <summary>Tests can store plain blobs (DPAPI is per user); production never does.</summary>
    public static bool Encrypt = true;

    public static byte[] Write(IReadOnlyList<FaceRecord> faces)
    {
        int per = 15 * 4 + 8 + 1 + Dim * 4;
        var inner = new byte[3 + faces.Count * per]; inner[0] = 1; BinaryPrimitives.WriteUInt16LittleEndian(inner.AsSpan(1), (ushort)faces.Count); int o = 3;
        void F(float v) { BinaryPrimitives.WriteSingleLittleEndian(inner.AsSpan(o), v); o += 4; }
        foreach (var f in faces)
        {
            F(f.Score); F(f.X); F(f.Y); F(f.W); F(f.H); for (int i = 0; i < 10; i++) F(i < f.Landmarks.Length ? f.Landmarks[i] : 0); F(f.SizePx); F(f.Sharpness);
            inner[o++] = (byte)(f.Embedding != null ? 1 : 0);
            if (f.Embedding != null) for (int i = 0; i < Dim; i++) F(f.Embedding[i]);
        }
        var body = inner.AsSpan(0, o).ToArray();
        if (!Encrypt) return Prepend(Plain, body);
        return Prepend(Protected, ProtectedData.Protect(body, Entropy, DataProtectionScope.CurrentUser));
    }

    static byte[] Prepend(byte tag, byte[] b) { var r = new byte[b.Length + 1]; r[0] = tag; Buffer.BlockCopy(b, 0, r, 1, b.Length); return r; }

    /// <summary>The faces, or null when the blob is empty, damaged or was written under another Windows account.</summary>
    public static List<FaceRecord>? Read(byte[] blob)
    {
        if (blob.Length < 4) return null;
        byte[] b;
        try
        {
            var body = blob.AsSpan(1).ToArray();
            b = blob[0] == Protected ? ProtectedData.Unprotect(body, Entropy, DataProtectionScope.CurrentUser) : blob[0] == Plain ? body : Array.Empty<byte>();
        }
        catch (CryptographicException) { return null; }
        if (b.Length < 3 || b[0] != 1) return null;
        int n = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(1)), o = 3;
        var list = new List<FaceRecord>(n);
        try
        {
            float F() { var v = BinaryPrimitives.ReadSingleLittleEndian(b.AsSpan(o)); o += 4; return v; }
            for (int i = 0; i < n; i++)
            {
                float s = F(), x = F(), y = F(), w = F(), h = F(); var lm = new float[10]; for (int k = 0; k < 10; k++) lm[k] = F();
                float px = F(), sh = F(); bool has = b[o++] == 1; float[]? e = null;
                if (has) { e = new float[Dim]; for (int k = 0; k < Dim; k++) e[k] = F(); }
                list.Add(new FaceRecord(s, x, y, w, h, lm, px, sh, e));
            }
        }
        catch (ArgumentOutOfRangeException) { return null; }
        return o == b.Length ? list : null;
    }
}
