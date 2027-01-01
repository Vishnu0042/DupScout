namespace DupScout.Core.Analysis.Images;

/// <summary>
/// What the verification stage concluded about one candidate pair, in the exact form the result builder consumes:
/// the pixel check (null for wide-tier candidates), whether it was rescued as a crop, and the geometric proof (null when geometry did not run).
/// Doubles are stored as raw IEEE bits, so a reused verdict renders the same wording and the same numbers as a fresh one.
/// <see cref="GeoUnavailable"/>: geometry was due but one picture is readable and has fewer than 12 usable local features (a stable property of the file, unlike a failure to read it).
/// <see cref="Mode"/>, <see cref="Kind"/>, <see cref="Orient"/> and <see cref="KIsA"/> describe *how* the pair was checked; a stored verdict is only reused for an identical check.
/// </summary>
public sealed record ImageVerdict(int Mode, int Kind, int Orient, bool KIsA, Verification? Pixel, bool ViaCrop, GeoResult? Geo, bool GeoUnavailable = false)
{
    const byte Format = 2;

    public byte[] Serialize()
    {
        using var ms = new MemoryStream(160);
        using (var w = new BinaryWriter(ms))
        {
            w.Write(Format); w.Write((byte)Mode); w.Write((byte)Kind); w.Write((byte)Orient); w.Write(KIsA); w.Write(ViaCrop);
            w.Write((byte)((Pixel != null ? 1 : 0) | (Geo != null ? 2 : 0) | (GeoUnavailable ? 4 : 0)));
            if (Pixel is { } v) { w.Write(v.Verified); w.Write(v.Structure); w.Write(v.Agreement); w.Write(v.Ssim); w.Write(v.TexturedBlocks); }
            if (Geo is { } g)
            {
                w.Write(g.Verified); w.Write(g.Matches); w.Write(g.Inliers); w.Write(g.Overlap); w.Write(g.RotationDeg); w.Write(g.Scale);
                w.Write(g.Mirrored); w.Write(g.Model); w.Write(g.Agreement); w.Write(g.Structure); w.Write(g.Blocks);
            }
        }
        return ms.ToArray();
    }

    /// <summary>Null for anything that is not exactly a payload of this format (a damaged or foreign row is simply re-verified).</summary>
    public static ImageVerdict? Parse(byte[] data)
    {
        try
        {
            using var r = new BinaryReader(new MemoryStream(data));
            if (r.ReadByte() != Format) return null;
            int mode = r.ReadByte(), kind = r.ReadByte(), orient = r.ReadByte(); bool kIsA = r.ReadBoolean(), via = r.ReadBoolean();
            int has = r.ReadByte();
            Verification? px = null; GeoResult? geo = null;
            if ((has & 1) != 0) px = new Verification(r.ReadBoolean(), r.ReadDouble(), r.ReadDouble(), r.ReadDouble(), r.ReadInt32());
            if ((has & 2) != 0)
            {
                bool ok = r.ReadBoolean(); int matches = r.ReadInt32(), inliers = r.ReadInt32();
                double overlap = r.ReadDouble(), rot = r.ReadDouble(), scale = r.ReadDouble(); bool mir = r.ReadBoolean(); string model = r.ReadString();
                double agr = r.ReadDouble(), st = r.ReadDouble(); int blocks = r.ReadInt32();
                geo = new GeoResult(ok, matches, inliers, overlap, rot, scale, mir, model, agr, st, blocks);
            }
            return r.BaseStream.Position == r.BaseStream.Length ? new ImageVerdict(mode, kind, orient, kIsA, px, via, geo, (has & 4) != 0) : null;
        }
        catch (Exception ex) when (ex is EndOfStreamException or IOException or ArgumentException or FormatException) { return null; }
    }
}
