namespace DupScout.Tests.Gpu;

/// <summary>Minimal protobuf writer + hand-built ONNX models (no python, no downloads). Deterministic pseudo-random weights.</summary>
public sealed class Pb
{
    private readonly List<byte> _b = new();
    public byte[] ToArray() => _b.ToArray();

    private void Varint(ulong v) { while (v >= 0x80) { _b.Add((byte)(v | 0x80)); v >>= 7; } _b.Add((byte)v); }
    private void Tag(int field, int wire) => Varint((ulong)(field << 3 | wire));
    public Pb Int(int field, long v) { Tag(field, 0); Varint((ulong)v); return this; }
    public Pb Bytes(int field, byte[] v) { Tag(field, 2); Varint((ulong)v.Length); _b.AddRange(v); return this; }
    public Pb Str(int field, string v) => Bytes(field, System.Text.Encoding.UTF8.GetBytes(v));
    public Pb Msg(int field, Pb m) => Bytes(field, m.ToArray());
    public Pb Float(int field, float v) { Tag(field, 5); _b.AddRange(BitConverter.GetBytes(v)); return this; }
}

public static class OnnxModelBuilder
{
    /// <summary>
    /// Image -> (Conv 3x3 stride 2 + ReLU) x channels.Length -> [AveragePool k] -> Flatten. Input [N or fixedBatch,3,size,size], output [N, C*g*g].
    /// strides (default all 2) lets a model be made much heavier. poolKernel 0 = GlobalAveragePool (embedding = C dims). size must make the last feature map divisible by poolKernel.
    /// </summary>
    public static byte[] ConvNet(int size, int[] channels, int poolKernel, int seed = 1, int? fixedBatch = null, int[]? strides = null)
    {
        var rnd = new Random(seed);
        var nodes = new List<Pb>(); var inits = new List<Pb>();
        string prev = "input"; int cin = 3, spatial = size;
        for (int i = 0; i < channels.Length; i++)
        {
            int cout = channels[i], st = strides?[i] ?? 2;
            var w = new float[cout * cin * 9];
            double std = Math.Sqrt(2.0 / (cin * 9));
            for (int k = 0; k < w.Length; k++) w[k] = (float)(Gauss(rnd) * std);
            inits.Add(Tensor($"w{i}", new long[] { cout, cin, 3, 3 }, w));
            inits.Add(Tensor($"b{i}", new long[] { cout }, new float[cout]));
            nodes.Add(Node("Conv", new[] { prev, $"w{i}", $"b{i}" }, new[] { $"c{i}" },
                Ints("kernel_shape", 3, 3), Ints("strides", st, st), Ints("pads", 1, 1, 1, 1)));
            nodes.Add(Node("Relu", new[] { $"c{i}" }, new[] { $"r{i}" }));
            prev = $"r{i}"; cin = cout; if (st == 2) spatial = (spatial + 1) / 2;
        }
        int dim;
        if (poolKernel == 0) { nodes.Add(Node("GlobalAveragePool", new[] { prev }, new[] { "pool" })); dim = cin; }
        else { nodes.Add(Node("AveragePool", new[] { prev }, new[] { "pool" }, Ints("kernel_shape", poolKernel, poolKernel), Ints("strides", poolKernel, poolKernel))); int g = spatial / poolKernel; dim = cin * g * g; }
        nodes.Add(Node("Flatten", new[] { "pool" }, new[] { "embedding" }, new Pb().Str(1, "axis").Int(3, 1).Int(20, 2)));

        var graph = new Pb();
        foreach (var n in nodes) graph.Msg(1, n);
        graph.Str(2, "embed");
        foreach (var t in inits) graph.Msg(5, t);
        graph.Msg(11, ValueInfo("input", fixedBatch, 3, size, size));
        graph.Msg(12, ValueInfo("embedding", fixedBatch, dim));
        return new Pb().Int(1, 8).Str(2, "dupscout-tests").Msg(8, new Pb().Int(2, 13)).Msg(7, graph).ToArray();
    }

    private static double Gauss(Random r) => Math.Sqrt(-2 * Math.Log(1 - r.NextDouble())) * Math.Cos(2 * Math.PI * r.NextDouble());

    private static Pb Node(string op, string[] ins, string[] outs, params Pb[] attrs)
    {
        var n = new Pb();
        foreach (var i in ins) n.Str(1, i);
        foreach (var o in outs) n.Str(2, o);
        n.Str(4, op);
        foreach (var a in attrs) n.Msg(5, a);
        return n;
    }

    private static Pb Ints(string name, params long[] v)
    {
        var a = new Pb().Str(1, name);
        foreach (var x in v) a.Int(8, x);
        return a.Int(20, 7);                                  // AttributeType.INTS
    }

    private static Pb Tensor(string name, long[] dims, float[] data)
    {
        var t = new Pb();
        foreach (var d in dims) t.Int(1, d);
        var raw = new byte[data.Length * 4]; Buffer.BlockCopy(data, 0, raw, 0, raw.Length);
        return t.Int(2, 1).Str(8, name).Bytes(9, raw);        // FLOAT, raw_data
    }

    /// <summary>dims after the batch dim are static; batch is dynamic ("N") unless fixedBatch is given.</summary>
    private static Pb ValueInfo(string name, int? fixedBatch, params int[] rest)
    {
        var shape = new Pb();
        shape.Msg(1, fixedBatch != null ? new Pb().Int(1, fixedBatch.Value) : new Pb().Str(2, "N"));
        foreach (var d in rest) shape.Msg(1, new Pb().Int(1, d));
        var tensorType = new Pb().Int(1, 1).Msg(2, shape);
        return new Pb().Str(1, name).Msg(2, new Pb().Msg(1, tensorType));
    }
}
