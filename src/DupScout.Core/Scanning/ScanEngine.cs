using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using DupScout.Core.Analysis;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;
using DupScout.Core.Storage;

namespace DupScout.Core.Scanning;

/// <summary>
/// Staged, resumable scan pipeline:
///  1 enumerate (metadata only) -> 2 group by size -> 3 quick head/mid/tail hash -> 4 full SHA-256 only for survivors ->
///  5 analyzers extract features (cached in SQLite) once per unique content -> 6 analyzers match -> 7 group, suggest keepers -> 8 persist.
/// Every stage result is cached per file (validated by size + mtime + quick-hash), so "resume" after a crash/cancel and
/// incremental rescans simply skip finished work. Scanning only ever opens files read-only.
/// </summary>
public sealed class ScanEngine
{
    internal readonly Store store; internal readonly ILog log; internal readonly ToolLocator tools; internal readonly FeaturePipeline pipeline;
    private readonly IReadOnlyList<IContentAnalyzer> _analyzers;
    public ScanEngine(Store store, ILog log, ToolLocator tools, IReadOnlyList<IContentAnalyzer>? analyzers = null)
    { this.store = store; this.log = log; this.tools = tools; pipeline = new FeaturePipeline(store, log, tools); _analyzers = analyzers ?? AnalyzerRegistry.Discover(); }
    private readonly ConcurrentQueue<string> _recentErrors = new();
    public IReadOnlyCollection<string> RecentErrors => _recentErrors;
    public IReadOnlyList<IContentAnalyzer> Analyzers => _analyzers;

    public async Task<ScanSummary> RunAsync(ScanOptions options, IProgress<ScanProgress>? progress = null, ScanControl? control = null, CancellationToken ct = default)
    {
        control ??= new ScanControl();
        while (_recentErrors.TryDequeue(out _)) { }
        var run = new Run(this, options, progress, control, ct);
        return await run.ExecuteAsync();
    }

    private sealed class Run
    {
        private readonly ScanEngine _e; private readonly ScanOptions _o; private readonly IProgress<ScanProgress>? _progress;
        private readonly ScanControl _control; private readonly CancellationToken _ct; private readonly ResolvedLimits _limits;
        private readonly Stopwatch _sw = Stopwatch.StartNew();
        private readonly List<FileRecord> _files = new();
        private readonly ConcurrentDictionary<long, byte> _bad = new();
        private long _scanId, _found, _bytesFound, _done, _total, _bytesHashed, _errors;
        private volatile string? _current;
        private volatile ScanStage _stage = ScanStage.Idle;
        private string _message = "";
        private readonly ScanReport _report = new();
        private readonly List<string> _problems = new();
        private long _stageStartTicks, _stageStartBytes;

        // ---- scan plan: an ordered list of steps with estimated weights; each step reports exact progress of its own work ----
        private sealed class Phase(ScanStage stage, string title, double weight)
        {
            public readonly ScanStage Stage = stage; public readonly string Title = title; public readonly double Weight = weight;
            public volatile PhaseState State; public long ByteTotal;      // ByteTotal > 0: progress is bytes hashed, not files
            public long DoneAtEnd, TotalAtEnd;
        }
        private readonly List<Phase> _plan = new();
        private Phase? _active;
        private bool _planKnown;
        private double _overallMax;
        private FileEnumerator? _enum;

        private Phase Plan(ScanStage stage, string title, double weight) { var p = new Phase(stage, title, weight); lock (_plan) _plan.Add(p); return p; }
        private void Finish(Phase? p) { if (p is { State: PhaseState.Active }) { p.DoneAtEnd = p.Stage == ScanStage.Enumerating ? Interlocked.Read(ref _found) : Interlocked.Read(ref _done); p.TotalAtEnd = p.Stage == ScanStage.Enumerating ? p.DoneAtEnd : _total; p.State = PhaseState.Done; } }
        private void Skip(Phase p) { if (p.State == PhaseState.Pending) p.State = PhaseState.Skipped; }
        private void Begin(Phase p, string msg, long total = 0, long byteTotal = 0)
        {
            Finish(_active);
            _active = p; p.ByteTotal = byteTotal; p.State = PhaseState.Active;
            SetStage(p.Stage, msg, total);
        }

