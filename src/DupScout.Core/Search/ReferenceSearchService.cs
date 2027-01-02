using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using DupScout.Core.Analysis;
using DupScout.Core.Analysis.Media;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;
using DupScout.Core.Scanning;
using DupScout.Core.Storage;

namespace DupScout.Core.Search;

/// <summary>
/// Find files related to ONE reference file inside chosen locations.
/// Staged so that expensive work happens only for viable candidates:
///  1 enumerate (metadata only) -> keep files that can be exact (same size, any type) or similar (same content family; size is NEVER used to rule out similarity)
///  2 exact: quick hash then SHA-256 only for same-size candidates
///  3 similarity: per compatible analyzer, features come from the shared SQLite cache (extracted once, reused by library scans and later searches),
///    video/audio are pre-filtered by duration; then the analyzer's own indexed matcher runs on [reference + candidates]
///  4 classify conservatively (MatchClassifier), rank, persist.
/// Never modifies or opens any file for writing; the reference is hashed read-only and kept in memory only.
/// Errors: missing reference => FileNotFoundException; no readable search location => DirectoryNotFoundException;
/// everything else (unreadable files, missing ffmpeg, changed files) is reported in Warnings. Cancel returns partial results with Cancelled=true.
/// </summary>
public sealed class ReferenceSearchService
{
    private const long ReferenceId = -1;
    private readonly Store _store; private readonly ILog _log; private readonly ToolLocator _tools;
    private readonly IReadOnlyList<IContentAnalyzer> _analyzers; private readonly FeaturePipeline _pipeline;

    public ReferenceSearchService(Store store, ILog log, ToolLocator tools, IReadOnlyList<IContentAnalyzer>? analyzers = null)
    {
        _store = store; _log = log; _tools = tools; _analyzers = analyzers ?? AnalyzerRegistry.Discover();
        _pipeline = new FeaturePipeline(store, log, tools);
    }

    // ---------------------------------------------------------------- describe
    public Task<ReferenceInfo> DescribeAsync(string path, CancellationToken ct = default) => Task.Run(() =>
    {
        var warnings = new List<string>();
        var rec = new FileRecord { Path = path, Extension = System.IO.Path.GetExtension(path).ToLowerInvariant(), Id = ReferenceId };
        rec.Category = FileTypes.Classify(rec.Extension);
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) { warnings.Add("The file does not exist (or cannot be accessed)."); return new ReferenceInfo(rec, rec.Category, TypeName(rec), "Not available", warnings); }
            rec.Size = fi.Length; rec.CreatedUtc = fi.CreationTimeUtc; rec.ModifiedUtc = fi.LastWriteTimeUtc; rec.Attributes = fi.Attributes;
        }
        catch (Exception ex) { warnings.Add("Cannot read file information: " + ex.Message); return new ReferenceInfo(rec, rec.Category, TypeName(rec), "Not available", warnings); }

