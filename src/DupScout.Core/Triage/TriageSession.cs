using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using DupScout.Core.Infrastructure;
using DupScout.Core.Models;
using DupScout.Core.Quarantine;
using DupScout.Core.Scanning;

namespace DupScout.Core.Triage;

/// <summary>
/// One open sorting session: the review queue, one worker thread that does every move, undo and database write (in order),
/// and start-up recovery. Methods may be called from the UI thread and never touch the database there.
/// Events are raised on the worker thread; handlers must not block on the session (post to the UI instead).
/// </summary>
public sealed class TriageSession : IDisposable
{
    private readonly TriageStore _store;
    private readonly Func<QuarantineService> _mover;
    private readonly ILog _log;
    private readonly Semaphore _lease;
    private readonly object _gate = new();
    private readonly List<TriageItem> _items;
    private readonly List<TriageMove> _moves;
    private readonly BlockingCollection<Action> _jobs = new();
    private readonly Thread _worker;
    private readonly CancellationTokenSource _stop = new();
    private int _pending;
    private bool _disposed;

    public long Id { get; }
    public string Name { get; }
    public string Source { get; }
    public TriageConfig Config { get; private set; }
    public long CursorItem { get; set; }
    public int Filter { get; set; } = -1;          // FileCategory, -1 = all
    public bool Finished { get; set; }

    public event Action<TriageItem>? ItemChanged;
    public event Action<string>? Notice;
    public event Action<UndoBlocked>? UndoNeedsAnswer;
    public event Action<TriageItem>? Restored;

    public int Pending => Volatile.Read(ref _pending);
    /// <summary>What is in the source folder but deliberately not in the queue ("2 hidden files, ..."), so "all reviewed" never hides it. Empty = nothing.</summary>
    public string NotListed { get; private set; } = "";
    public IReadOnlyList<TriageItem> Items { get { lock (_gate) return _items.ToArray(); } }

    public TriageCounts Counts
    {
        get
        {
            lock (_gate)
            {
                int N(ItemState s) => _items.Count(i => i.State == s);
                return new(_items.Count, N(ItemState.Moved), N(ItemState.Skipped), N(ItemState.Pending) + N(ItemState.Queued), N(ItemState.Attention), N(ItemState.Missing));
            }
        }
    }

