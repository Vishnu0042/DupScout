using DupScout.Core.Ai;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace DupScout.Tests.Ai;

/// <summary>
/// ONNX Runtime profiling must only ever write where it is told to. 5.0.0 set EnableProfiling before ProfileOutputPathPrefix in one object initialiser, which silently kept the
/// default prefix and wrote onnxruntime_profile_*.json into the working directory (found in the repository root).
/// </summary>
public class OnnxProfilingTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dupscout-prof-" + Guid.NewGuid().ToString("N")[..8]);
    public OnnxProfilingTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    // ---- a hand-assembled ONNX model: y = Identity(x), float[4] ----
    static byte[] Varint(long v) { var l = new List<byte>(); while (v >= 0x80) { l.Add((byte)(v | 0x80)); v >>= 7; } l.Add((byte)v); return l.ToArray(); }
    static byte[] Field(int no, long v) => Varint(no << 3).Concat(Varint(v)).ToArray();
    static byte[] Field(int no, byte[] payload) => Varint((no << 3) | 2).Concat(Varint(payload.Length)).Concat(payload).ToArray();
    static byte[] Field(int no, string s) => Field(no, System.Text.Encoding.UTF8.GetBytes(s));
    static byte[] Cat(params byte[][] p) => p.SelectMany(x => x).ToArray();
    static byte[] ValueInfo(string name) => Cat(Field(1, name), Field(2, Field(1, Cat(Field(1, 1), Field(2, Field(1, Field(1, 4)))))));
    static byte[] IdentityModel() => Cat(Field(1, 8),
        Field(8, Field(2, 13)),
        Field(7, Cat(Field(1, Cat(Field(1, "x"), Field(2, "y"), Field(4, "Identity"))), Field(2, "g"), Field(11, ValueInfo("x")), Field(12, ValueInfo("y")))));

    static void RunOnce(InferenceSession s)
    {
        using var r = s.Run(new[] { NamedOnnxValue.CreateFromTensor("x", new DenseTensor<float>(new float[] { 1, 2, 3, 4 }, new[] { 4 })) });
        Assert.Equal(4, r.First().AsTensor<float>().Length);
    }

    [Fact]
    public void Profiling_options_write_the_profile_under_the_given_prefix_and_nowhere_else()
    {
        var model = Path.Combine(_dir, "id.onnx"); File.WriteAllBytes(model, IdentityModel());
        var prefix = Path.Combine(_dir, "prof-test");
        string file;
        using (var so = AiSession.ProfilingOptions(prefix))
        using (var s = new InferenceSession(model, so)) { RunOnce(s); file = s.EndProfiling(); }
        Assert.StartsWith(prefix, Path.GetFullPath(file), StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(file));
        // the profile records operator names and timings, never a model or photo path
        string text; using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) using (var sr = new StreamReader(fs)) text = sr.ReadToEnd(); Assert.DoesNotContain(_dir, text, StringComparison.OrdinalIgnoreCase); Assert.DoesNotContain("id.onnx", text);
        Assert.Contains("Identity", text);
    }

    [Fact]
    public void The_profile_reader_works_on_a_profile_made_by_the_production_options()
    {
        var model = Path.Combine(_dir, "id2.onnx"); File.WriteAllBytes(model, IdentityModel());
        string file;
        using (var so = AiSession.ProfilingOptions(Path.Combine(_dir, "p2")))
        using (var s = new InferenceSession(model, so)) { RunOnce(s); file = s.EndProfiling(); }
        var (gpu, cpu, share) = DupScout.Core.Hardware.GpuTest.ReadProfile(file);
        Assert.Equal(0, gpu); Assert.True(cpu >= 1); Assert.Equal(0, share);
    }

    [Fact]
    public void No_production_code_enables_profiling_except_through_the_prefix_first_helper()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory); while (root != null && !File.Exists(Path.Combine(root.FullName, "DupScout.sln"))) root = root.Parent;
        var hits = new List<string>();
        foreach (var f in Directory.EnumerateFiles(Path.Combine(root!.FullName, "src"), "*.cs", SearchOption.AllDirectories))
        {
            if (f.Contains(@"\obj\") || f.Contains(@"\bin\")) continue;
            var lines = File.ReadAllLines(f);
            for (int i = 0; i < lines.Length; i++) if (lines[i].Contains("EnableProfiling") && !lines[i].TrimStart().StartsWith("///") && !lines[i].TrimStart().StartsWith("//")) hits.Add($"{Path.GetFileName(f)}:{i + 1}: {lines[i].Trim()}");
        }
        Assert.Single(hits); Assert.Contains("AiSession.cs", hits[0]); Assert.Contains("so.EnableProfiling = true", hits[0]);
        var src = File.ReadAllText(Path.Combine(root.FullName, "src", "DupScout.Core", "Ai", "AiSession.cs"));
        Assert.True(src.IndexOf("so.ProfileOutputPathPrefix = profilePrefix", StringComparison.Ordinal) is var a and > 0 && a < src.IndexOf("so.EnableProfiling = true", StringComparison.Ordinal), "the prefix must be set before profiling is enabled");
    }
}
