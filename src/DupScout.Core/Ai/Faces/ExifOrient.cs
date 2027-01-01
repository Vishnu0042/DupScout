using DupScout.Core.Compare;

namespace DupScout.Core.Ai.Faces;

/// <summary>
/// EXIF orientation. WIC (like the rest of DupScout's decoding) returns the stored pixels, so a phone photo taken upright is a sideways image to a detector.
/// Face finding therefore turns the pixels the way every photo viewer does before it looks for faces.
/// </summary>
public static class ExifOrient
{
    /// <summary>EXIF orientation 1..8 (1 = as stored). Anything unreadable, missing or out of range is 1.</summary>
    public static int Read(string path)
    {
        try { var o = JpegReader.Read(path).Exif.Orientation; return o is >= 1 and <= 8 ? o.Value : 1; }
        catch { return 1; }
    }

    /// <summary>Returns the pixels as displayed for the EXIF orientation (2 mirror, 3 turn 180, 4 flip, 5 transpose, 6 turn 90 clockwise, 7 transverse, 8 turn 270 clockwise). Orientation 1 returns the input.</summary>
    public static (byte[] Bgra, int W, int H) Apply(byte[] src, int w, int h, int orientation)
    {
        if (orientation is < 2 or > 8) return (src, w, h);
        bool swap = orientation >= 5;
        int ow = swap ? h : w, oh = swap ? w : h;
        var dst = new byte[ow * oh * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int dx, dy;
                switch (orientation)
                {
                    case 2: dx = w - 1 - x; dy = y; break;
                    case 3: dx = w - 1 - x; dy = h - 1 - y; break;
                    case 4: dx = x; dy = h - 1 - y; break;
                    case 5: dx = y; dy = x; break;
                    case 6: dx = h - 1 - y; dy = x; break;
                    case 7: dx = h - 1 - y; dy = w - 1 - x; break;
                    default: dx = y; dy = w - 1 - x; break;   // 8
                }
                Buffer.BlockCopy(src, (y * w + x) * 4, dst, (dy * ow + dx) * 4, 4);
            }
        return (dst, ow, oh);
    }
}
