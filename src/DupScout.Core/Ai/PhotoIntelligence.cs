using System.Threading.Channels;
using DupScout.Core.Ai.Faces;
using DupScout.Core.Analysis;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;
using DupScout.Core.Scanning;
using DupScout.Core.Storage;

namespace DupScout.Core.Ai;

public sealed record PhotoHit(long FileId, string Path, float Score);
public sealed record IndexOptions(bool Similar, bool Text, bool Objects, bool Faces, bool Quality = false);
public sealed record IndexProgress(string Stage, int Done, int Total, string? Current, int Step = 0, int Steps = 0);
/// <summary>One indexed photo as the Photos page browses it: file facts plus what the optional models found (kinds, people / pet counts). Nothing here identifies a person. Technical = the measured flags (null = not measured yet, empty = measured and fine); Quality = the measurement itself; MarkedFine = the user said this photo is fine (flags then stay out of the filters); Sig = content signature that decisions about the photo are keyed by; Unmeasurable = the analysis ran and the picture could not be read (damaged or unsupported), so measuring it again would change nothing.</summary>
public sealed record PhotoInfo(long Id, string Path, long Size, DateTime ModifiedUtc, int Width, int Height, IReadOnlyList<string> Kinds, int People, int Pets, int Faces, IReadOnlyList<string>? Technical = null, PhotoQuality? Quality = null, bool MarkedFine = false, string? Sig = null, bool Unmeasurable = false);
/// <summary>How many of the listed photos each model has already looked at.</summary>
public sealed record PhotoStats(int Photos, int Similar, int Text, int Objects, int Faces);
/// <summary>Exactly what person-related data is stored: face boxes (5 numbers each) and the user's own labels.</summary>
public sealed record FaceDataSummary(int PhotosWithFaces, int FaceBoxes, long Bytes);
public sealed record IndexSummary(int Photos, int NewlyAnalysed, int FromCache, int Failed, IReadOnlyList<string> Engines, IReadOnlyList<string> Notes);

/// <summary>
/// Photo Intelligence: optional, local, never part of duplicate detection. Indexes the pictures of chosen folders with whichever optional models are
/// installed (similar-photo embeddings, text search embeddings, object and face boxes) into the same cache as scans, then answers queries from it.
/// Semantic similarity is reported as such and never as a duplicate. Nothing leaves the computer; engines are created only when needed and released on demand.
/// </summary>
public sealed class PhotoIntelligence : IDisposable
{
    private readonly Store _store; private readonly ModelStore _models; private readonly ILog _log; private readonly ToolLocator _tools;
    private readonly FeaturePipeline _pipe;
    private readonly object _gate = new();
    private DinoEmbedder? _dino; private SigLipEmbedder? _clip; private ObjectDetector? _obj; private FaceDetector? _face; private FaceEngine? _people;
    private GpuMemoryGuard? _guard; private int _guardAdapter = -2;
    private Dictionary<string, float[]>? _textCache;
    private (string Key, long[] Ids, float[][] Vecs)? _clipMatrix; private (string Key, Dictionary<long, string> Best)? _kindCache;
    public AiDevice Device { get; set; } = AiDevice.Auto;
    /// <summary>Optional ceiling for the video memory all AI models together may use (null = whatever Windows grants). Models beyond it unload the least recently used one or run on the CPU.</summary>
    public long? VideoMemoryLimitBytes { get; set; }

    public PhotoIntelligence(Store store, ModelStore models, ILog log, ToolLocator tools)
    { _store = store; _models = models; _log = log; _tools = tools; _pipe = new FeaturePipeline(store, log, tools); }

    public bool Has(ModelRole r) => r switch { ModelRole.SimilarPhotos => Usable("dinov2-small"), ModelRole.TextSearch => Usable("siglip2-b16"),
        ModelRole.Objects => Usable("yolox-m"), ModelRole.Faces => Usable("yunet"), ModelRole.FaceRecognition => Usable("yunet") && Usable("sface"), _ => false };

    // ---------------- model provenance and integrity (5.1) ----------------
    private readonly HashSet<string> _damaged = new(); private readonly object _damagedGate = new();
    bool Usable(string id) { if (!_models.IsInstalled(id)) return false; lock (_damagedGate) return !_damaged.Contains(id); }

    /// <summary>Models whose files failed the hash check in this session: not used until they are installed again or verified OK.</summary>
    public IReadOnlyList<string> DamagedModels() { lock (_damagedGate) return _damaged.ToList(); }

    /// <summary>
    /// Hash-checks every installed model that has no current check (installed by 5.0, or changed on disk) and receipts the good ones. A model that fails is switched off
    /// (see <see cref="DamagedModels"/>) so damaged weights are never used silently. Returns only the failures. Several GB take a few seconds; done once per model.
    /// </summary>
    public IReadOnlyList<VerifyResult> VerifyPendingModels(IProgress<string>? note = null, CancellationToken ct = default)
    {
        var bad = new List<VerifyResult>();
        foreach (var m in _models.NeedingVerification())
        {
            note?.Report($"Checking the files of {m.Name}...");
            var v = _models.Verify(m, null, ct);
            if (v.Ok) { lock (_damagedGate) _damaged.Remove(m.Id); }
            else { lock (_damagedGate) _damaged.Add(m.Id); bad.Add(v); _log.Warn($"Model {m.Id} failed its checksum check: {v.Summary}"); }
        }
        return bad;
    }