        public Run(ScanEngine e, ScanOptions o, IProgress<ScanProgress>? p, ScanControl c, CancellationToken ct)
        { _e = e; _o = o; _progress = p; _control = c; _ct = ct; _limits = o.Performance.Resolve(); }

        private void SetStage(ScanStage s, string msg, long total = 0)
        {
            _stage = s; _message = msg; _total = total; Interlocked.Exchange(ref _done, 0);
            _stageStartTicks = _sw.ElapsedTicks; _stageStartBytes = Interlocked.Read(ref _bytesHashed);
            Push();
        }

        private void Push()
        {
            if (_progress == null) return;
            double secs = Math.Max(0.001, (double)(_sw.ElapsedTicks - _stageStartTicks) / Stopwatch.Frequency);
            long hashed = Interlocked.Read(ref _bytesHashed);
            double mb = (hashed - _stageStartBytes) / 1048576.0 / secs;
            long done = Interlocked.Read(ref _done), total = _total;
            var finished = _stage is ScanStage.Done;

            var infos = new List<PhaseInfo>(); int idx = -1; double doneW = 0, allW = 0, activeFrac = 0; bool det = false; TimeSpan? eta = null;
            lock (_plan)
                for (int i = 0; i < _plan.Count; i++)
                {
                    var p = _plan[i];
                    switch (p.State)
                    {
                        case PhaseState.Active:
                            idx = i; det = p.ByteTotal > 0 || total > 0;
                            activeFrac = !det ? 0 : Math.Min(0.99, p.ByteTotal > 0 ? (double)(hashed - _stageStartBytes) / p.ByteTotal : (double)done / total);
                            infos.Add(new PhaseInfo(p.Title, p.State, det, activeFrac, done, total));
                            allW += p.Weight; doneW += p.Weight * activeFrac;
                            if (det && secs >= 3 && activeFrac >= 0.02) eta = TimeSpan.FromSeconds(secs * (1 - activeFrac) / activeFrac);
                            break;
                        case PhaseState.Done: infos.Add(new PhaseInfo(p.Title, p.State, true, 1, p.DoneAtEnd, p.TotalAtEnd)); allW += p.Weight; doneW += p.Weight; break;
                        default: infos.Add(new PhaseInfo(p.Title, p.State, false, 0, 0, 0)); if (p.State == PhaseState.Pending) allW += p.Weight; break;
                    }
                }
            double overall = !_planKnown || allW <= 0 ? 0 : doneW / allW;
            lock (_plan) { overall = finished ? 1 : Math.Max(_overallMax, Math.Min(overall, 0.99)); _overallMax = overall; }   // never 100% before Done, never moves backwards
            long skipped = (_enum?.Inaccessible ?? 0) + (_enum?.SkippedCloud ?? 0) + (_enum?.Skipped.Values.Sum() ?? 0);
            _progress.Report(new ScanProgress(_stage, Interlocked.Read(ref _found), Interlocked.Read(ref _bytesFound), done, total,
                hashed, done / secs, mb, Interlocked.Read(ref _errors), _current, _sw.Elapsed, _message)
            { Phases = infos, PhaseIndex = idx, PhaseTitle = idx >= 0 ? infos[idx].Title : "", PhaseDeterminate = det, PhaseFraction = activeFrac,
              Overall = overall, OverallKnown = _planKnown, PhaseEta = eta, Skipped = skipped });
        }