        var usable = _analyzers.Where(a => a.Category == rec.Category && a.Supports(rec.Extension)).ToList();
        string support;
        if (rec.Category == FileCategory.Other || usable.Count == 0)
        {
            support = "Exact copies only (byte-identical, verified by SHA-256)";
            warnings.Add(rec.Category == FileCategory.Other
                ? "This file type has no content analysis: only byte-identical copies can be found."
                : "No content analyser supports this specific format: only byte-identical copies can be found.");
        }
        else if (rec.Category is FileCategory.Video or FileCategory.Audio && !_tools.HasFfmpeg)
        {
            support = "Exact copies only (ffmpeg not found)";
            warnings.Add("ffmpeg/ffprobe were not found, so similar " + rec.Category.ToString().ToLowerInvariant() + " detection is unavailable. Exact copies are still found. See Settings > Tools folder.");
        }
        else
        {
            support = "Exact copies + " + rec.Category switch
            {
                FileCategory.Image => "visually similar images (resized, converted, re-compressed, rotated, mirrored, cropped, lightly edited)",
                FileCategory.Video => "similar videos (re-encoded, resized, best-effort trims)",
                FileCategory.Audio => "same audio in other formats/bitrates",
                FileCategory.Document => "same or slightly edited text, also across formats",
                FileCategory.Archive => "archives with the same or overlapping contents",
                _ => "similar files"
            };
            var a = usable.First();
            try
            {
                var fr = a.Extract(new AnalysisInput { File = rec, Tools = _tools, Log = _log, Limits = new PerformanceSettings().Resolve(), ExternalProcessGate = new SemaphoreSlim(1) }, ct);
                if (fr == null) { warnings.Add("The file could not be read as " + rec.Category.ToString().ToLowerInvariant() + " (damaged, encrypted or an unsupported codec): only byte-identical copies can be found."); support = "Exact copies only (content could not be analysed)"; }
                else rec.Meta = fr.Meta;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { warnings.Add("Analysis failed: " + ex.Message); }
        }
        return new ReferenceInfo(rec, rec.Category, TypeName(rec), support, warnings);
    }, ct);

    private static string TypeName(FileRecord r) => r.Category switch
    {
        FileCategory.Image => "Image", FileCategory.Video => "Video", FileCategory.Audio => "Audio", FileCategory.Document => "Document",
        FileCategory.Archive => "Archive", _ => string.IsNullOrEmpty(r.Extension) ? "File" : "File (" + r.Extension.TrimStart('.').ToUpperInvariant() + ")"
    };

    // ---------------------------------------------------------------- run
    /// <summary>Runs on the thread pool: never blocks the caller, even while paused or hashing a huge reference.</summary>
    public Task<ReferenceSearchResult> RunAsync(ReferenceSearchOptions o, IProgress<RefSearchProgress>? progress = null,
        ScanControl? control = null, CancellationToken ct = default) => Task.Run(() => RunCoreAsync(o, progress, control, ct), CancellationToken.None);

    private async Task<ReferenceSearchResult> RunCoreAsync(ReferenceSearchOptions o, IProgress<RefSearchProgress>? progress,
        ScanControl? control = null, CancellationToken ct = default)
    {
        control ??= new ScanControl();
        if (string.IsNullOrWhiteSpace(o.ReferencePath) || !File.Exists(o.ReferencePath))
            throw new FileNotFoundException("The reference file was not found: " + o.ReferencePath, o.ReferencePath);
        if (o.Roots.Count == 0) throw new ArgumentException("Choose at least one folder or drive to search.", nameof(o));
        var warnings = new List<string>();
        var roots = new List<string>();
        foreach (var r in o.Roots)
        {
            try { if (Directory.Exists(r)) { using var _ = Directory.EnumerateFileSystemEntries(r).GetEnumerator(); roots.Add(r); } else warnings.Add($"Search location not found: {r}"); }
            catch (Exception ex) { warnings.Add($"Search location cannot be read: {r} ({ex.Message})"); }
        }
        if (roots.Count == 0) throw new DirectoryNotFoundException("None of the selected search locations can be read. " + string.Join(" ", warnings));

        var sw = Stopwatch.StartNew();
        var limits = o.Performance.Resolve();
        var run = new RunState(progress, sw);
        run.Stage(RefSearchStage.Preparing, "Reading the reference file");

        // reference fingerprint (streamed, read-only)
        var fi = new FileInfo(o.ReferencePath);
        var reference = new FileRecord
        {
            Id = ReferenceId, Path = fi.FullName, Size = fi.Length, Extension = fi.Extension.ToLowerInvariant(), CreatedUtc = fi.CreationTimeUtc,
            ModifiedUtc = fi.LastWriteTimeUtc, Attributes = fi.Attributes
        };
        reference.Category = FileTypes.Classify(reference.Extension);
        DateTime refMtime = reference.ModifiedUtc; long refSize = reference.Size;
        FileIdentity refId = default;
        long searchId = _store.BeginRefSearch(o, reference, reference.Category);
        var matches = new ConcurrentDictionary<long, RefMatch>();     // by candidate file id
        long enumerated = 0, exactCands = 0, simCands = 0, analyzed = 0, cacheHits = 0;
        bool cancelled = false;
        using var tickerCts = new CancellationTokenSource();
        var tick = Task.Run(async () => { using var t = new PeriodicTimer(TimeSpan.FromMilliseconds(250)); try { while (await t.WaitForNextTickAsync(tickerCts.Token)) run.Push(matches.Count); } catch (OperationCanceledException) { } });

        try
        {
            for (int attempt = 0; ; attempt++)       // a reference edited while being read is re-read once, then reported
            {
                var cur = new FileInfo(reference.Path);
                reference.Size = cur.Length; reference.ModifiedUtc = cur.LastWriteTimeUtc;
                if (reference.Size == 0) { warnings.Add("The reference file is empty (0 bytes); empty files are not matched."); break; }
                try
                {
                    (reference.QuickHash, refId) = Hasher.QuickHash(reference.Path, reference.Size);
                    var (sha, id2) = Hasher.Sha256(reference.Path, reference.Size, reference.ModifiedUtc, ct, null, () => control.WaitIfPaused(ct));
                    reference.Sha256 = sha; refId = id2; reference.VolumeSerial = id2.VolumeSerial; reference.FileIndex = id2.FileIndex;
                    break;
                }
                catch (FileChangedException) when (attempt == 0) { warnings.Add("The reference file changed while it was being read, so it was read again."); }
            }
            refSize = reference.Size; refMtime = reference.ModifiedUtc;

            // ---- 1. enumerate + stage-1 candidate filtering
            run.Stage(RefSearchStage.Enumerating, "Looking through the selected locations");
            var usable = _analyzers.Where(a => a.Category == reference.Category && a.Supports(reference.Extension)).ToList();
            bool wantSimilar = o.Mode == SearchMode.ExactAndSimilar && reference.Category != FileCategory.Other && usable.Count > 0 && reference.Size > 0;
            if (o.Mode == SearchMode.ExactAndSimilar && reference.Category is FileCategory.Video or FileCategory.Audio && !_tools.HasFfmpeg)
            { wantSimilar = false; warnings.Add("ffmpeg/ffprobe not found: only exact copies were searched (no similar " + reference.Category.ToString().ToLowerInvariant() + " detection)."); }
            if (o.Mode == SearchMode.ExactAndSimilar && !wantSimilar && reference.Category != FileCategory.Other && usable.Count == 0)
                warnings.Add("No content analyser supports this format: only exact copies were searched.");

            var scanOpts = new ScanOptions
            {
                Roots = roots, ExcludeFolders = o.ExcludeFolders, IncludeHidden = o.IncludeHidden, ExcludeSystemFolders = o.ExcludeSystemFolders,
                FollowReparsePoints = o.FollowReparsePoints, Recursive = o.Recursive, MinSizeBytes = 1, Performance = o.Performance
            };
            var include = new HashSet<string>(o.IncludeExtensions.Select(NormExt), StringComparer.OrdinalIgnoreCase);
            var exclude = new HashSet<string>(o.ExcludeExtensions.Select(NormExt), StringComparer.OrdinalIgnoreCase);
            var candidates = new List<FileRecord>(); var seen = new HashSet<long>();
            var chan = Channel.CreateBounded<FileRecord>(new BoundedChannelOptions(20_000) { SingleReader = true });
            var en = new FileEnumerator(scanOpts, _log);
            var producer = Task.Run(async () => { try { await en.RunAsync(chan.Writer, control, ct); } finally { chan.Writer.TryComplete(); } });
            var batch = new List<FileRecord>(2000);
            void Flush()
            {
                if (batch.Count == 0) return;
                _store.UpsertFiles(batch, 0, touchScan: false);          // shares hashes/features cache; never re-labels library-scan rows
                foreach (var f in batch) if (seen.Add(f.Id)) candidates.Add(f);
                batch.Clear();
            }
            await foreach (var f in chan.Reader.ReadAllAsync(ct))
            {
                Interlocked.Increment(ref enumerated); run.Found = enumerated; run.Current = f.Path;
                if (string.Equals(f.Path, reference.Path, StringComparison.OrdinalIgnoreCase)) continue;      // the reference itself
                if (include.Count > 0 && !include.Contains(f.Extension)) continue;
                if (exclude.Contains(f.Extension)) continue;
                bool exactCandidate = f.Size == reference.Size && reference.Size > 0;
                bool similarCandidate = wantSimilar && f.Category == reference.Category && usable.Any(a => a.Supports(f.Extension));
                if (!exactCandidate && !similarCandidate) continue;
                batch.Add(f); if (batch.Count >= 2000) Flush();
            }
            Flush();
            await producer;
            if (en.Inaccessible > 0) warnings.Add($"{en.Inaccessible} folder(s) could not be read and were skipped.");
            if (en.SkippedCloud > 0) warnings.Add($"{en.SkippedCloud} cloud-only (not downloaded) files were skipped.");

            // ---- 2. exact
            var exactList = candidates.Where(f => f.Size == reference.Size && reference.Size > 0).OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList();
            exactCands = exactList.Count;
            run.Stage(RefSearchStage.ExactMatching, "Comparing identical-size files byte for byte", exactList.Count);
            var bad = new ConcurrentDictionary<long, byte>(); long unreadable = 0;
            await Parallel.ForEachAsync(exactList, new ParallelOptions { MaxDegreeOfParallelism = limits.MaxConcurrentFiles, CancellationToken = ct }, (f, t) =>
            {
                control.WaitIfPaused(t); run.Current = f.Path;
                try
                {
                    var (q, id) = Hasher.QuickHash(f.Path, f.Size, out long chg);
                    if (f.QuickHash != q || (f.ChangeTime != 0 && chg != 0 && chg != f.ChangeTime)) f.Sha256 = null;   // cached hash no longer trustworthy (5.2: also when the NTFS change time moved)
                    f.QuickHash = q; f.VolumeSerial = id.VolumeSerial; f.FileIndex = id.FileIndex; f.ChangeTime = chg;
                    if (q == reference.QuickHash)
                    {
                        if (f.Sha256 == null) { var (sha, id2) = Hasher.Sha256(f.Path, f.Size, f.ModifiedUtc, t, null, () => control.WaitIfPaused(t)); f.Sha256 = sha; f.VolumeSerial = id2.VolumeSerial; f.FileIndex = id2.FileIndex; }
                        if (f.Sha256 == reference.Sha256)
                        {
                            bool link = f.VolumeSerial != 0 && f.VolumeSerial == refId.VolumeSerial && f.FileIndex == refId.FileIndex;
                            var m = new RefMatch(f, MatchClass.ExactBinary, link ? "Identical bytes (hard link to the reference)" : "Identical bytes", "SHA-256",
                                null, "Byte-for-byte identical (same size and SHA-256).", "Verified by SHA-256");
                            matches[f.Id] = m; run.Add(m);
                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { bad[f.Id] = 0; Interlocked.Increment(ref unreadable); _log.Warn($"Reference search: {f.Path}: {ex.Message}"); }
                run.Done();
                return ValueTask.CompletedTask;
            });
            _store.SaveHashes(exactList.Where(f => !bad.ContainsKey(f.Id)));
            if (unreadable > 0) warnings.Add($"{unreadable} file(s) of the same size could not be read or changed while being read; they were not compared.");

            // ---- 3. similarity
            if (wantSimilar)
            {
                var gate = new SemaphoreSlim(limits.MaxExternalProcesses);
                var simPool = candidates.Where(f => f.Category == reference.Category && !matches.ContainsKey(f.Id) && !bad.ContainsKey(f.Id)).ToList();
                if (reference.Category is FileCategory.Video or FileCategory.Audio) simPool = await DurationPrefilter(reference, simPool, gate, limits, control, run, warnings, ct);
                simCands = simPool.Count;
                (bool? Ok, string? Digest)? refData = null;
                foreach (var a in usable)
                {
                    ct.ThrowIfCancellationRequested();
                    var pool = simPool.Where(f => a.Supports(f.Extension)).ToList();
                    if (pool.Count == 0) continue;
                    FeatureResult? refFeat;
                    try { refFeat = a.Extract(new AnalysisInput { File = reference, Tools = _tools, Log = _log, Limits = limits, ExternalProcessGate = gate }, ct); }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { _log.Warn($"Reference extract ({a.Kind}) failed: {ex.Message}"); refFeat = null; }
                    if (refFeat == null) { warnings.Add($"The reference could not be analysed for {a.Kind} similarity (damaged, encrypted or unsupported codec)."); continue; }
                    reference.Meta ??= refFeat.Meta;

                    run.Stage(RefSearchStage.Analyzing, $"Analysing {pool.Count:N0} candidate {a.Kind} file(s)", pool.Count);
                    var stats = await _pipeline.EnsureAsync(a, pool, limits, gate, control, ct,
                        onFile: f => { run.Current = f.Path; run.Done(); },
                        onError: (p, ex) => { Interlocked.Increment(ref unreadable); _log.Warn($"Reference search: {p}: {ex.Message}"); });
                    Interlocked.Add(ref analyzed, stats.Extracted); Interlocked.Add(ref cacheHits, stats.CacheHits);
                    if (stats.Failed > 0) warnings.Add($"{stats.Failed} {a.Kind} file(s) could not be analysed (damaged or unsupported) and were left out.");

                    run.Stage(RefSearchStage.Matching, $"Comparing with the reference ({a.Kind})");
                    var data = _store.LoadFeatureData(a.Kind, pool.Select(f => f.Id).ToHashSet());
                    var items = new List<FeatureItem>(data.Count + 1) { new(ReferenceId, reference, refFeat.Data) };
                    foreach (var f in pool) if (data.TryGetValue(f.Id, out var d) && d.Length > 0) items.Add(new FeatureItem(f.Id, f, d));
                    if (items.Count < 2) continue;
                    IReadOnlyList<SimilarPair> pairs;
                    try { pairs = await Task.Run(() => a.Match(items, new MatchContext { Settings = o.Similarity, Log = _log, FocusFileId = ReferenceId }, ct), ct); }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { _log.Error($"Matcher '{a.Kind}' failed", ex); warnings.Add($"The {a.Kind} comparison failed: {ex.Message}"); continue; }
                    var byId = items.ToDictionary(i => i.FileId, i => i.File);
                    foreach (var p in pairs)
                    {
                        long other = p.A == ReferenceId ? p.B : p.B == ReferenceId ? p.A : long.MinValue;
                        if (other == long.MinValue || !byId.TryGetValue(other, out var file)) continue;
                        double? kept = null;
                        if (a.Kind is "audio" or "video" && reference.Meta?.DurationMs is > 0 && file.Meta?.DurationMs is > 0)
                            kept = (double)Math.Min(reference.Meta.DurationMs.Value, file.Meta.DurationMs.Value) / Math.Max(reference.Meta.DurationMs.Value, file.Meta.DurationMs.Value);
                        var (cls, note) = MatchClassifier.Classify(a.Kind, p, kept);
                        if (a.Kind == "archive" && cls == MatchClass.ContentEquivalent)
                        {
                            // listing equality is not enough: the member data of both archives must match the listed CRCs, and each other
                            refData ??= ArchiveVerifier.DataDigest(reference.Path, ct);
                            var cand = refData.Value.Ok == true ? ArchiveVerifier.DataDigest(file.Path, ct) : default;
                            if (refData.Value.Ok != true || cand.Ok != true || cand.Digest != refData.Value.Digest)
                            {
                                cls = MatchClass.NeedsVerification;
                                note += cand.Ok == false || refData.Value.Ok == false
                                    ? " The member lists match but the stored data of an archive does not match its own listing (damaged or altered); not counted as the same content."
                                    : cand.Ok != true ? " The member lists match but the data could not be verified (encrypted or very large archive)."
                                    : " The member lists match (size and CRC) but the data is different; not counted as the same content.";
                            }
                        }
                        var m = new RefMatch(file, cls, p.Relation, MatchClassifier.MethodFor(a.Kind), p.Score, note, "Analysed (" + a.Kind + ")");
                        matches.AddOrUpdate(file.Id, m, (_, old) => Better(m, old) ? m : old);
                        run.Add(m);
                    }
                }
            }
        }
        catch (OperationCanceledException) { cancelled = true; }
        catch (Exception ex) { tickerCts.Cancel(); await tick; _store.FinishRefSearch(searchId, "Failed", Stats(), warnings, matches.Values.ToList(), reference.Sha256); _log.Error("Reference search failed", ex); throw; }

        tickerCts.Cancel(); await tick;
        run.Stage(RefSearchStage.Saving, "Saving results");
        try
        {
            var cur = new FileInfo(reference.Path);
            if (!cur.Exists || cur.Length != refSize || cur.LastWriteTimeUtc != refMtime) warnings.Add("The reference file changed (or disappeared) while the search was running; results may be out of date.");
        }
        catch { }
        var ranked = matches.Values.OrderBy(m => (int)m.Class).ThenByDescending(m => m.Score ?? 0).ThenBy(m => m.File.Path, StringComparer.OrdinalIgnoreCase).ToList();
        var finalStats = Stats();
        _store.FinishRefSearch(searchId, cancelled ? "Cancelled" : "Completed", finalStats, warnings, ranked, reference.Sha256);
        run.Stage(cancelled ? RefSearchStage.Cancelled : RefSearchStage.Done, cancelled ? "Cancelled" : "Done");
        return new ReferenceSearchResult(searchId, reference, reference.Category, ranked, finalStats, cancelled, warnings);

        RefSearchStats Stats() { using var p = Process.GetCurrentProcess(); return new RefSearchStats(Interlocked.Read(ref enumerated), exactCands, simCands, Interlocked.Read(ref analyzed), Interlocked.Read(ref cacheHits), run.Errors, sw.Elapsed, p.PeakWorkingSet64); }
    }

    private static bool Better(RefMatch a, RefMatch b) => a.Class < b.Class || (a.Class == b.Class && (a.Score ?? 0) > (b.Score ?? 0));
    private static string NormExt(string e) => string.IsNullOrWhiteSpace(e) ? "" : (e.StartsWith('.') ? e : "." + e).ToLowerInvariant();

    /// <summary>
    /// Video/audio extraction costs seconds per file, so first probe the duration (cheap) and keep candidates whose length is within a
    /// generous window of the reference (0.2x - 5x: covers trims and padding); the analyzers' own matchers decide the rest.
    /// </summary>
    private async Task<List<FileRecord>> DurationPrefilter(FileRecord reference, List<FileRecord> pool, SemaphoreSlim gate, ResolvedLimits limits,
        ScanControl control, RunState run, List<string> warnings, CancellationToken ct)
    {
        bool video = reference.Category == FileCategory.Video;
        var refProbe = MediaProbe.Probe(_tools.Ffprobe, reference.Path, video, gate, ct);
        if (refProbe == null || refProbe.DurationMs <= 0) return pool;     // cannot prefilter: analyse them all
        run.Stage(RefSearchStage.Analyzing, $"Checking the length of {pool.Count:N0} candidate file(s)", pool.Count);
        var keep = new ConcurrentBag<FileRecord>();
        await Parallel.ForEachAsync(pool, new ParallelOptions { MaxDegreeOfParallelism = limits.MaxExternalProcesses, CancellationToken = ct }, (f, t) =>
        {
            control.WaitIfPaused(t); run.Current = f.Path;
            try
            {
                var p = MediaProbe.Probe(_tools.Ffprobe, f.Path, video, gate, t);
                if (p == null) { run.Done(); return ValueTask.CompletedTask; }                // not decodable media: cannot match
                double ratio = (double)p.DurationMs / refProbe.DurationMs;
                if (ratio >= 0.2 && ratio <= 5.0) keep.Add(f);
            }
            catch (OperationCanceledException) { throw; }
            catch { }
            run.Done();
            return ValueTask.CompletedTask;
        });
        return keep.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList();
    }

    // ---------------------------------------------------------------- persistence
    public IReadOnlyList<RefSearchRow> ListSearches() => _store.ListRefSearches();
    public ReferenceSearchResult? LoadSearch(long searchId) => _store.LoadRefSearch(searchId);

    // ---------------------------------------------------------------- progress plumbing
    private sealed class RunState(IProgress<RefSearchProgress>? progress, Stopwatch sw)
    {
        private RefSearchStage _stage = RefSearchStage.Idle; private string _msg = "";
        private long _done, _total, _errors; private readonly ConcurrentQueue<RefMatch> _new = new();
        public long Found; public volatile string? Current;
        public long Errors => Interlocked.Read(ref _errors);
        public void Stage(RefSearchStage s, string msg, long total = 0) { _stage = s; _msg = msg; Interlocked.Exchange(ref _total, total); Interlocked.Exchange(ref _done, 0); Push(0); }
        public void Done() => Interlocked.Increment(ref _done);
        public void Add(RefMatch m) => _new.Enqueue(m);
        public void Push(long matchCount)
        {
            if (progress == null) return;
            var batch = new List<RefMatch>();
            while (_new.TryDequeue(out var m) && batch.Count < 2000) batch.Add(m);
            progress.Report(new RefSearchProgress(_stage, Found, Interlocked.Read(ref _done), Interlocked.Read(ref _total), matchCount, Errors, Current, sw.Elapsed, _msg, batch));
        }
    }
}