    /// <summary>A verification result from the models page: remembers whether the model may be used.</summary>
    public void NoteVerification(VerifyResult v) { lock (_damagedGate) { if (v.Ok || !v.Installed) _damaged.Remove(v.ModelId); else _damaged.Add(v.ModelId); } }

    /// <summary>
    /// Drops stored results whose model is no longer the installed one (see <see cref="ModelProvenance"/>) and records the model now installed. Call after a model was installed, imported,
    /// removed or when the app starts; indexing calls it first. Returns what was dropped.
    /// </summary>
    public IReadOnlyList<ProvenanceChange> ReconcileModels()
    {
        lock (_damagedGate) _damaged.RemoveWhere(id => ModelCatalog.Find(id) is not { } cm || !_models.State(cm).Installed || !_models.State(cm).Unverified);      // installed again (fresh receipt) or removed: no longer suspect
        var changes = ModelProvenance.Reconcile(_store, _models, _log, DropResultsOfKind);
        if (changes.Count > 0) InvalidateCaches();
        return changes;
    }

    void DropResultsOfKind(string kind)
    {
        _store.ClearFeatureKinds(kind);
        if (kind == AiKinds.People) { _store.ReplaceAutoLinks(Array.Empty<FaceLink>()); Groups.Invalidate(); }       // templates and automatic groups go with the model that made them; names and your corrections stay
        lock (_gate) { _textCache = null; }
    }

    /// <summary>A model was removed: deletes what it produced (index entries, and for face recognition the templates and automatic groups) and forgets which model made it.</summary>
    public void RemoveResultsOf(ModelRole role)
    {
        // by model, not by role: YuNet also helps make the face templates, so removing it drops those as well as the face boxes
        foreach (var m in ModelCatalog.All.Where(m => m.Role == role))
            foreach (var kind in ModelProvenance.KindsOf(m.Id)) { DropResultsOfKind(kind); _store.ClearModelKey(kind); }
        InvalidateCaches();
    }

    /// <summary>What each running engine actually uses ("CPU" or "GPU (DirectML ...)"), plus any fallback reason.</summary>
    public IReadOnlyList<string> EngineReport() => EngineStatuses().Select(e => $"{e.Task}: {e.Device}{(e.Reason != null ? " (" + e.Reason + ")" : "")}").ToList();

    /// <summary>One loaded model and where it really runs, as measured when it was loaded (never derived from the settings).</summary>
    public sealed record EngineStatus(string Task, string ModelId, string Device, bool OnGpu, string? AdapterName, string? AdapterId, BindingState? Binding, string? BindingDetail, string? Reason, bool CpuByDesign);

    static EngineStatus StatusOf(string task, string model, AiSession s) =>
        new(task, model, s.Provider, s.OnGpu, s.Adapter?.Name, s.Adapter?.StableId, s.Binding?.State, s.Binding?.Detail, s.FallbackReason, false);

    /// <summary>Loaded models with their verified device. Models that always run on the CPU by design (the 0.2 MB face detector, the int8 text side) are listed as such, so nothing is implied that was not verified.</summary>
    public IReadOnlyList<EngineStatus> EngineStatuses()
    {
        var l = new List<EngineStatus>();
        lock (_gate)
        {
            if (_dino != null) l.Add(StatusOf("Similar photos", "dinov2-small", _dino.Session));
            if (_clip != null)
            {
                if (_clip.VisionSessionIfLoaded is { } vs) l.Add(StatusOf("Search by description (pictures)", "siglip2-b16", vs));
                if (_clip.TextLoaded) l.Add(new("Search by description (typed text)", "siglip2-b16", "CPU", false, null, null, null, null, "int8 text model: DirectML cannot run integer operations; a query is a few milliseconds", true));
            }
            if (_obj != null) l.Add(StatusOf("Objects, people and pets", "yolox-m", _obj.Session));
            if (_people != null) l.Add(new("Faces and people", "yunet + sface", "CPU", false, null, null, null, null, "run by OpenCV on the processor (about 10 ms per face); the face models are small and have no graphics-card path here", true));
            if (_face != null) l.Add(new("Face boxes", "yunet", "CPU", false, null, null, null, null, "0.2 MB model run by OpenCV, which has no graphics-card path here", true));
        }
        return l;
    }