        private void Fail(string path, Exception ex)
        {
            Interlocked.Increment(ref _errors);
            var msg = $"{path}: {ex.GetType().Name}: {ex.Message}";
            _e.log.Warn(msg);
            _e._recentErrors.Enqueue(msg);
            lock (_problems) if (_problems.Count < 200) _problems.Add(msg);
            while (_e._recentErrors.Count > 1000) _e._recentErrors.TryDequeue(out _);
        }

        private Task For<T>(IReadOnlyList<T> items, int dop, Action<T> body) =>
            Parallel.ForEachAsync(items, new ParallelOptions { MaxDegreeOfParallelism = dop, CancellationToken = _ct },
                (x, t) => { _control.WaitIfPaused(t); body(x); Interlocked.Increment(ref _done); return ValueTask.CompletedTask; });

        private Phase _pDiscover = null!, _pFinger = null!, _pHash = null!, _pSave = null!;
        private readonly Dictionary<IContentAnalyzer, (Phase Analyze, Phase[] Match)> _familyPhases = new();
        private bool FamilyFiles(IContentAnalyzer a, out List<FileRecord> files) =>
            (files = _files.Where(f => !_bad.ContainsKey(f.Id) && f.Category == a.Category && a.Supports(f.Extension)).ToList()).Count >= 2;

        /// <summary>After discovery the amount of work is known: add one reading step and the matcher's own steps for every content family that can match.</summary>
        private void PlanFamilies()
        {
            foreach (var a in _e._analyzers.Where(Enabled))
            {
                if (!FamilyFiles(a, out _)) continue;
                var titles = a.MatchPhases;
                var an = Plan(ScanStage.Analyzing, $"Reading {a.Kind}s", a.Category == FileCategory.Image ? 30 : 25);
                var ms = titles.Select((t, i) => Plan(ScanStage.Matching, $"{char.ToUpper(t[0])}{t[1..]}" + (titles.Length == 1 ? $" ({a.Kind}s)" : ""),
                                                      titles.Length == 1 ? 10 : i == 0 ? 5 : 35)).ToArray();
                _familyPhases[a] = (an, ms);
            }
            _pSave = Plan(ScanStage.Saving, "Saving results", 3);
            _planKnown = true;
        }

        /// <summary>
        /// Very large libraries only (20,000 matched pictures and up): the matcher builds multi-hundred-MB lists (candidate pairs grow by doubling, each growth leaves the old array on the large object heap)
        /// and the GC does not collect that heap until its budget is exhausted, which is far above what the live data needs (measured at 100,000 pictures: private bytes 2.6 GB while about 1.7 GB were live,
        /// until the 2 GB free-RAM watchdog stopped the run). A blocking, compacting collection at the step changes and every 10 % of the candidate search / every 20 % of the verification keeps the peak near the live
        /// size. It costs 1-3 s each on a multi-GB heap, about 10 collections per scan. Nothing but memory is touched: no result depends on it.
        /// </summary>
        private sealed class MemoryGovernor(int items)
        {
            private readonly bool _on = items >= 20_000; private int _phase; private double _next = 0.1; private int _busy;
            public void Phase(int p) { _phase = p; _next = p == 0 ? 0.1 : 0.02; if (_on && p > 0) Collect(); }   // verification: once early (the verdict-lookup dictionaries are garbage by then), then every 20 %
            public void Progress(double v)
            {
                if (!_on || v < _next || Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return;
                try { _next = _phase == 0 ? v + 0.1 : v < 0.1 ? 0.2 : v + 0.2; Collect(); } finally { Volatile.Write(ref _busy, 0); }
            }
            private static void Collect()
            {
                System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            }
        }

        /// <summary>A feature item whose blob is read from the index when asked for and not kept.</summary>
        private sealed record LazyFeatureItem(long FileId, FileRecord File, Store.FeatureBlobReader Reader) : FeatureItem(FileId, File, Array.Empty<byte>())
        {
            public override byte[] Data => Reader.Get(FileId);
        }

        private sealed class SyncProgress(Action<double> onReport) : IProgress<double> { public void Report(double v) => onReport(v); }   // Progress<T> posts asynchronously and could land after the next step began

