using System.Collections.Concurrent;
using DupScout.Core.Analysis;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;
using DupScout.Core.Storage;

namespace DupScout.Core.Scanning;

public sealed record FeatureRunStats(int Total, int CacheHits, int Extracted, int Failed);

/// <summary>
/// Ensures SQLite holds valid features of one analyzer kind for the given files: validates cached rows
/// (size + mtime + analyzer version + NTFS change time; where there is no change time, the quick hash), extracts only what is missing/stale with bounded parallelism and a soft
/// memory budget, and persists in batches. Shared by the library scan and the reference search.
/// </summary>
public sealed class FeaturePipeline(Store store, ILog log, ToolLocator tools)
{
    public async Task<FeatureRunStats> EnsureAsync(IContentAnalyzer a, IReadOnlyList<FileRecord> files, ResolvedLimits limits,
        SemaphoreSlim externalGate, ScanControl control, CancellationToken ct,
        Action<int, int>? onPlan = null, Action<FileRecord>? onFile = null, Action<string, Exception>? onError = null)
    {
        var dirtyQuick = new ConcurrentBag<FileRecord>();
        var stamps = store.LoadFeatureStamps(a.Kind);
        var checkedAt = new List<(long, long)>();       // cached results proven current against the disk just now
        var edited = new List<long>();                  // analysed before, and the file is not what it was then
        bool Valid(FileRecord f)
        {
            ct.ThrowIfCancellationRequested();
            if (!stamps.TryGetValue(f.Id, out var s) || s.Version != a.Version || s.Size != f.Size || s.MtimeTicks != f.ModifiedUtc.Ticks || s.Quick == null) return false;
            long now = Hasher.ChangeTime(f.Path);
            if (s.ChangeTime != 0 && now != 0)
            {
                if (now == s.ChangeTime) return true;
                edited.Add(f.Id);
                f.QuickHash = null; f.Sha256 = null;    // taken again from the file as it is now
                return false;
            }
            // no change time to go by (FAT, exFAT, or analysed by an older version): the file itself is asked, never the remembered fingerprint
            var known = (f.QuickHash, f.ChangeTime);
            f.QuickHash = null;
            try { EnsureQuick(f, dirtyQuick); }
            catch (OperationCanceledException) { throw; }
            catch { (f.QuickHash, f.ChangeTime) = known; return false; }
            if (known.QuickHash != f.QuickHash) f.Sha256 = null;
            if (s.Quick != f.QuickHash) { edited.Add(f.Id); return false; }
            if (now != 0) checkedAt.Add((f.Id, now));
            return true;
        }
        var toExtract = files.Where(f => !Valid(f)).ToList();
        store.SetFeatureChangeTimes(a.Kind, checkedAt);
        store.ForgetPairVerdicts(edited);
        int hits = files.Count - toExtract.Count, extracted = 0, failed = 0;
        onPlan?.Invoke(toExtract.Count, files.Count);

        int perWorkerMb = a.WorkerMemoryMb > 0 ? a.WorkerMemoryMb : a.Category == FileCategory.Image ? 96 : 64;
        int dop = Math.Clamp(limits.MemoryLimitMb / perWorkerMb, 1, limits.MaxConcurrentFiles);
        // 5.2 hard-disk friendly: an analyser that reads its file in one go reads one file at a time through this gate and decodes on several threads
        using var readGate = limits.OneReadAtATime && a.ReadsThroughGate ? new SemaphoreSlim(1) : null;
        if (readGate != null) dop = Math.Clamp(limits.MemoryLimitMb / perWorkerMb, 1, limits.Threads);
        long baseline = GC.GetTotalMemory(false), budget = (long)limits.MemoryLimitMb * 1048576;
        bool canMark = a.Category is not (FileCategory.Video or FileCategory.Audio) || tools.HasFfmpeg;   // no "tried and failed" marker when ffmpeg is simply absent
        var pending = new ConcurrentQueue<(long, string, int, long, long, string?, byte[], FileMeta?)>();
        var changeTimes = new ConcurrentDictionary<long, long>();     // as read before the analysis: an edit during it is noticed next time
        void Flush()
        {
            var rows = new List<(long, string, int, long, long, string?, byte[], FileMeta?)>();
            while (pending.TryDequeue(out var r)) rows.Add(r);
            if (rows.Count == 0) return;
            store.PutFeatures(rows);
            store.SetFeatureChangeTimes(a.Kind, rows.Where(r => changeTimes.ContainsKey(r.Item1)).Select(r => (r.Item1, changeTimes[r.Item1])).ToList());
        }

        void Work(FileRecord f, CancellationToken t)
        {
            control.WaitIfPaused(t);
            for (int i = 0; i < 30 && GC.GetTotalMemory(false) - baseline > budget; i++) { if (i == 0) GC.Collect(1); Thread.Sleep(100); t.ThrowIfCancellationRequested(); }
            FeatureResult? fr = null;
            try
            {
                if (readGate != null) { readGate.Wait(t); try { EnsureQuick(f, dirtyQuick); } finally { readGate.Release(); } }
                else EnsureQuick(f, dirtyQuick);
                if (Hasher.ChangeTime(f.Path) is var at && at != 0) changeTimes[f.Id] = at;
                fr = a.Extract(new AnalysisInput { File = f, Tools = tools, Log = log, Limits = limits, ExternalProcessGate = externalGate, FileReadGate = readGate }, t);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { Interlocked.Increment(ref failed); onError?.Invoke(f.Path, ex); onFile?.Invoke(f); return; }
            if (fr != null) { f.Meta = fr.Meta; Interlocked.Increment(ref extracted); pending.Enqueue((f.Id, a.Kind, a.Version, f.Size, f.ModifiedUtc.Ticks, f.QuickHash, fr.Data, fr.Meta)); }
            else if (canMark) pending.Enqueue((f.Id, a.Kind, a.Version, f.Size, f.ModifiedUtc.Ticks, f.QuickHash, Array.Empty<byte>(), null));
            if (pending.Count >= 128) Flush();
            onFile?.Invoke(f);
        }

        try
        {
            if (a.DedicatedThreads) await RunOnOwnThreads(toExtract, dop, ct, Work);
            else await Parallel.ForEachAsync(toExtract, new ParallelOptions { MaxDegreeOfParallelism = dop, CancellationToken = ct }, (f, t) => { Work(f, t); return ValueTask.CompletedTask; });
        }
        finally
        {
            Flush();       // results already made are saved even when the run is cancelled, so a stopped run resumes instead of starting over
            if (a.DedicatedThreads) { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); }   // the workers' threads have ended: native objects they held per thread (finalizable) are released now
        }

        if (!dirtyQuick.IsEmpty) store.SaveHashes(dirtyQuick.ToArray());
        return new FeatureRunStats(files.Count, hits, extracted, failed);
    }