    /// <summary>The device a model should be loaded on: the chosen one if its measured video memory fits (least recently used models are unloaded to make room), otherwise the CPU.</summary>
    AiDevice DeviceFor(string id, Action unload)
    {
        if (Device.Mode == GpuMode.Off) return Device;
        var sel = GpuSelector.Resolve(Device);
        if (sel.Adapter == null)
        {
            if (Device.Strict) throw new GpuUnavailableException(sel.Error ?? "No suitable graphics card is available.");
            return Device;
        }
        int? adapter = sel.Adapter.Index;
        if (_guard == null || _guardAdapter != adapter) { _guard = GpuMemoryGuard.ForAdapter(adapter.Value, VideoMemoryLimitBytes); _guardAdapter = adapter.Value; }
        long need = (long)(ModelCatalog.Find(id)?.VramMb ?? 0) * 1048576;
        if (_guard.TryReserve(id, need, unload)) return Device;
        if (Device.Strict) throw new GpuUnavailableException($"Not enough video memory on {sel.Adapter.Name} to load {id} (it needs about {need / 1048576} MB; Windows currently grants this program less). Dedicated GPU only does not move it to the CPU. Close programs that use the graphics card, or choose Automatic in Settings.");
        _log.Warn($"Not enough video memory for {id}; it will run on the CPU.");
        return AiDevice.Cpu;
    }
    void Touch(string id) => _guard?.Touch(id);

    DinoEmbedder Dino()
    {
        lock (_gate)
        {
            if (_dino != null) { Touch("dinov2-small"); return _dino; }
            var dev = DeviceFor("dinov2-small", () => { _dino?.Dispose(); _dino = null; });
            return _dino = new DinoEmbedder(AiSession.Create(_models.PathOf("dinov2-small", "model.onnx"), dev, _log, DinoEmbedder.Probe));
        }
    }
    SigLipEmbedder Clip()
    {
        lock (_gate)
        {
            if (_clip != null) { Touch("siglip2-b16"); return _clip; }
            // image side: GPU allowed (fp32, checked against the CPU once), loaded only when a picture is embedded; typing a description must not put 425 MB on the graphics card.
            // Text side: int8, always CPU (DirectML cannot run integer operations: measured native crash with int8 CLIP), and a query takes only milliseconds.
            return _clip = new SigLipEmbedder(() =>
                {
                    var dev = DeviceFor("siglip2-b16", () => { _clip?.Dispose(); _clip = null; });
                    return AiSession.Create(_models.PathOf("siglip2-b16", "vision_model.onnx"), dev, _log, SigLipEmbedder.Probe);
                },
                () => AiSession.Create(_models.PathOf("siglip2-b16", "text_model_int8.onnx"), AiDevice.Cpu, _log),
                () => new SigLipTokenizer(_models.PathOf("siglip2-b16", "tokenizer.json")));
        }
    }
    ObjectDetector Obj()
    {
        lock (_gate)
        {
            if (_obj != null) { Touch("yolox-m"); return _obj; }
            var dev = DeviceFor("yolox-m", () => { _obj?.Dispose(); _obj = null; });
            return _obj = new ObjectDetector(AiSession.Create(_models.PathOf("yolox-m", "yolox_m.onnx"), dev, _log, ObjectDetector.Probe));
        }
    }
    FaceDetector Face() { lock (_gate) return _face ??= new FaceDetector(_models.PathOf("yunet", "face_detection_yunet_2023mar.onnx")); }
    FaceEngine People() { lock (_gate) return _people ??= new FaceEngine(_models.PathOf("yunet", "face_detection_yunet_2023mar.onnx"), _models.PathOf("sface", "face_recognition_sface_2021dec.onnx")); }

    /// <summary>People grouping and corrections (needs the face templates made by indexing with the face models installed).</summary>
    public PeopleService Groups => _groups ??= new PeopleService(_store, _log);
    private PeopleService? _groups;

    /// <summary>Video memory the guard currently accounts for (bytes) and the models it holds; for tests and the models page.</summary>
    public (long Bytes, IReadOnlyList<string> Models) GpuAccounting() { lock (_gate) return (_guard?.RegisteredBytes ?? 0, _guard?.LoadedIds ?? Array.Empty<string>()); }

    /// <summary>Frees every loaded model (GPU memory included). Engines are re-created on next use.</summary>
    public void ReleaseEngines()
    {
        lock (_gate) { _dino?.Dispose(); _clip?.Dispose(); _obj?.Dispose(); _face?.Dispose(); _people?.Dispose(); _dino = null; _clip = null; _obj = null; _face = null; _people = null; _guard = null; _guardAdapter = -2; }
    }

    private readonly CancellationTokenSource _disposing = new(); private readonly ManualResetEventSlim _idle = new(true); private int _active;

