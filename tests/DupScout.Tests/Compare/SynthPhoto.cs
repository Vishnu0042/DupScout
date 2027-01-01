using OpenCvSharp;

namespace DupScout.Tests.Compare;

/// <summary>Synthetic "photographs" for the compare tests (multi-octave noise + shapes + text), all generated in code and written to a temp dir. Never touches real photos.</summary>
public static class SynthPhoto
{
    public static string TempDir()
    {
        var d = Path.Combine(Path.GetTempPath(), "dupscout-cmp-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(d); return d;
    }

    public static Mat Scene(int seed, int w = 1200, int h = 800)
    {
        var rnd = new Random(seed);
        using var acc = new Mat(h, w, MatType.CV_32FC3, Scalar.All(0));
        foreach (var (size, weight) in new[] { (3, 70.0), (6, 45.0), (12, 32.0), (24, 22.0), (48, 14.0), (96, 9.0) })
        {
            int sw = Math.Max(2, size * w / 300), sh = Math.Max(2, size * h / 300);
            using var small = new Mat(sh, sw, MatType.CV_32FC3);
            var data = new float[sw * sh * 3];
            for (int i = 0; i < data.Length; i++) data[i] = (float)(rnd.NextDouble() - 0.5);
            System.Runtime.InteropServices.Marshal.Copy(data, 0, small.Data, data.Length);
            using var big = new Mat(); Cv2.Resize(small, big, new Size(w, h), 0, 0, InterpolationFlags.Cubic);
            Cv2.AddWeighted(acc, 1, big, weight, 0, acc);
        }
        using var bgr = new Mat(); acc.ConvertTo(bgr, MatType.CV_8UC3, 1, 128);
        var img = bgr.Clone();
        for (int i = 0; i < 28; i++)
        {
            var c = new Scalar(rnd.Next(256), rnd.Next(256), rnd.Next(256));
            var p = new Point(rnd.Next(w), rnd.Next(h));
            int sz = (int)((0.03 + rnd.NextDouble() * 0.12) * Math.Min(w, h));
            switch (rnd.Next(4))
            {
                case 0: Cv2.Circle(img, p, sz, c, -1); break;
                case 1: Cv2.Rectangle(img, new Rect(p.X, p.Y, sz * 2, sz), c, -1); break;
                case 2: Cv2.Ellipse(img, p, new Size(sz, sz / 2), rnd.Next(180), 0, 360, c, -1); break;
                default: Cv2.Line(img, p, new Point(rnd.Next(w), rnd.Next(h)), c, 1 + sz / 12); break;
            }
        }
        string[] words = { "DupScout", "HOLIDAY", "Mountain 42", "Sunset", "kitchen", "2023", "Lake", "Fox & Hound", "Market", "Ride" };
        for (int i = 0; i < 24; i++)
            Cv2.PutText(img, words[rnd.Next(words.Length)], new Point(rnd.Next(w - 100), 40 + rnd.Next(h - 60)), HersheyFonts.HersheySimplex,
                0.6 + rnd.NextDouble() * 1.4, new Scalar(rnd.Next(256), rnd.Next(256), rnd.Next(256)), 1 + rnd.Next(3), LineTypes.AntiAlias);
        // sensor-like grain
        // (System.Random, not Cv2.Randn: OpenCV's RNG is thread-local and unseeded here, which would make the test pictures differ from run to run)
        var px = new byte[w * h * 3];
        System.Runtime.InteropServices.Marshal.Copy(img.Data, px, 0, px.Length);
        var nr = new Random(seed * 7919 + 17);
        for (int i = 0; i < px.Length; i++)
        {
            double g = (nr.NextDouble() + nr.NextDouble() + nr.NextDouble() - 1.5) * 2 * 3;   // ~N(0, 3)
            px[i] = (byte)Math.Clamp(px[i] + g, 0, 255);
        }
        System.Runtime.InteropServices.Marshal.Copy(px, 0, img.Data, px.Length);
        return img;
    }

    public static Mat Resize(Mat m, double k)
    {
        var r = new Mat(); Cv2.Resize(m, r, new Size((int)Math.Round(m.Width * k), (int)Math.Round(m.Height * k)), 0, 0, k < 1 ? InterpolationFlags.Area : InterpolationFlags.Cubic);
        return r;
    }

    public static Mat Crop(Mat m, double fx, double fy, double fw, double fh) =>
        new Mat(m, new Rect((int)(fx * m.Width), (int)(fy * m.Height), (int)(fw * m.Width), (int)(fh * m.Height))).Clone();

    /// <summary>Rotate the picture's content clockwise by <paramref name="degClockwise"/> on the same canvas (corners become black).</summary>
    public static Mat Rotate(Mat m, double degClockwise)
    {
        using var rot = Cv2.GetRotationMatrix2D(new Point2f(m.Width / 2f, m.Height / 2f), -degClockwise, 1.0);   // OpenCV: positive = counter-clockwise
        var o = new Mat(); Cv2.WarpAffine(m, o, rot, m.Size(), InterpolationFlags.Cubic, BorderTypes.Constant, Scalar.All(0));
        return o;
    }

    public static Mat Mirror(Mat m) { var o = new Mat(); Cv2.Flip(m, o, FlipMode.Y); return o; }

    public static Mat Watermark(Mat m)
    {
        var o = m.Clone();
        int w = m.Width, h = m.Height;
        var r = new Rect((int)(w * 0.72), (int)(h * 0.88), (int)(w * 0.24), (int)(h * 0.08));
        Cv2.Rectangle(o, r, new Scalar(255, 255, 255), -1);
        Cv2.PutText(o, "(c) Studio", new Point(r.X + 8, r.Y + r.Height - 12), HersheyFonts.HersheyDuplex, Math.Max(0.6, h / 700.0), new Scalar(20, 20, 200), 2, LineTypes.AntiAlias);
        return o;
    }

    public static Mat Brightness(Mat m, double gain, double bias) { var o = new Mat(); m.ConvertTo(o, MatType.CV_8UC3, gain, bias); return o; }

    public static string Save(Mat m, string path, int jpegQuality = 92)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".jpg" or ".jpeg") Cv2.ImWrite(path, m, new ImageEncodingParam(ImwriteFlags.JpegQuality, jpegQuality));
        else Cv2.ImWrite(path, m);
        if (!File.Exists(path)) throw new IOException("could not write " + path);
        return path;
    }
}
