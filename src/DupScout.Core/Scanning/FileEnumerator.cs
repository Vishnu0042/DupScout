using System.IO.Enumeration;
using System.Threading.Channels;
using DupScout.Core.Analysis;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;

namespace DupScout.Core.Scanning;

/// <summary>
/// Parallel recursive directory walk using FileSystemEnumerable (attributes/size/times come with the directory read,
/// no per-file stat). Never follows reparse points unless asked; never throws for inaccessible paths; skips cloud
/// placeholder files (reading them would trigger a network download).
/// </summary>
public sealed class FileEnumerator(ScanOptions options, ILog log)
{
    private const FileAttributes CloudMask = (FileAttributes)(0x400000 | 0x40000 | 0x1000); // RECALL_ON_DATA_ACCESS | RECALL_ON_OPEN | OFFLINE
    private readonly HashSet<string> _includeExt = new(options.IncludeExtensions.Select(NormExt), StringComparer.OrdinalIgnoreCase);
    private readonly string[] _excludeDirs = options.ExcludeFolders.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => Full(s).TrimEnd('\\') + "\\").ToArray();
    private long _skippedCloud, _inaccessible;
    public long SkippedCloud => Interlocked.Read(ref _skippedCloud);
    public long Inaccessible => Interlocked.Read(ref _inaccessible);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _skipped = new();
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _problems = new();
    /// <summary>Reason -> count of files/folders the walk filtered out (nothing is dropped silently).</summary>
    public IReadOnlyDictionary<string, long> Skipped => _skipped;
    public IReadOnlyCollection<string> Problems => _problems;
    private void Skip(string reason) => _skipped.AddOrUpdate(reason, 1, (_, n) => n + 1);
    private void Problem(string msg) { if (_problems.Count < 200) _problems.Enqueue(msg); }

    private static string NormExt(string e) => string.IsNullOrWhiteSpace(e) ? "" : (e.StartsWith('.') ? e : "." + e).ToLowerInvariant();
    private static string Full(string p) { try { return System.IO.Path.GetFullPath(p); } catch { return p; } }

    private readonly record struct Entry(string Name, bool IsDir, FileAttributes Attr, long Length, DateTime Created, DateTime Modified);

    public async Task RunAsync(ChannelWriter<FileRecord> output, ScanControl control, CancellationToken ct)
    {
        var dirs = Channel.CreateUnbounded<string>();
        long pending = 0;
        var visitedLinks = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);

        void Enqueue(string d) { Interlocked.Increment(ref pending); dirs.Writer.TryWrite(d); }
        foreach (var r in options.Roots.Select(Full).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (Directory.Exists(r)) Enqueue(r);
            else { log.Warn("Scan root not found: " + r); Interlocked.Increment(ref _inaccessible); Problem($"{r}: folder not found or not accessible"); }
        }
        if (Interlocked.Read(ref pending) == 0) { dirs.Writer.TryComplete(); return; }

        int workers = options.Performance.HddFriendly ? 1                        // a hard disk lists folders fastest (and quietest) one at a time
            : Math.Clamp(options.Performance.Resolve().Threads, 1, 8);           // directory listing is I/O-latency bound; more than 8 rarely helps
        var tasks = Enumerable.Range(0, workers).Select(_ => Task.Run(async () =>
        {
            await foreach (var dir in dirs.Reader.ReadAllAsync(ct))
            {
                try { control.WaitIfPaused(ct); ProcessDirectory(dir, output, Enqueue, visitedLinks, ct); }
                finally { if (Interlocked.Decrement(ref pending) == 0) dirs.Writer.TryComplete(); }
            }
        }, ct)).ToArray();
        await Task.WhenAll(tasks);
    }

    /// <summary>
    /// A link that ends on a computer or share other than the one it is on. Read from the stored link targets, one hop at a time, without opening them:
    /// following such a link would connect there with the user's Windows sign-in. A chain that cannot be read counts as leading away.
    /// </summary>
    private static bool LeadsToAnotherComputer(string link, bool isDirectory)
    {
        try
        {
            var share = System.IO.Path.GetPathRoot(link);
            var p = link;
            for (int hop = 0; hop < 32; hop++)
            {
                // first the link itself; afterwards every part of where it leads, top down, so a second link further up is seen before anything beyond it is touched
                var root = System.IO.Path.GetPathRoot(p)!;
                var parts = p[root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
                var cur = root; string? next = null;
                for (int i = 0; i < parts.Length && next == null; i++)
                {
                    cur = System.IO.Path.Combine(cur, parts[i]);
                    if (hop == 0 && i < parts.Length - 1) continue;
                    var target = i < parts.Length - 1 || isDirectory ? new DirectoryInfo(cur).LinkTarget : new FileInfo(cur).LinkTarget;
                    if (target == null || target.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase)) continue;   // a mounted local volume
                    // a target like \dir is on the LINK's drive, not on whichever drive the process happens to be on
                    next = ProtectedPaths.Full(target.StartsWith('\\') && !target.StartsWith(@"\\") ? root + target[1..] : System.IO.Path.Combine(System.IO.Path.GetDirectoryName(cur)!, target));
                    if (i < parts.Length - 1) next = System.IO.Path.Combine(next, System.IO.Path.Combine(parts[(i + 1)..]));
                }
                if (next == null) return false;
                p = next;
                if (ProtectedPaths.IsOtherComputer(p) && !string.Equals(System.IO.Path.GetPathRoot(p), share, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return true;
        }
        catch { return true; }
    }

    private void ProcessDirectory(string dir, ChannelWriter<FileRecord> output, Action<string> enqueue,
        System.Collections.Concurrent.ConcurrentDictionary<string, byte> visitedLinks, CancellationToken ct)
    {
        try
        {
            var skip = FileAttributes.Device | FileAttributes.Temporary;
            var eo = new EnumerationOptions { RecurseSubdirectories = false, IgnoreInaccessible = true, AttributesToSkip = skip, ReturnSpecialDirectories = false, BufferSize = 64 * 1024 };
            var entries = new FileSystemEnumerable<Entry>(dir,
                (ref FileSystemEntry e) => new Entry(e.FileName.ToString(), e.IsDirectory, e.Attributes, e.IsDirectory ? 0 : e.Length, e.CreationTimeUtc.UtcDateTime, e.LastWriteTimeUtc.UtcDateTime), eo);
            foreach (var e in entries)
            {
                ct.ThrowIfCancellationRequested();
                if (!options.IncludeHidden && (e.Attr & FileAttributes.Hidden) != 0) { Skip(e.IsDir ? "Hidden folders" : "Hidden files"); continue; }
                if (e.IsDir && !options.Recursive) continue;
                if (e.Name.EndsWith('.') || e.Name.EndsWith(' ')) { Skip("Names ending in a dot or a space (Windows cannot open them safely)"); continue; }
                if (e.IsDir)
                {
                    if (options.ExcludeSystemFolders && (ProtectedPaths.IsProtectedDirectoryName(e.Name) || (e.Attr & FileAttributes.System) != 0)) { Skip("System / protected folders"); continue; }
                    var sub = System.IO.Path.Combine(dir, e.Name);
                    if ((e.Attr & FileAttributes.ReparsePoint) != 0)
                    {
                        if (!options.FollowReparsePoints) { Skip("Folder links / junctions (not followed)"); continue; }
                        if (LeadsToAnotherComputer(sub, isDirectory: true)) { Skip("Links that lead to another computer"); continue; }
                        string target;
                        try { target = Full(Directory.ResolveLinkTarget(sub, true)?.FullName ?? sub); } catch { continue; }
                        if (!visitedLinks.TryAdd(target, 0)) { Skip("Folder links already visited (loop guard)"); continue; }       // symlink/junction loop guard
                    }
                    var withSlash = Full(sub).TrimEnd('\\') + "\\";
                    if (_excludeDirs.Any(x => withSlash.StartsWith(x, StringComparison.OrdinalIgnoreCase))) { Skip("Folders you excluded"); continue; }
                    if (options.ExcludeSystemFolders && ProtectedPaths.IsProtected(sub)) { Skip("System / protected folders"); continue; }
                    enqueue(sub);
                    continue;
                }
                if ((e.Attr & FileAttributes.ReparsePoint) != 0 && !options.FollowReparsePoints) { Skip("File links (not followed)"); continue; }
                if ((e.Attr & FileAttributes.ReparsePoint) != 0 && LeadsToAnotherComputer(System.IO.Path.Combine(dir, e.Name), isDirectory: false)) { Skip("Links that lead to another computer"); continue; }
                if (options.ExcludeSystemFolders && (e.Attr & FileAttributes.System) != 0) { Skip("System files"); continue; }
                if (e.Name.EndsWith(Quarantine.QuarantineService.PartialSuffix, StringComparison.OrdinalIgnoreCase)) { Skip("DupScout's own unfinished temporary copies"); continue; }
                if ((e.Attr & CloudMask) != 0) { Interlocked.Increment(ref _skippedCloud); Skip("Online-only cloud files (not downloaded)"); continue; }
                if (e.Length < options.MinSizeBytes || (options.MaxSizeBytes > 0 && e.Length > options.MaxSizeBytes)) { Skip(e.Length < options.MinSizeBytes ? "Smaller than the minimum size" : "Larger than the maximum size"); continue; }
                var ext = System.IO.Path.GetExtension(e.Name).ToLowerInvariant();
                if (_includeExt.Count > 0 && !_includeExt.Contains(ext)) { Skip("File types you did not select"); continue; }
                if (options.ExcludePatterns.Any(p => FileSystemName.MatchesSimpleExpression(p, e.Name, true))) { Skip("Names you excluded"); continue; }
                var rec = new FileRecord
                {
                    Path = System.IO.Path.Combine(dir, e.Name), Size = e.Length, Extension = ext, CreatedUtc = e.Created, ModifiedUtc = e.Modified,
                    Attributes = e.Attr, Category = FileTypes.Classify(ext)
                };
                output.WriteAsync(rec, ct).AsTask().GetAwaiter().GetResult(); // bounded channel => backpressure
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { Interlocked.Increment(ref _inaccessible); log.Warn($"Cannot enumerate '{dir}': {ex.Message}"); Problem($"{dir}: cannot be read ({ex.GetType().Name}: {ex.Message})"); }
    }
}