    /// <summary>Indexes the pictures of the folders. Cancelling stops after the photos in flight; everything finished is saved, so the next run continues where this one stopped. Disposing the object (the app closing) stops a run the same way and waits for it, so no model is released while a worker is still inside it.</summary>
    public async Task<IndexSummary> IndexAsync(IReadOnlyList<string> folders, IndexOptions what, PerformanceSettings perf, IProgress<IndexProgress>? progress, CancellationToken ct)
    {
        if (Interlocked.Increment(ref _active) == 1) _idle.Reset();
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposing.Token);
            return await IndexCoreAsync(folders, what, perf, progress, linked.Token);
        }
        finally { try { InvalidateCaches(); Groups.Invalidate(); } catch { } if (Interlocked.Decrement(ref _active) == 0) _idle.Set(); }      // also after a cancelled or failed run: results saved so far must show up
    }

    private async Task<IndexSummary> IndexCoreAsync(IReadOnlyList<string> folders, IndexOptions what, PerformanceSettings perf, IProgress<IndexProgress>? progress, CancellationToken ct)
    {
        var limits = perf.Resolve(); var notes = new List<string>(); var engines = new List<string>();
        // 0. results of another model are never mixed with this run's: drop them first; and models that were never hash-checked are checked once (a damaged one is switched off)
        try
        {
            ReconcileModels();
            progress?.Report(new IndexProgress("Checking model files", 0, 0, null, 0, 0));
            foreach (var bad in VerifyPendingModels(null, ct)) notes.Add(bad.Summary);
            ReconcileModels();
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { _log.Warn("Model check failed: " + ex.Message); }
        // 1. list the pictures (read-only walk; same filters as scans: hidden/system/links skipped, nothing downloaded from the cloud)
        progress?.Report(new IndexProgress("Listing pictures", 0, 0, null, 0, 0));
        var so = new ScanOptions { Roots = folders.ToList(), Performance = perf, MinSizeBytes = 1 };
        var chan = Channel.CreateBounded<FileRecord>(new BoundedChannelOptions(20_000) { SingleReader = true });
        var en = new FileEnumerator(so, _log);
        var producer = Task.Run(async () => { try { await en.RunAsync(chan.Writer, new ScanControl(), ct); } finally { chan.Writer.TryComplete(); } }, ct);
        var photos = new List<FileRecord>(); var batch = new List<FileRecord>(2000);
        void Flush() { if (batch.Count == 0) return; _store.UpsertFiles(batch, 0, touchScan: false); photos.AddRange(batch); batch.Clear(); }
        await foreach (var f in chan.Reader.ReadAllAsync(ct)) if (f.Category == FileCategory.Image) { batch.Add(f); if (batch.Count >= 2000) Flush(); }
        Flush(); await producer;
        if (en.Inaccessible > 0) notes.Add($"{en.Inaccessible} folder(s) could not be read.");
        // Dedicated GPU only: load the models up front so an unusable card is reported as one clear error, not as hundreds of "could not be processed" pictures
        if (Device.Strict)
        {
            if (what.Similar && Has(ModelRole.SimilarPhotos)) Dino();
            if (what.Text && Has(ModelRole.TextSearch)) Clip().EnsureVision();
            if (what.Objects && Has(ModelRole.Objects)) Obj();
        }
        int analysed = 0, cached = 0, failed = 0;
        var gate = new SemaphoreSlim(1);
        int steps = (what.Similar && Has(ModelRole.SimilarPhotos) ? 1 : 0) + (what.Text && Has(ModelRole.TextSearch) ? 1 : 0) + (what.Objects && Has(ModelRole.Objects) ? 1 : 0) + (what.Faces && Has(ModelRole.Faces) ? 1 : 0) + (what.Quality ? 1 : 0), step = 0;
        async Task Run(string title, AiAnalyzer a)
        {
            ct.ThrowIfCancellationRequested();
            int done = 0, plan = 0; step++;
            var st = await _pipe.EnsureAsync(a, photos, limits, gate, new ScanControl(), ct,
                onPlan: (todo, total) => { plan = todo; progress?.Report(new IndexProgress(title, 0, todo, null, step, steps)); },
                onFile: f => progress?.Report(new IndexProgress(title, Interlocked.Increment(ref done), plan, f.Path, step, steps)),
                onError: (p, ex) => _log.Warn($"{title}: {p}: {ex.Message}"));
            analysed += st.Extracted; cached += st.CacheHits; failed += st.Failed;
            if (st.Failed > 0) notes.Add($"{title}: {st.Failed} picture(s) could not be processed.");
        }
        if (what.Similar && Has(ModelRole.SimilarPhotos)) { await Run("Similar photos", new DinoAnalyzer(Dino)); engines.Add("Similar photos: " + (_dino?.Provider ?? "not needed: all results were saved earlier")); }
        if (what.Text && Has(ModelRole.TextSearch)) { await Run("Search by description", new SigLipAnalyzer(Clip)); engines.Add("Search by description: " + (_clip?.Provider ?? "not needed: all results were saved earlier")); }
        if (what.Objects && Has(ModelRole.Objects)) { await Run("Objects and people", new ObjectsAnalyzer(Obj)); engines.Add("Objects: " + (_obj?.Provider ?? "not needed: all results were saved earlier")); }
        if (what.Faces && Has(ModelRole.FaceRecognition)) { await Run("Faces and people", new PeopleAnalyzer(People)); engines.Add("Faces and people: CPU"); Groups.Invalidate(); }
        else if (what.Faces && Has(ModelRole.Faces)) { await Run("Faces", new FacesAnalyzer(Face)); engines.Add("Faces: CPU"); }
        if (what.Quality) await Run("Photo quality", new QualityAnalyzer());
        if (what.Similar && !Has(ModelRole.SimilarPhotos)) notes.Add("Similar photos needs the DINOv2 model (Settings > AI models).");
        if (what.Text && !Has(ModelRole.TextSearch)) notes.Add("Search by description needs the SigLIP 2 model.");
        if (what.Objects && !Has(ModelRole.Objects)) notes.Add("Objects and people needs the YOLOX-M model.");
        if (what.Faces && !Has(ModelRole.Faces)) notes.Add("Faces needs the YuNet model.");
        _textCache = null; InvalidateCaches(); Groups.Invalidate();
        progress?.Report(new IndexProgress("Done", photos.Count, photos.Count, null, steps, steps));
        return new IndexSummary(photos.Count, analysed, cached, failed, engines, notes);
    }

    // ---------------- queries (all from the local cache) ----------------
    private List<(FileRecord File, T Data)> Load<T>(string kind, IReadOnlyList<string> roots, Func<byte[], T?> read) where T : class
    {
        var files = _store.ListImages(roots);
        var data = _store.LoadFeatureData(kind, files.Select(f => f.Id).ToHashSet());
        var present = new List<FileRecord>(data.Count); var blobs = new List<byte[]>(data.Count);
        foreach (var f in files) if (data.TryGetValue(f.Id, out var b) && b.Length > 0) { present.Add(f); blobs.Add(b); }
        data = null!;
        var parsed = BlobDecryption.ReadAll(blobs, read);        // face blobs are encrypted: reading them is the slow part, so it runs on a few threads
        var res = new List<(FileRecord, T)>(present.Count);
        for (int i = 0; i < present.Count; i++) if (parsed[i] is { } v) res.Add((present[i], v));
        return res;
    }

    /// <summary>Photos that look like <paramref name="path"/> (cosine of DINOv2 embeddings, best first). A similarity, never a duplicate verdict.</summary>
    public IReadOnlyList<PhotoHit> SimilarTo(string path, IReadOnlyList<string> roots, int top = 60, float minCosine = 0.55f)
    {
        var all = Load(AiKinds.Dino, roots, AiBlob.ReadVector);
        float[]? q = all.FirstOrDefault(x => string.Equals(x.File.Path, path, StringComparison.OrdinalIgnoreCase)).Data ?? (Has(ModelRole.SimilarPhotos) ? Dino().Embed(path) : null);
        if (q == null) return Array.Empty<PhotoHit>();
        return all.Where(x => !string.Equals(x.File.Path, path, StringComparison.OrdinalIgnoreCase))
            .Select(x => new PhotoHit(x.File.Id, x.File.Path, Preprocess.Dot(q, x.Data))).Where(h => h.Score >= minCosine).OrderByDescending(h => h.Score).Take(top).ToList();
    }

    /// <summary>The description-search vectors of the indexed photos under <paramref name="roots"/>, kept in memory (about 3 KB per photo) until the next indexing run.</summary>
    private (long[] Ids, float[][] Vecs) ClipMatrix(IReadOnlyList<string> roots)
    {
        var key = string.Join("|", roots) + "#" + _store.FeatureCount(AiKinds.Clip);
        lock (_gate) if (_clipMatrix is { } m && m.Key == key) return (m.Ids, m.Vecs);
        var all = Load(AiKinds.Clip, roots, AiBlob.ReadVector);
        var ids = all.Select(x => x.File.Id).ToArray(); var vecs = all.Select(x => x.Data).ToArray();
        lock (_gate) _clipMatrix = (key, ids, vecs);
        return (ids, vecs);
    }

    /// <summary>Forgets the in-memory vectors and kinds (after indexing, or when a model was removed).</summary>
    public void InvalidateCaches() { lock (_gate) { _clipMatrix = null; _kindCache = null; _faceCounts = null; _faceData = null; } }

    /// <summary>Measured technical quality (sharpness, brightness, exposure) of the analysed photos under <paramref name="roots"/>, by file id. Photos not measured yet are absent.</summary>
    public IReadOnlyDictionary<long, PhotoQuality> QualityOf(IReadOnlyList<string> roots)
    {
        var files = _store.ListImages(roots); var data = _store.LoadFeatureData(AiKinds.Quality, files.Select(f => f.Id).ToHashSet());
        var d = new Dictionary<long, PhotoQuality>(); foreach (var (id, b) in data) if (b.Length > 0 && PhotoQuality.FromBlob(b) is { } q) d[id] = q; return d;
    }

    /// <summary>Photos matching a description, best first. Scores are cosines (only the ranking is meaningful, never a percentage).</summary>
    public IReadOnlyList<PhotoHit> Search(string text, IReadOnlyList<string> roots, int top = 400)
    {
        var (ids, vecs) = ClipMatrix(roots);
        if (ids.Length == 0 || string.IsNullOrWhiteSpace(text)) return Array.Empty<PhotoHit>();
        var q = TextVec("a photo of " + text.Trim());
        var q2 = TextVec(text.Trim());
        var scores = new float[ids.Length];
        for (int i = 0; i < ids.Length; i++) scores[i] = Math.Max(Preprocess.Dot(q, vecs[i]), Preprocess.Dot(q2, vecs[i]));
        var order = Enumerable.Range(0, ids.Length).OrderByDescending(i => scores[i]).Take(top).ToList();
        var paths = _store.ListImages(roots).ToDictionary(f => f.Id, f => f.Path);
        return order.Where(i => paths.ContainsKey(ids[i])).Select(i => new PhotoHit(ids[i], paths[ids[i]], scores[i])).ToList();
    }

    float[] TextVec(string t)
    {
        lock (_gate) { _textCache ??= new(); if (_textCache.TryGetValue(t, out var v)) return v; }
        var e = Clip().EmbedText(t);
        lock (_gate) _textCache![t] = e; return e;
    }

    /// <summary>Broad categories chosen by comparing each photo with a short list of descriptions (zero-shot). Returns category -> photos, strongest first.</summary>
    public static readonly (string Name, string Prompt)[] Categories =
    {
        ("Screenshots", "a screenshot of a computer or phone screen"), ("Documents", "a photo of a document or a page of text"),
        ("Landscapes", "a photo of a landscape with mountains, fields or sea"), ("Pets and animals", "a photo of a pet or an animal"),
        ("Vehicles", "a photo of a car, truck, motorcycle or train"), ("People", "a photo of people"),
        ("Food", "a photo of food or a meal"), ("Buildings", "a photo of a building or a city street"), ("Indoors", "a photo of the inside of a room"),
        ("Night and sky", "a photo of the night sky, stars or space"),
    };

    public IReadOnlyDictionary<string, IReadOnlyList<PhotoHit>> Classify(IReadOnlyList<string> roots, float minShare = 0.40f)
    {
        var (ids, vecs) = ClipMatrix(roots);
        var paths = _store.ListImages(roots).ToDictionary(f => f.Id, f => f.Path);
        var res = Categories.ToDictionary(c => c.Name, _ => new List<PhotoHit>());
        foreach (var (id, name, p) in BestKinds(ids, vecs, minShare)) if (paths.TryGetValue(id, out var path)) res[name].Add(new PhotoHit(id, path, p));
        return res.ToDictionary(k => k.Key, k => (IReadOnlyList<PhotoHit>)k.Value.OrderByDescending(h => h.Score).ToList());
    }

    private IEnumerable<(long Id, string Name, float P)> BestKinds(long[] ids, float[][] vecs, float minShare)
    {
        var tv = Categories.Select(c => TextVec(c.Prompt)).ToArray();
        for (int n = 0; n < ids.Length; n++)
        {
            var v = vecs[n];
            var logits = tv.Select(t => 100f * Preprocess.Dot(t, v)).ToArray();     // the model's learned temperature is about 100
            var mx = logits.Max(); var ex = logits.Select(l => MathF.Exp(l - mx)).ToArray(); var sum = ex.Sum();
            int best = Array.IndexOf(ex, ex.Max()); float p = ex[best] / sum;
            if (p >= minShare) yield return (ids[n], Categories[best].Name, p);
        }
    }

    /// <summary>Photos containing at least <paramref name="minCount"/> objects of the given COCO class names. Score = best detection confidence.</summary>
    public IReadOnlyList<PhotoHit> WithObjects(IReadOnlyCollection<string> classNames, IReadOnlyList<string> roots, int minCount = 1)
    {
        var idx = classNames.Select(n => Array.IndexOf(Coco.Names, n)).Where(i => i >= 0).ToHashSet();
        return Load(AiKinds.Objects, roots, AiBlob.ReadObjects)
            .Select(x => (x.File, hits: x.Data.Where(o => idx.Contains(o.Class)).ToList())).Where(x => x.hits.Count >= minCount)
            .Select(x => new PhotoHit(x.File.Id, x.File.Path, x.hits.Max(h => h.Score))).OrderByDescending(h => h.Score).ToList();
    }

    public int CountPeople(string path) => ObjectsOf(path).Count(o => o.Class == 0);

    /// <summary>The object boxes stored for one photo (empty when it was not analysed).</summary>
    public IReadOnlyList<ObjectBox> ObjectsOf(string path)
    {
        var f = _store.FindImage(path); if (f == null) return Array.Empty<ObjectBox>();
        var d = _store.LoadFeatureData(AiKinds.Objects, new HashSet<long> { f.Id });
        return d.TryGetValue(f.Id, out var b) && AiBlob.ReadObjects(b) is { } l ? l : Array.Empty<ObjectBox>();
    }

    /// <summary>The face boxes stored for one photo (empty when none were found or people features never ran).</summary>
    public IReadOnlyList<FaceBox> FacesOf(string path)
    {
        var f = _store.FindImage(path); if (f == null) return Array.Empty<FaceBox>();
        var pd = _store.LoadFeatureData(AiKinds.People, new HashSet<long> { f.Id });
        if (pd.TryGetValue(f.Id, out var pb) && FaceBlob.Read(pb) is { } pl) return pl.Select(x => x.Box).ToList();
        var d = _store.LoadFeatureData(AiKinds.Faces, new HashSet<long> { f.Id });
        return d.TryGetValue(f.Id, out var b) && AiBlob.ReadFaces(b) is { } l ? l : Array.Empty<FaceBox>();
    }

    /// <summary>What is stored about faces right now: how many photos have boxes, how many boxes (5 numbers each) and how many bytes.</summary>
    public FaceDataSummary FaceData()
    {
        var key = _store.FeatureCount(AiKinds.People) + "#" + _store.FeatureCount(AiKinds.Faces);     // decrypting every stored blob takes seconds at 100,000 photos: kept until the stored face data changes
        lock (_gate) if (_faceData is { } c && c.Key == key) return c.Summary;
        int photos = 0, boxes = 0; long bytes = 0;
        var plain = _store.LoadAllFeatureData(AiKinds.Faces); foreach (var b in plain) bytes += b.Length;
        foreach (var l in BlobDecryption.ReadAll(plain, AiBlob.ReadFaces)) if (l is { Count: > 0 }) { photos++; boxes += l.Count; }
        plain = null!;
        var people = _store.LoadAllFeatureData(AiKinds.People); foreach (var b in people) bytes += b.Length;
        foreach (var l in BlobDecryption.ReadAll(people, FaceBlob.Read)) if (l is { Count: > 0 }) { photos++; boxes += l.Count; }
        var res = new FaceDataSummary(photos, boxes, bytes);
        lock (_gate) _faceData = (key, res);
        return res;
    }
    private (string Key, FaceDataSummary Summary)? _faceData;

    /// <summary>How many of the photos under <paramref name="roots"/> each model has already analysed.</summary>
    public PhotoStats Stats(IReadOnlyList<string> roots)
    {
        var ids = _store.ListImages(roots).Select(f => f.Id).ToHashSet();
        int N(string kind) => _store.FeatureIds(kind).Count(ids.Contains);
        return new PhotoStats(ids.Count, N(AiKinds.Dino), N(AiKinds.Clip), N(AiKinds.Objects), Math.Max(N(AiKinds.Faces), N(AiKinds.People)));
    }

    /// <summary>The COCO classes counted as pets and animals.</summary>
    public static readonly IReadOnlySet<int> PetClasses = Coco.Groups["Pets and animals"].Select(n => Array.IndexOf(Coco.Names, n)).ToHashSet();

    /// <summary>Every indexed photo under <paramref name="roots"/> with its kinds (broad categories from the description model and detected object groups), people and pet counts. <paramref name="classify"/> = false skips the broad categories (no model needed, fast) so a page can show the photos first.</summary>
    public IReadOnlyList<PhotoInfo> Catalog(IReadOnlyList<string> roots, bool classify = true)
    {
        var files = _store.ListImages(roots);
        var ids = files.Select(f => f.Id).ToHashSet();
        var qual = _store.LoadFeatureData(AiKinds.Quality, ids); var objs = _store.LoadFeatureData(AiKinds.Objects, ids); var fine = _store.QualityFineSigs();
        Dictionary<long, string> best = new();
        if (classify && Has(ModelRole.TextSearch) && _store.FeatureCount(AiKinds.Clip) > 0)
        {
            var key = string.Join("|", roots) + "#" + _store.FeatureCount(AiKinds.Clip);
            lock (_gate) if (_kindCache is { } k && k.Key == key) best = k.Best;
            if (best.Count == 0)
            {
                try { var (cid, cv) = ClipMatrix(roots); best = BestKinds(cid, cv, 0.40f).ToDictionary(x => x.Id, x => x.Name); lock (_gate) _kindCache = (key, best); }
                catch (Exception e) { _log.Warn("Photo kinds could not be computed: " + e.Message); }
            }
        }
        var groups = Coco.Groups.Select(g => (g.Key, set: g.Value.Select(n => Array.IndexOf(Coco.Names, n)).ToHashSet())).ToList();
        var list = new List<PhotoInfo>(files.Count);
        var faceCount = FaceCounts(roots, files, ids);       // the Photos page asks twice per load (before and after the kinds are known): the counts are kept until the stored face data changes
        for (int fi = 0; fi < files.Count; fi++)
        {
            var f = files[fi];
            var kinds = new List<string>(3); int people = 0, pets = 0, nf = faceCount[fi];
            if (best.TryGetValue(f.Id, out var bk)) kinds.Add(bk);
            if (objs.TryGetValue(f.Id, out var ob) && AiBlob.ReadObjects(ob) is { } ol)
            {
                people = ol.Count(o => o.Class == 0); pets = ol.Count(o => PetClasses.Contains(o.Class));
                foreach (var (g, set) in groups) if (ol.Any(o => set.Contains(o.Class)) && !kinds.Contains(g)) kinds.Add(g);
            }
            List<string>? tech = null; PhotoQuality? pq = null;     // measured technical flags (null = not measured yet)
            if (qual.TryGetValue(f.Id, out var qb) && qb.Length > 0 && PhotoQuality.FromBlob(qb) is { } measured) { pq = measured; tech = new(2); if (pq.Blurry) tech.Add(PhotoFlags.Blurry); if (pq.Dark) tech.Add(PhotoFlags.Dark); if (pq.Overexposed) tech.Add(PhotoFlags.Over); }
            bool unmeasurable = pq == null && qual.TryGetValue(f.Id, out var qe) && qe.Length == 0;       // an empty result is the "tried and failed" marker of the analysis step
            string sig = ContentSig(f);
            list.Add(new PhotoInfo(f.Id, f.Path, f.Size, f.ModifiedUtc, f.Meta?.Width ?? 0, f.Meta?.Height ?? 0, kinds, people, pets, nf, tech, pq, fine.Contains(sig), sig, unmeasurable));
        }
        return list;
    }

    /// <summary>Content signature a decision about a photo is keyed by: size + quick hash (computed by every scan and analysis); a photo that was never hashed falls back to its path.</summary>
    public static string ContentSig(FileRecord f) => f.QuickHash != null ? $"{f.Size}:{f.QuickHash}" : "path:" + f.Path.ToLowerInvariant();

    /// <summary>"This photo is fine": it stops being listed as blurry / too dark / over-exposed (measurement and file untouched). Follows the photo by content signature. Returns how many marks changed.</summary>
    public int MarkQualityFine(IEnumerable<string> sigs, bool fine) { var l = sigs.Where(x => !string.IsNullOrEmpty(x)).Distinct().ToList(); _store.SetQualityFine(l, fine); return l.Count; }

    private (string Key, Dictionary<long, int> Counts)? _faceCounts;

    /// <summary>Faces per photo: from the face-recognition results when the photo has them, otherwise from the plain face boxes. Reading means decrypting every stored face blob, so it runs on a few threads and the result is kept.</summary>
    private int[] FaceCounts(IReadOnlyList<string> roots, IReadOnlyList<FileRecord> files, HashSet<long> ids)
    {
        var key = string.Join("|", roots) + "#" + _store.FeatureCount(AiKinds.People) + "#" + _store.FeatureCount(AiKinds.Faces);
        Dictionary<long, int>? counts = null;
        lock (_gate) if (_faceCounts is { } c && c.Key == key) counts = c.Counts;
        if (counts == null)
        {
            var faces = _store.LoadFeatureData(AiKinds.Faces, ids); var ppl = _store.LoadFeatureData(AiKinds.People, ids);
            var n = new int[files.Count];
            void One(int i)
            {
                var id = files[i].Id;
                if (ppl.TryGetValue(id, out var pb) && FaceBlob.Read(pb) is { } pl) n[i] = pl.Count;
                else if (faces.TryGetValue(id, out var fb) && AiBlob.ReadFaces(fb) is { } fl) n[i] = fl.Count;
            }
            if (ppl.Count + faces.Count < 64) for (int i = 0; i < files.Count; i++) One(i);
            else Parallel.For(0, files.Count, new ParallelOptions { MaxDegreeOfParallelism = BlobDecryption.Threads }, One);
            counts = new Dictionary<long, int>(files.Count);
            for (int i = 0; i < files.Count; i++) if (n[i] > 0) counts[files[i].Id] = n[i];
            lock (_gate) _faceCounts = (key, counts);
        }
        var res = new int[files.Count];
        for (int i = 0; i < files.Count; i++) res[i] = counts.GetValueOrDefault(files[i].Id);
        return res;
    }

    /// <summary>Face boxes (0..1 relative) stored for each indexed photo under the roots; photos without faces are omitted.</summary>
    public IReadOnlyList<(FileRecord File, IReadOnlyList<FaceBox> Faces)> PhotosWithFaces(IReadOnlyList<string> roots)
    {
        var plain = Load(AiKinds.Faces, roots, AiBlob.ReadFaces).Where(x => x.Data.Count > 0).ToDictionary(x => x.File.Id, x => (x.File, (IReadOnlyList<FaceBox>)x.Data));
        foreach (var x in Load(AiKinds.People, roots, FaceBlob.Read).Where(x => x.Data.Count > 0)) plain[x.File.Id] = (x.File, (IReadOnlyList<FaceBox>)x.Data.Select(f => f.Box).ToList());
        return plain.Values.ToList();
    }

    public void Dispose()
    {
        try { _disposing.Cancel(); } catch (ObjectDisposedException) { }
        _idle.Wait(TimeSpan.FromSeconds(8));      // a worker inside a native model session must finish before the session is released
        ReleaseEngines();
    }
}