        public async Task<ScanSummary> ExecuteAsync()
        {
            _scanId = _e.store.BeginScan(_o);
            var groups = new List<DuplicateGroup>();
            int exactCount = 0;
            using var ticker = new CancellationTokenSource();
            var tick = Task.Run(async () => { using var t = new PeriodicTimer(TimeSpan.FromMilliseconds(250)); try { while (await t.WaitForNextTickAsync(ticker.Token)) Push(); } catch (OperationCanceledException) { } });
            try
            {
                _pDiscover = Plan(ScanStage.Enumerating, "Finding files", 4);
                _pFinger = Plan(ScanStage.Fingerprinting, "Quick fingerprints", 3);
                _pHash = Plan(ScanStage.Hashing, "Comparing file contents", 10);
                Begin(_pDiscover, "Enumerating files");
                await EnumerateAsync();
                PlanFamilies();
                var exact = await ExactAsync();
                exactCount = exact.Count;
                groups.AddRange(exact);
                groups.AddRange(await SimilarAsync());
                Begin(_pSave, "Saving results");          // one database transaction: a step with no measurable length
                _e.store.SaveGroups(_scanId, groups);
                var summary = Summarize(groups, exactCount, cancelled: false);
                _e.store.FinishScan(_scanId, "Completed", summary);
                Finish(_active);
                SetStage(ScanStage.Done, "Done");        // the only place the overall progress may reach 100%
                return summary;
            }
            catch (OperationCanceledException)
            {
                var summary = Summarize(groups, exactCount, cancelled: true);
                _e.store.FinishScan(_scanId, "Cancelled", summary);
                SetStage(ScanStage.Cancelled, "Cancelled");
                return summary;
            }
            catch (Exception ex)
            {
                _e.log.Error("Scan failed", ex);
                var summary = Summarize(groups, exactCount, cancelled: false);
                _e.store.FinishScan(_scanId, "Failed", summary);
                SetStage(ScanStage.Failed, ex.Message);
                throw;
            }
            finally { ticker.Cancel(); await tick; }
        }

        private ScanSummary Summarize(List<DuplicateGroup> groups, int exactCount, bool cancelled)
        {
            var counted = new HashSet<long>(); long reclaim = 0;
            foreach (var g in groups.Where(g => !g.NeedsReview).OrderBy(g => g.Kind != GroupKind.Exact))   // look-alikes are not counted as recoverable space
                foreach (var m in g.Members.Where(m => !m.IsSuggestedKeeper))
                    if (counted.Add(m.File.Id) && m.Relation != "Hard link (same physical file)") reclaim += m.File.Size;
            _report.Errors = Interlocked.Read(ref _errors);
            lock (_problems) _report.Problems = _problems.ToList();
            return new ScanSummary(_scanId, _files.Count, _files.Sum(f => f.Size), exactCount, groups.Count(g => !g.NeedsReview) - exactCount, reclaim,
                Interlocked.Read(ref _errors), _sw.Elapsed, cancelled) { Report = _report };
        }