    // ---------------- create / open ----------------
    /// <summary>Everything that stops a session from being started, in words. Empty = ready.</summary>
    public static List<string> Validate(QuarantineService mover, string source, TriageConfig config)
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(source) || !System.IO.Path.IsPathFullyQualified(source) || !Directory.Exists(source)) { problems.Add("Choose a source folder that exists."); return problems; }
        if (mover.Refusal(System.IO.Path.Combine(System.IO.Path.GetFullPath(source), "file")) is { } why) problems.Add("Source folder: " + why.Reason);
        var usable = config.Destinations.Where(d => d.Enabled).ToList();
        if (usable.Count == 0) problems.Add("Add at least one destination.");
        foreach (var d in usable)
        {
            var label = string.IsNullOrWhiteSpace(d.Name) ? "A destination" : $"\"{d.Name}\"";
            if (string.IsNullOrWhiteSpace(d.Name)) problems.Add("Every destination needs a name.");
            if (string.IsNullOrWhiteSpace(d.Folder) || !System.IO.Path.IsPathFullyQualified(d.Folder)) { problems.Add(label + " needs a folder."); continue; }
            if (SameFolder(d.Folder, source)) problems.Add(label + " is the source folder itself.");
            else if (mover.Refusal(System.IO.Path.Combine(System.IO.Path.GetFullPath(d.Folder), "file")) is { } block) problems.Add(label + ": " + block.Reason);
            else if (!Directory.Exists(System.IO.Path.GetPathRoot(System.IO.Path.GetFullPath(d.Folder)))) problems.Add(label + ": the drive is not connected.");
        }
        problems.AddRange(Bindings.Conflicts(config));
        return problems.Distinct().ToList();
    }

    private static string Real(string folder)
    {
        var full = System.IO.Path.GetFullPath(folder);
        return (ProtectedPaths.RealPath(full) ?? full).TrimEnd('\\');
    }
    private static bool SameFolder(string a, string b) => string.Equals(Real(a), Real(b), StringComparison.OrdinalIgnoreCase);

    public static long Create(TriageStore store, string source, TriageConfig config)
    {
        source = System.IO.Path.GetFullPath(source);
        var folder = System.IO.Path.GetFileName(source.TrimEnd('\\'));
        return store.CreateSession($"{(folder.Length == 0 ? source : folder)} - {DateTime.Now:d MMM HH:mm}", source, config.Clone());
    }

    private static Semaphore Lease(long id, string leaseKey) =>
        new(1, 1, @"Local\DupScout.Triage." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(leaseKey.ToUpperInvariant() + "|" + id)))[..24]);

    /// <summary>Drops a session's record. Files are not touched. Refused while it is open, or while a move in it was never settled.</summary>
    public static void Forget(TriageStore store, long id, string leaseKey = "")
    {
        using var lease = Lease(id, leaseKey);
        if (!lease.WaitOne(0)) throw new InvalidOperationException("This session is open in a DupScout window. Close it there first.");
        try
        {
            if (store.LoadMoves(id).Any(m => m.State is MoveState.Intent or MoveState.Undoing))
                throw new InvalidOperationException("A move in this session was interrupted and is not settled yet. Resume the session once (with its drives connected), then forget it.");
            store.RemoveSession(id);
        }
        finally { lease.Release(); }
    }

    /// <summary>Opens a session: recovery and the folder listing are queued first; await <see cref="Ready"/> before showing the queue.</summary>
    public TriageSession(TriageStore store, Func<QuarantineService> mover, long id, ILog? log = null, string leaseKey = "")
    {
        _store = store; _mover = mover; _log = log ?? NullLog.Instance; Id = id;
        _lease = Lease(id, leaseKey);
        if (!_lease.WaitOne(0)) { _lease.Dispose(); throw new InvalidOperationException("This session is already open in another DupScout window."); }
        try
        {
            var row = store.GetSession(id) ?? throw new InvalidOperationException("That session no longer exists.");
            Name = row.Name; Source = row.Source; Config = row.Config; CursorItem = row.CursorItem; Filter = row.Filter; Finished = row.Finished;
            _items = store.LoadItems(id);
            // an edited database must not make the app ask about, or preview, a file from anywhere else
            var inside = ProtectedPaths.Full(Source).TrimEnd('\\') + "\\";
            _items.RemoveAll(i => { try { return !ProtectedPaths.Full(i.Path).StartsWith(inside, StringComparison.OrdinalIgnoreCase); } catch { return true; } });
            _moves = store.LoadMoves(id);
        }
        catch { _lease.Release(); _lease.Dispose(); throw; }
        _worker = new Thread(Work) { IsBackground = true, Name = "DupScout triage" };
        _worker.SetApartmentState(ApartmentState.MTA);
        _worker.Start();
        Ready = Run(() => { Recover(); Refresh(); });
    }

    public Task Ready { get; }
    public Task RefreshAsync() => Run(Refresh);
    /// <summary>Completes when everything queued so far has been done.</summary>
    public Task DrainAsync() => Run(() => { });

    private void Work()
    {
        foreach (var job in _jobs.GetConsumingEnumerable())
        {
            try { job(); }
            catch (Exception ex) { _log.Error("Triage job failed", ex); Notice?.Invoke("Something went wrong: " + ex.Message); }
            finally { Interlocked.Decrement(ref _pending); }
        }
    }

    private void Enqueue(Action job) { Interlocked.Increment(ref _pending); _jobs.Add(job); }

    private Task Run(Action job)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(() => { try { job(); done.SetResult(); } catch (Exception ex) { done.SetException(ex); } });
        return done.Task;
    }

    private TriageItem? Item(long id) => _items.FirstOrDefault(i => i.Id == id);

    public void Save() => Enqueue(() => _store.SaveSession(Id, Config, CursorItem, Filter, Finished));

    /// <summary>Changes destinations or options of this session (queued moves keep the folder they were given).</summary>
    public void UpdateConfig(TriageConfig config) { Config = config.Clone(); Save(); }

    // ---------------- user actions ----------------
    public bool CanSort(TriageItem item)
    {
        // an interrupted move that could not be checked yet (drive offline) is still open: sorting the file elsewhere would end in two copies
        lock (_gate) return item.State is ItemState.Pending or ItemState.Skipped or ItemState.Attention
            && !_moves.Any(m => m.ItemId == item.Id && m.State is MoveState.SourceKept or MoveState.Intent or MoveState.Undoing);
    }

    /// <summary>Queues a move and returns at once. <paramref name="conflict"/> overrides the session's rule (used after asking the user).</summary>
    public bool Sort(long itemId, string destinationId, ConflictPolicy? conflict = null)
    {
        TriageMove move; TriageItem item;
        lock (_gate)
        {
            var found = Item(itemId);
            var dest = Config.Destinations.FirstOrDefault(d => d.Id == destinationId && d.Enabled);
            if (found == null || dest == null || !CanSort(found)) return false;
            item = found;
            move = new TriageMove { ItemId = item.Id, DestName = dest.Name, Folder = System.IO.Path.GetFullPath(dest.Folder), Source = item.Path, State = MoveState.Queued, Conflict = conflict ?? Config.Conflict };
            item.State = ItemState.Queued; item.DestName = dest.Name; item.Note = null;
            _moves.Add(move);
        }
        Enqueue(() => RunMove(move, item));
        ItemChanged?.Invoke(item);
        return true;
    }

    public bool Skip(long itemId)
    {
        TriageItem item;
        lock (_gate)
        {
            var found = Item(itemId);
            if (found is not { State: ItemState.Pending or ItemState.Attention or ItemState.Skipped }) return false;
            item = found; item.State = ItemState.Skipped; item.Note = null;
        }
        Enqueue(() => Persist(item, null));
        ItemChanged?.Invoke(item);
        return true;
    }

    /// <summary>Takes back the newest move (still waiting: cancelled; done: moved back). Returns the file concerned, or null when there is nothing to undo.</summary>
    public TriageItem? Undo()
    {
        TriageMove? move; TriageItem? item;
        lock (_gate)
        {
            move = _moves.LastOrDefault(m => !m.UndoRequested && m.State is MoveState.Queued or MoveState.Intent or MoveState.Done);
            if (move == null) return null;
            item = Item(move.ItemId);
            if (item == null) return null;
            if (move.State == MoveState.Queued) { move.State = MoveState.Cancelled; item.State = ItemState.Pending; item.DestName = null; }
            else move.UndoRequested = true;
        }
        if (move.State == MoveState.Cancelled) { Enqueue(() => Persist(item, null)); ItemChanged?.Invoke(item); }
        else Enqueue(() => RunUndo(move, item, false, false));
        return item;
    }

    /// <summary>The user's answer to <see cref="UndoNeedsAnswer"/>.</summary>
    public void UndoAnyway(TriageMove move, bool allowRename, bool acceptEdited)
    {
        TriageItem? item;
        lock (_gate) { item = Item(move.ItemId); if (item == null || move.State != MoveState.Done) return; move.UndoRequested = true; }
        Enqueue(() => RunUndo(move, item, allowRename, acceptEdited));
    }

    // ---------------- worker ----------------
    private void Persist(TriageItem? item, TriageMove? move)
    {
        try
        {
            // the item first, the move last: a crash between the two leaves the move open, and recovery settles both from the disk
            if (item != null) _store.SaveItems(Id, new[] { item });
            if (move != null) _store.SaveMove(Id, move);
        }
        catch (Exception ex) { _log.Error("Could not record the session", ex); Notice?.Invoke("Could not save the session record: " + ex.Message); }
    }

    private TransferJournal Journal(TriageMove move, Action<string> target) => new(
        t => { target(t); _store.SaveMove(Id, move); },           // throwing here stops the move BEFORE the step it was about to record
        t => { move.Temp = t; _store.SaveMove(Id, move); },
        s => { move.Sha = s; _store.SaveMove(Id, move); });

    private static FileStamp? TryStamp(string path) { try { return QuarantineService.Stamp(path); } catch { return null; } }

    /// <summary>
    /// True when a folder between the source folder and the file (or the file itself) is a link now. Listing never goes through links, so one appeared afterwards, and following it
    /// would preview or move a file from somewhere else.
    /// </summary>
    private const string LinkNote = "A folder on the way to it is now a link to another place, so it is not followed.";
    public bool ReachedThroughLink(TriageItem item)
    {
        try
        {
            var root = System.IO.Path.GetFullPath(Source).TrimEnd('\\') + "\\";
            var full = System.IO.Path.GetFullPath(item.Path);
            return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) && QuarantineService.ThroughLink(full, root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }   // unreadable: the move itself will say why
    }

    private void RunMove(TriageMove move, TriageItem item)
    {
        lock (_gate) { if (move.State != MoveState.Queued) return; }
        if (_stop.IsCancellationRequested) { lock (_gate) { move.State = MoveState.Cancelled; item.State = ItemState.Pending; } return; }
        try
        {
            if (ReachedThroughLink(item)) { Settle(move, MoveState.Cancelled, item, ItemState.Attention, LinkNote); return; }
            var info = new FileInfo(move.Source);
            if (!info.Exists) { Settle(move, MoveState.Cancelled, item, ItemState.Missing, "It is no longer there."); return; }
            if (info.Length != item.Size || (info.LastWriteTimeUtc - item.ModifiedUtc).Duration() > TimeSpan.FromSeconds(2))
            {
                item.Size = info.Length; item.ModifiedUtc = info.LastWriteTimeUtc;
                Settle(move, MoveState.Cancelled, item, ItemState.Attention, "It changed after it was listed, so it was not moved. Look at it again.");
                return;
            }
            move.Stamp = QuarantineService.Stamp(move.Source);
            lock (_gate) { if (move.State != MoveState.Queued) return; move.State = MoveState.Intent; }
            _store.SaveMove(Id, move);                                   // written before the file is touched
            var result = _mover().Transfer(move.Source, QuarantineService.Candidates(move.Folder, item.Name, move.Conflict == ConflictPolicy.Rename),
                Journal(move, t => move.Target = t), _stop.Token, move.Stamp);
            move.Target = result.Target;
            if (result.Kind == TransferKind.SourceKept) { Settle(move, MoveState.SourceKept, item, ItemState.Attention, result.Note!); return; }
            Done(move, item);
        }
        catch (NameTakenException ex)
        {
            var skip = move.Conflict == ConflictPolicy.Skip;
            Settle(move, MoveState.Failed, item, skip ? ItemState.Skipped : ItemState.Attention, $"Not moved: \"{System.IO.Path.GetFileName(ex.TargetPath)}\" is already in {move.DestName}.");
        }
        catch (Exception ex)
        {
            // what is on disk decides, not the exception: a rename can succeed and the reply still be lost (network drives)
            if (move is { State: MoveState.Intent, Target: not null, Stamp: not null }
                && QuarantineService.Examine(move.Source, move.Stamp) == PathProbe.Absent && QuarantineService.Examine(move.Target, move.Stamp) == PathProbe.Match) { Done(move, item); return; }
            _log.Warn($"Triage move failed for {move.Source}: {ex}");
            if (ex is OperationCanceledException) Settle(move, MoveState.Cancelled, item, ItemState.Pending, null);
            else Settle(move, MoveState.Failed, item, File.Exists(move.Source) ? ItemState.Attention : ItemState.Missing, Explain(ex));
        }
    }

    private void Done(TriageMove move, TriageItem item)
    {
        move.Stamp = TryStamp(move.Target!) ?? move.Stamp;      // a copy on another drive is a new file there
        var saved = System.IO.Path.GetFileName(move.Target);
        Settle(move, MoveState.Done, item, ItemState.Moved, string.Equals(saved, item.Name, StringComparison.OrdinalIgnoreCase) ? null : "Saved as " + saved);
    }

    private void Settle(TriageMove move, MoveState moveState, TriageItem item, ItemState itemState, string? note)
    {
        lock (_gate) { move.State = moveState; item.State = itemState; item.Note = note; if (itemState == ItemState.Pending) item.DestName = null; }
        Persist(item, move.Id == 0 ? null : move);
        if (note != null && itemState is ItemState.Attention or ItemState.Missing or ItemState.Skipped) Notice?.Invoke($"{item.Name}: {note}");
        ItemChanged?.Invoke(item);
    }

    private void Block(TriageMove move, UndoBlock reason, string message) => UndoNeedsAnswer?.Invoke(new UndoBlocked(move, reason, message));

    private void RunUndo(TriageMove move, TriageItem item, bool allowRename, bool acceptEdited)
    {
        if (move.State != MoveState.Done || move.Target == null || move.Stamp == null) { move.UndoRequested = false; Notice?.Invoke($"{item.Name}: there is nothing to undo, it was not moved."); return; }
        var name = System.IO.Path.GetFileName(move.Source);
        if (ReachedThroughLink(item)) { move.UndoRequested = false; Notice?.Invoke($"{name} was not moved back. {LinkNote}"); return; }
        switch (QuarantineService.Examine(move.Target, move.Stamp))
        {
            case PathProbe.Unknown:
                move.UndoRequested = false; Block(move, UndoBlock.Unreachable, $"{name} cannot be reached at the moment (is the drive connected?). Try again later."); return;
            case PathProbe.Absent:
                Settle(move, MoveState.Failed, item, ItemState.Attention, "Undo is not possible: it was moved or deleted after it was sorted.");
                Block(move, UndoBlock.Gone, $"{name} is no longer at {move.Target}, so it cannot be moved back."); return;
            case PathProbe.Foreign:
                if (!SameFile(move.Target, move.Stamp))
                {
                    Settle(move, MoveState.Failed, item, ItemState.Attention, "Undo is not possible: a different file is now where it was put.");
                    Block(move, UndoBlock.Foreign, $"The file at {move.Target} is not the one DupScout moved, so it was left alone."); return;
                }
                if (!acceptEdited) { move.UndoRequested = false; Block(move, UndoBlock.Edited, $"{name} was edited after it was sorted. Move the edited file back?"); return; }
                move.Stamp = TryStamp(move.Target) ?? move.Stamp;
                break;
        }
        if (!allowRename && (File.Exists(move.Source) || Directory.Exists(move.Source)))
        {
            move.UndoRequested = false; Block(move, UndoBlock.NameTaken, $"Another file called {name} is now in the original folder. Restore next to it under a new name?"); return;
        }
        try
        {
            lock (_gate) move.State = MoveState.Undoing;
            move.UndoTarget = null; move.Temp = null; move.Sha = null;
            _store.SaveMove(Id, move);
            var back = System.IO.Path.GetDirectoryName(move.Source)!;
            var result = _mover().Transfer(move.Target, QuarantineService.Candidates(back, name, allowRename, "restored "), Journal(move, t => move.UndoTarget = t), _stop.Token, move.Stamp);
            move.UndoTarget = result.Target;
            if (result.Kind == TransferKind.SourceKept) { Settle(move, MoveState.SourceKept, item, ItemState.Attention, result.Note!); return; }
            UndoDone(move, item);
        }
        catch (Exception ex)
        {
            if (move is { UndoTarget: not null, Stamp: not null }
                && QuarantineService.Examine(move.Target, move.Stamp) == PathProbe.Absent && QuarantineService.Examine(move.UndoTarget, move.Stamp) == PathProbe.Match) { UndoDone(move, item); return; }
            _log.Warn($"Triage undo failed for {move.Target}: {ex}");
            Settle(move, MoveState.Done, item, ItemState.Moved, null);
            move.UndoRequested = false;
            Block(move, ex is NameTakenException ? UndoBlock.NameTaken : UndoBlock.Failed, $"Could not move {name} back: {Explain(ex)}");
        }
    }

    private static bool SameFile(string path, FileStamp stamp)
    {
        if (stamp.FileIndex == 0) return false;
        try
        {
            using var h = Hasher.OpenRead(path);
            var id = Hasher.GetIdentity(h);
            return id.VolumeSerial == stamp.Volume && id.FileIndex == stamp.FileIndex;
        }
        catch { return false; }
    }

    private void UndoDone(TriageMove move, TriageItem item)
    {
        var restored = move.UndoTarget!;
        var info = new FileInfo(restored);
        lock (_gate)
        {
            item.Path = restored; item.Relative = System.IO.Path.GetRelativePath(Source, restored);
            item.Size = info.Length; item.ModifiedUtc = info.LastWriteTimeUtc; item.DestName = null;
        }
        Settle(move, MoveState.Undone, item, ItemState.Pending, null);
        Restored?.Invoke(item);
    }

    // ---------------- recovery ----------------
    /// <summary>Settles moves and undos that a crash or a closed window interrupted, from what is on disk. Deletes nothing but our own unfinished copy while the original is proven in place.</summary>
    private void Recover()
    {
        foreach (var move in _moves.Where(m => m.State is MoveState.Intent or MoveState.Undoing).ToList())
        {
            var item = Item(move.ItemId);
            if (item == null) continue;
            bool undo = move.State == MoveState.Undoing;
            var from = undo ? move.Target! : move.Source;
            var to = undo ? move.UndoTarget : move.Target;
            if (move.Stamp == null) { Settle(move, MoveState.Failed, item, ItemState.Attention, "An interrupted move could not be checked. Nothing was deleted."); continue; }
            var a = QuarantineService.Examine(from, move.Stamp);
            var b = to == null ? PathProbe.Absent : QuarantineService.Examine(to, move.Stamp);
            if (a == PathProbe.Unknown || b == PathProbe.Unknown)
            {
                move.UndoRequested = true;       // not undoable until it is settled; looked at again when the session is next opened
                item.State = ItemState.Attention; item.Note = "A move was interrupted and a drive is not reachable. Reconnect it and reopen the session.";
                Persist(item, null);
                continue;
            }
            if (a == PathProbe.Match && b != PathProbe.Match)
            {
                if (move.Temp != null) _mover().DiscardTriageTemp(move.Temp);
                if (undo) Settle(move, MoveState.Done, item, ItemState.Moved, null);
                else Settle(move, MoveState.Failed, item, ItemState.Pending, null);
            }
            else if (a == PathProbe.Match)
                Settle(move, MoveState.SourceKept, item, ItemState.Attention, $"A move was interrupted after the copy was made. Both copies exist and both were kept: {from} and {to}.");
            else if (b == PathProbe.Match) Finish(move, item, undo);
            else if (a == PathProbe.Absent && b == PathProbe.Absent && move.Temp != null && move.Sha != null
                     && to != null && _mover().CompleteTriageTemp(move.Temp, to, move.Sha)) Finish(move, item, undo);
            else Settle(move, MoveState.Failed, item, ItemState.Attention, $"An interrupted move could not be verified. Nothing was deleted. Check {from} and {System.IO.Path.GetDirectoryName(to ?? move.Folder)}.");
        }
        // a file whose move was never written down was never touched
        foreach (var i in _items.Where(i => i.State == ItemState.Queued)) i.State = ItemState.Pending;

        void Finish(TriageMove move, TriageItem item, bool undo) { if (undo) UndoDone(move, item); else Done(move, item); }
    }

    // ---------------- queue ----------------
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)] private static extern int StrCmpLogicalW(string a, string b);

    /// <summary>Lists the source folder again: new files join the queue, files that vanished are marked, moved ones stay moved.</summary>
    private void Refresh()
    {
        if (!Directory.Exists(Source)) { Notice?.Invoke($"The source folder cannot be reached: {Source}"); return; }
        var found = Enumerate();
        var changed = new List<TriageItem>();
        var added = new List<TriageItem>();
        lock (_gate)
        {
            var byPath = new Dictionary<string, TriageItem>(StringComparer.OrdinalIgnoreCase);
            foreach (var i in _items.Where(i => i.State != ItemState.Moved)) byPath[i.Path] = i;
            var seen = new HashSet<TriageItem>();
            foreach (var f in found)
            {
                if (byPath.TryGetValue(f.Path, out var item))
                {
                    seen.Add(item);
                    bool differs = item.Size != f.Size || item.ModifiedUtc != f.ModifiedUtc || item.State == ItemState.Missing;
                    if (!differs) continue;
                    item.Size = f.Size; item.ModifiedUtc = f.ModifiedUtc;
                    if (item.State == ItemState.Missing) { item.State = ItemState.Pending; item.Note = null; }
                    changed.Add(item);
                }
                else added.Add(new TriageItem { Path = f.Path, Relative = System.IO.Path.GetRelativePath(Source, f.Path), Category = f.Category, Size = f.Size, ModifiedUtc = f.ModifiedUtc, State = ItemState.Pending });
            }
            // (an item that needs attention keeps its explanation: recovery may have put it there precisely because the file is gone)
            foreach (var item in byPath.Values.Where(i => !seen.Contains(i) && i.State is ItemState.Pending or ItemState.Skipped))
            {
                bool linked = ReachedThroughLink(item);             // asked first: looking for the file would already follow the link
                if (!linked && File.Exists(item.Path)) continue;
                item.State = ItemState.Missing; item.Note = linked ? LinkNote : "It is no longer there."; changed.Add(item);
            }
            added.Sort((x, y) => StrCmpLogicalW(x.Relative, y.Relative));
            changed.AddRange(added);
        }
        // saved before they join the queue: the store gives each its id, and an item without one could be sorted in another's place
        _store.SaveItems(Id, changed);
        lock (_gate) _items.AddRange(added);
    }

    private List<FileRecord> Enumerate()
    {
        var source = Source.TrimEnd('\\') + "\\";
        var realSource = Real(Source) + "\\";
        var exclude = new List<string>();
        foreach (var folder in Config.Destinations.Select(d => d.Folder).Concat(_moves.Select(m => m.Folder)).Where(f => System.IO.Path.IsPathFullyQualified(f)))
        {
            // a destination inside the source must not feed sorted files back into the queue, whichever way its path is written
            var real = Real(folder) + "\\";
            if (real.Length > realSource.Length && real.StartsWith(realSource, StringComparison.OrdinalIgnoreCase)) exclude.Add(source + real[realSource.Length..]);
            var plain = System.IO.Path.GetFullPath(folder).TrimEnd('\\') + "\\";
            if (plain.Length > source.Length && plain.StartsWith(source, StringComparison.OrdinalIgnoreCase)) exclude.Add(plain);
        }
        var options = new ScanOptions { Roots = { Source }, ExcludeFolders = exclude, MinSizeBytes = 0, Recursive = Config.Recursive };
        var channel = Channel.CreateUnbounded<FileRecord>();
        var enumerator = new FileEnumerator(options, _log);
        enumerator.RunAsync(channel.Writer, new ScanControl(), _stop.Token).GetAwaiter().GetResult();
        NotListed = string.Join(", ", enumerator.Skipped.Where(k => k.Key != "Folders you excluded").OrderBy(k => k.Key).Select(k => $"{k.Value} {k.Key.ToLowerInvariant()}")
            .Concat(enumerator.Inaccessible > 0 ? new[] { $"{enumerator.Inaccessible} folders or files that could not be read" } : Array.Empty<string>()));
        var list = new List<FileRecord>();
        while (channel.Reader.TryRead(out var f)) list.Add(f);
        return list;
    }

    public static string Explain(Exception ex) => ex switch
    {
        MoveRefusedException => "Not moved: " + ex.Message + ".",
        UnauthorizedAccessException => "Access denied. The file is where it was.",
        FileNotFoundException or DirectoryNotFoundException => "The file or folder is no longer there.",
        IOException io => (io.HResult & 0xFFFF) switch
        {
            32 or 33 => "Another program is using the file. Close it there and try again.",
            39 or 112 => "Not enough free space on the destination drive. The file is where it was.",
            _ => "Could not move it: " + io.Message,
        },
        _ => "Could not move it: " + ex.Message,
    };

    /// <summary>Finishes the queued moves (or, with <paramref name="cancel"/>, stops them: a half-copied file is removed and its original stays) and closes.</summary>
    public void Close(bool cancel)
    {
        if (_disposed) return;
        _disposed = true;
        if (cancel) _stop.Cancel();
        Save();
        _jobs.CompleteAdding();
        // closing for good: a worker still waiting for another operation's lock must not freeze the window (the process is ending)
        if (!cancel) _worker.Join();
        else if (!_worker.Join(TimeSpan.FromSeconds(15))) return;
        _lease.Release(); _lease.Dispose();
        _jobs.Dispose(); _stop.Dispose();
    }

    public void Dispose() => Close(false);
}