    /// <summary>Like Parallel.ForEachAsync for a synchronous body, but on <paramref name="workers"/> dedicated threads that end with the pass. The first failure stops the others; cancellation surfaces as OperationCanceledException.</summary>
    private static async Task RunOnOwnThreads(IReadOnlyList<FileRecord> items, int workers, CancellationToken ct, Action<FileRecord, CancellationToken> body)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        int next = -1;
        var tasks = new List<Task>(workers);
        for (int w = 0; w < Math.Max(1, workers); w++)
            tasks.Add(Task.Factory.StartNew(() =>
            {
                try { int i; while ((i = Interlocked.Increment(ref next)) < items.Count) { stop.Token.ThrowIfCancellationRequested(); body(items[i], stop.Token); } }
                catch { stop.Cancel(); throw; }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default));
        try { await Task.WhenAll(tasks); }
        catch
        {
            // report the real failure (not the cancellations it caused in the other workers); a cancellation requested by the caller stays a cancellation
            foreach (var t in tasks) if (t.IsFaulted && t.Exception!.InnerException is { } ex && ex is not OperationCanceledException) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex).Throw();
            ct.ThrowIfCancellationRequested();
            throw;
        }
    }

    private static void EnsureQuick(FileRecord f, ConcurrentBag<FileRecord> dirty)
    {
        if (f.QuickHash != null) return;
        var (q, id) = Hasher.QuickHash(f.Path, f.Size, out long chg);
        f.QuickHash = q; f.VolumeSerial = id.VolumeSerial; f.FileIndex = id.FileIndex; f.ChangeTime = chg;
        dirty.Add(f);
    }
}