        // ---- stage 1 ----
        private async Task EnumerateAsync()
        {
            var chan = Channel.CreateBounded<FileRecord>(new BoundedChannelOptions(20_000) { SingleReader = true });
            var enumerator = new FileEnumerator(_o, _e.log); _enum = enumerator;
            var producer = Task.Run(async () => { try { await enumerator.RunAsync(chan.Writer, _control, _ct); } finally { chan.Writer.TryComplete(); } });
            var batch = new List<FileRecord>(2000);
            var seen = new HashSet<long>();
            void Flush()
            {
                if (batch.Count == 0) return;
                _e.store.UpsertFiles(batch, _scanId);
                foreach (var f in batch) if (seen.Add(f.Id)) _files.Add(f);
                batch.Clear();
            }
            await foreach (var f in chan.Reader.ReadAllAsync(_ct))
            {
                batch.Add(f);
                Interlocked.Increment(ref _found); Interlocked.Add(ref _bytesFound, f.Size); _current = f.Path;
                if (batch.Count >= 2000) Flush();
            }
            Flush();
            await producer;
            Interlocked.Add(ref _errors, enumerator.Inaccessible);
            foreach (var (k, v) in enumerator.Skipped) _report.Skipped[k] = v;
            _report.InaccessibleFolders = enumerator.Inaccessible;
            lock (_problems) foreach (var m in enumerator.Problems) if (_problems.Count < 200) _problems.Add(m);
            _report.Discovered = _files.Count;
            if (enumerator.SkippedCloud > 0) _e.log.Info($"Skipped {enumerator.SkippedCloud} cloud-only placeholder files (not downloaded).");
            int pruned = _e.store.PruneUnseen(_scanId, _o.Roots);
            _e.log.Info($"Enumerated {_files.Count} files; pruned {pruned} stale index rows.");
        }

