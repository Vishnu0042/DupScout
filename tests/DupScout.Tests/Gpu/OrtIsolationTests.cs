using System.Reflection;
using System.Runtime.Loader;
using DupScout.Core.Analysis;
using DupScout.Core.Analysis.Embeddings;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;

namespace DupScout.Tests.Gpu;

/// <summary>
/// "ONNX Runtime is not loaded by discovery and the inert scan path" without depending on test order. The older test of that name has to skip whenever any earlier test in the
/// process loaded Microsoft.ML.OnnxRuntime (almost always, in a full run). Here the check runs in a private, collectible AssemblyLoadContext with its own copy of the test assembly
/// and DupScout.Core, whose loaded-assembly list starts empty; a positive control proves the check can see the library when it is loaded.
/// </summary>
public class OrtIsolationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dupscout-ortiso-" + Guid.NewGuid().ToString("N")[..8]);
    public OrtIsolationTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private sealed class Isolated(string path) : AssemblyLoadContext("ort-isolation", isCollectible: true)
    {
        private readonly AssemblyDependencyResolver _r = new(path);
        protected override Assembly? Load(AssemblyName name) { var p = _r.ResolveAssemblyToPath(name); return p == null ? null : LoadFromAssemblyPath(p); }
        protected override IntPtr LoadUnmanagedDll(string name) { var p = _r.ResolveUnmanagedDllToPath(name); return p == null ? IntPtr.Zero : LoadUnmanagedDllFromPath(p); }
    }

    private static object? Call(Isolated alc, Assembly asm, string method, params object[] args) =>
        asm.GetType(typeof(OrtIsolationProbe).FullName!)!.GetMethod(method, BindingFlags.Public | BindingFlags.Static)!.Invoke(null, args);

    [Fact]
    public void Onnxruntime_is_not_loaded_by_discovery_and_the_inert_scan_path_in_a_fresh_load_context()
    {
        var png = Path.Combine(_dir, "inert.png"); TestImages.SavePng(TestImages.Scene(1), png);
        var here = typeof(OrtIsolationTests).Assembly.Location;
        var alc = new Isolated(here);
        try
        {
            var asm = alc.LoadFromAssemblyPath(here);
            Assert.Equal("OK", Call(alc, asm, nameof(OrtIsolationProbe.InertPath), png));
            Assert.NotSame(typeof(AnalyzerRegistry).Assembly, alc.Assemblies.Single(a => a.GetName().Name == "DupScout.Core"));      // it really ran against its own copy of DupScout.Core
            Assert.Equal("loaded", Call(alc, asm, nameof(OrtIsolationProbe.ControlLoadsOnnxRuntime)));      // control: the same detection does see the library once it is used
        }
        finally { alc.Unload(); }
    }
}

/// <summary>Runs inside the isolated load context (its own copies of the assemblies).</summary>
public static class OrtIsolationProbe
{
    private static bool OrtLoadedHere() => AssemblyLoadContext.GetLoadContext(typeof(OrtIsolationProbe).Assembly)!.Assemblies.Any(a => a.GetName().Name == "Microsoft.ML.OnnxRuntime");

    public static string InertPath(string pngPath)
    {
        if (OrtLoadedHere()) return "FAIL: loaded before the check";
        var a = AnalyzerRegistry.Discover().OfType<ImageEmbeddingAnalyzer>().Single();
        if (a.Supports(".png")) return "FAIL: supports images without a model";
        var input = new AnalysisInput { File = new FileRecord { Id = 1, Path = pngPath, Extension = ".png", Size = new FileInfo(pngPath).Length, Category = FileCategory.Image }, Tools = new ToolLocator(), Log = NullLog.Instance, Limits = new PerformanceSettings().Resolve() };
        if (a.Extract(input, default) != null) return "FAIL: produced a result without a model";
        return OrtLoadedHere() ? "FAIL: Microsoft.ML.OnnxRuntime was loaded" : "OK";
    }

    public static string ControlLoadsOnnxRuntime()
    {
        _ = typeof(Microsoft.ML.OnnxRuntime.SessionOptions).Assembly;       // forces the managed library to load into this context
        return OrtLoadedHere() ? "loaded" : "not seen";
    }
}
