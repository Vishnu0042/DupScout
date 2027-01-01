namespace DupScout.Core.Analysis.Media;

/// <summary>In-place iterative radix-2 complex FFT with precomputed twiddles and bit reversal. Holds no scratch state, so one instance may be shared across threads.</summary>
public sealed class Fft
{
    private readonly int _n;
    private readonly double[] _cos, _sin;
    private readonly int[] _rev;

    public Fft(int n)
    {
        if (n < 2 || (n & (n - 1)) != 0) throw new ArgumentException("n must be a power of two", nameof(n));
        _n = n;
        _cos = new double[n / 2]; _sin = new double[n / 2];
        for (int i = 0; i < n / 2; i++) { _cos[i] = Math.Cos(-2 * Math.PI * i / n); _sin[i] = Math.Sin(-2 * Math.PI * i / n); }
        _rev = new int[n];
        int bits = System.Numerics.BitOperations.Log2((uint)n);
        for (int i = 0; i < n; i++)
        {
            int r = 0;
            for (int b = 0; b < bits; b++) if ((i & (1 << b)) != 0) r |= 1 << (bits - 1 - b);
            _rev[i] = r;
        }
    }

    public int Size => _n;

    public void Transform(double[] re, double[] im)
    {
        for (int i = 0; i < _n; i++)
        {
            int j = _rev[i];
            if (j > i) { (re[i], re[j]) = (re[j], re[i]); (im[i], im[j]) = (im[j], im[i]); }
        }
        for (int len = 2; len <= _n; len <<= 1)
        {
            int half = len >> 1, step = _n / len;
            for (int i = 0; i < _n; i += len)
                for (int k = 0, t = 0; k < half; k++, t += step)
                {
                    double wr = _cos[t], wi = _sin[t];
                    int a = i + k, b = a + half;
                    double xr = re[b] * wr - im[b] * wi, xi = re[b] * wi + im[b] * wr;
                    re[b] = re[a] - xr; im[b] = im[a] - xi;
                    re[a] += xr; im[a] += xi;
                }
        }
    }
}