        // ---- stages 2-4 ----
        private async Task<List<DuplicateGroup>> ExactAsync()
        {
            var cands = _files.GroupBy(f => f.Size).Where(g => g.Count() > 1).SelectMany(g => g).OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList();
            if (cands.Count > 0) Begin(_pFinger, "Fingerprinting same-size files", cands.Count); else Skip(_pFinger);
            await For(cands, _limits.MaxConcurrentFiles, f =>
            {
                _current = f.Path;
                try
                {
                    var (q, id) = Hasher.QuickHash(f.Path, f.Size, out long chg);
                    // a stored SHA-256 is only reused when the NTFS change time proves the file untouched since it was computed. An edit outside the fingerprint windows
                    // with the modified time put back moves that time; where there is none (FAT, exFAT) nothing proves it, so the file is hashed again
                    if (f.QuickHash != q || chg == 0 || chg != f.ChangeTime) f.Sha256 = null;
                    f.QuickHash = q; f.VolumeSerial = id.VolumeSerial; f.FileIndex = id.FileIndex; f.ChangeTime = chg;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { _bad[f.Id] = 0; Fail(f.Path, ex); }
            });
            var survivors = cands.Where(f => !_bad.ContainsKey(f.Id)).GroupBy(f => (f.Size, f.QuickHash)).Where(g => g.Count() > 1).SelectMany(g => g).ToList();
            var needHash = survivors.Where(f => f.Sha256 == null).ToList();
            if (needHash.Count > 0) Begin(_pHash, "Computing SHA-256 of candidates", needHash.Count, needHash.Sum(f => f.Size)); else Skip(_pHash);
            await For(needHash, _limits.MaxConcurrentFiles, f =>
            {
                _current = f.Path;
                try
                {
                    var (sha, id) = Hasher.Sha256(f.Path, f.Size, f.ModifiedUtc, _ct, n => Interlocked.Add(ref _bytesHashed, n), () => _control.WaitIfPaused(_ct));
                    f.Sha256 = sha; f.VolumeSerial = id.VolumeSerial; f.FileIndex = id.FileIndex;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { _bad[f.Id] = 0; f.Sha256 = null; Fail(f.Path, ex); }
            });
            _report.ExactCandidates = cands.Count;
            _report.FullyHashed = survivors.Count(f => f.Sha256 != null && !_bad.ContainsKey(f.Id));
            _e.store.SaveHashes(cands.Where(f => !_bad.ContainsKey(f.Id)));
            return GroupBuilder.BuildExact(survivors.Where(f => !_bad.ContainsKey(f.Id)));
        }

        // ---- stages 5-7 ----
        private bool Enabled(IContentAnalyzer a) => a.Category switch
        {
            FileCategory.Image => _o.AnalyzeImages, FileCategory.Video => _o.AnalyzeVideos, FileCategory.Audio => _o.AnalyzeAudio,
            FileCategory.Document => _o.AnalyzeDocuments, FileCategory.Archive => _o.AnalyzeArchives, _ => false
        };

        private async Task<List<DuplicateGroup>> SimilarAsync()
        {
            var result = new List<DuplicateGroup>();

            var gate = new SemaphoreSlim(_limits.MaxExternalProcesses);
            foreach (var a in _e._analyzers.Where(Enabled))
            {
                _ct.ThrowIfCancellationRequested();
                if (!FamilyFiles(a, out var kindFiles)) continue;
                var (pAnalyze, pMatch) = _familyPhases[a];

                // analyse each unique content once: exact copies ride along with their representative
                var reps = new List<FileRecord>(); var copies = new Dictionary<long, List<FileRecord>>(); var shaRep = new Dictionary<string, FileRecord>();
                foreach (var f in kindFiles.OrderBy(f => f.Id))   // lowest id represents a set of identical files: enumeration order must not choose the representative
                {
                    if (f.Sha256 != null)
                    {
                        if (shaRep.TryGetValue(f.Sha256, out var r)) { copies[r.Id].Add(f); continue; }
                        shaRep[f.Sha256] = f; copies[f.Id] = new List<FileRecord>();
                    }
                    reps.Add(f);
                }

                Begin(pAnalyze, $"Analysing {a.Kind}s", reps.Count);
                var stats = await _e.pipeline.EnsureAsync(a, reps, _limits, gate, _control, _ct,
                    onPlan: (toDo, total) => { _message = $"Analysing {a.Kind}s ({toDo} new of {total})"; _total = toDo; if (toDo == 0) _message = $"Reading {a.Kind}s from the saved index ({total} files already analysed)"; },
                    onFile: f => { _current = f.Path; Interlocked.Increment(ref _done); },
                    onError: Fail);
                var repById = reps.ToDictionary(r => r.Id);             // (a linear search per copy set made this step quadratic: 10,000 copy sets x 100,000 pictures)
                var inherit = new List<(long Id, FileMeta Meta)>();
                foreach (var (repId, list) in copies)                    // copies inherit descriptive metadata
                {
                    if (list.Count == 0) continue;
                    var rep = repById[repId];
                    foreach (var c in list) if (c.Meta == null && rep.Meta != null) { c.Meta = rep.Meta; inherit.Add((c.Id, rep.Meta)); }
                }
                _e.store.SaveMetaMany(inherit);                          // one transaction (was one statement and commit per copy)

                // match
                Finish(pAnalyze);
                var repIds = reps.Select(r => r.Id).ToHashSet();
                // Images: the matcher parses each blob exactly once, so the blobs are read one by one at that moment instead of all being held next to their parsed form
                // (5.7 KB per picture: 570 MB at 100,000 pictures). Every other analyzer gets its blobs up front as before.
                bool lazyBlobs = a is Analysis.Images.ImageAnalyzer;
                using var blobs = lazyBlobs ? _e.store.OpenFeatureBlobReader(a.Kind) : null;
                List<FeatureItem> items;
                if (lazyBlobs)
                {
                    var lengths = _e.store.LoadFeatureLengths(a.Kind);
                    items = reps.Where(r => lengths.TryGetValue(r.Id, out var n) && n > 0).Select(r => (FeatureItem)new LazyFeatureItem(r.Id, r, blobs!)).ToList();
                }
                else
                {
                    var data = _e.store.LoadFeatureData(a.Kind, repIds);
                    items = reps.Where(r => data.TryGetValue(r.Id, out var d) && d.Length > 0).Select(r => new FeatureItem(r.Id, r, data[r.Id])).ToList();
                }
                _report.Families.Add(new FamilyReport(a.Kind, reps.Count, stats.Extracted, stats.CacheHits, reps.Count - items.Count - stats.Failed < 0 ? 0 : reps.Count - items.Count - stats.Failed, stats.Failed));
                if (items.Count < 2) { foreach (var m in pMatch) Skip(m); continue; }
                IReadOnlyList<SimilarPair> pairs;
                try
                {
                    int cur = -1;
                    var gov = new MemoryGovernor(items.Count);
                    void BeginMatch(int i, long n) { cur = Math.Clamp(i, 0, pMatch.Length - 1); gov.Phase(cur); Begin(pMatch[cur], $"{pMatch[cur].Title}: {(n > 0 ? n : items.Count):N0} {(n > 0 && i > 0 ? "candidates" : a.Kind + "s")}", n); }
                    BeginMatch(0, 0);                          // a matcher that never reports progress shows an honest indeterminate bar
                    var prog = new SyncProgress(v => { if (_total == 0) _total = 100; Interlocked.Exchange(ref _done, (long)(v * _total)); gov.Progress(v); });
                    using var readGate = _o.Performance.HddFriendly ? new SemaphoreSlim(_limits.MaxConcurrentFiles) : null;
                    pairs = await Task.Run(() => a.Match(items, new MatchContext { Settings = _o.Similarity, Log = _e.log, Progress = prog, BeginPhase = BeginMatch, Verdicts = new ScaledVerdictCap(_e.store, items.Count),
                                                                      FileReadGate = readGate, WaitIfPaused = () => _control.WaitIfPaused(_ct),
                                                                      SharedFeatureBytes = Math.Clamp((long)_limits.MemoryLimitMb * 1048576 / 16, 32L << 20, 128L << 20) }, _ct), _ct);
                    // the archive matcher compares listings only: the data is read before anything is called the same
                    if (a is Analysis.Archives.ArchiveAnalyzer)
                    {
                        var listed = pairs; var records = items.ToDictionary(i => i.FileId, i => i.File);
                        pairs = await Task.Run(() => Search.ArchiveVerifier.ConfirmSameContents(listed, records, f => { _control.WaitIfPaused(_ct); _current = f.Path; }, _ct), _ct);
                    }
                    Finish(_active);
                    foreach (var m in pMatch) Skip(m);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { _e.log.Error($"Matcher '{a.Kind}' failed", ex); Fail(a.Kind + " matcher", ex); Finish(_active); foreach (var m in pMatch) Skip(m); continue; }
                var byId = items.ToDictionary(i => i.FileId, i => i.File);
                result.AddRange(GroupBuilder.BuildSimilar(a.Category, pairs, byId, copies, a.Kind));
                _e.log.Info($"{a.Kind}: {items.Count} unique items, {pairs.Count} pairs.");
            }
            return result;
        }
    }
}

/// <summary>
/// The image matcher keeps at most <c>ImageAnalyzer.MaxCachedVerdicts</c> (1,000,000) verdicts, least recently used first. A library of 100,000 pictures nominates 1.95 million pairs (measured), so after the first
/// completed scan 0.95 million verdicts would be evicted and every warm rescan would verify them again. The cap is raised to <see cref="RowsPerPicture"/> per matched picture when that is more than the
/// analyzer asks for; smaller libraries keep the analyzer's cap. Only how many verdicts are remembered changes (about 210 bytes of database each), never a verdict.
/// </summary>
public sealed class ScaledVerdictCap(Analysis.IPairVerdictStore inner, int pictures) : Analysis.IPairVerdictStore
{
    public const int RowsPerPicture = 25;
    public Dictionary<(long A, long B), byte[]> Load(string kind, long engine, IReadOnlyDictionary<(long A, long B), (Analysis.FileStamp A, Analysis.FileStamp B)> wanted) => inner.Load(kind, engine, wanted);
    public void Put(string kind, long engine, IReadOnlyList<Analysis.PairVerdictRow> rows) => inner.Put(kind, engine, rows);
    public void Maintain(string kind, long engine, IReadOnlyCollection<(long A, long B)> used, int maxRows) =>
        inner.Maintain(kind, engine, used, (int)Math.Min(int.MaxValue, Math.Max((long)maxRows, (long)pictures * RowsPerPicture)));
}
