using DupScout.Core.Ai.Faces;

namespace DupScout.App.Photos.Logic;

/// <summary>What a People correction is, for the words and the safety rules around it (no WPF).</summary>
public enum PeopleAction { NotThisPerson, MoveTo, NotAFace, Confirm, AssignTo, AcceptSuggestions, NewPerson, Merge }

/// <summary>
/// The words and safety rules of the People page corrections: what a result line says (always naming the person and the number of faces), the label of the button that carries a choice out
/// (it names the person it will act on), when a keystroke may act, and when an action is big enough to ask first. Pure logic so it can be tested without a window.
/// </summary>
public static class PeopleActions
{
    /// <summary>How long a result can be taken back from the bar in the page. Long enough for a screen reader to read it and for a person to react; it pauses while the pointer or the keyboard is on the bar.</summary>
    public static readonly TimeSpan UndoWindow = TimeSpan.FromSeconds(20);

    /// <summary>From this many faces, "Not this person" and "Not a face" ask before they act (an undo exists, but it is time-limited and gone when the app closes).</summary>
    public const int ConfirmFrom = 10;

    static string Who(string? name) => string.IsNullOrWhiteSpace(name) ? "the unnamed person" : name.Trim();

    // ---- result lines (shown in the undo bar and announced) ----
    public static string Removed(int n, string? person) => $"{PeopleCaptions.Faces(n)} removed from {Who(person)}. They will not rejoin.";
    public static string RemovedFromTheirs(int n) => $"{PeopleCaptions.Faces(n)} removed from their groups. They will not rejoin.";
    public static string Moved(int n, string? target) => $"{PeopleCaptions.Faces(n)} moved to {Who(target)}.";
    public static string Excluded(int n) => $"{PeopleCaptions.Faces(n)} marked as not a face.";
    public static string Confirmed(int n, string? person) => $"{PeopleCaptions.Faces(n)} confirmed for {Who(person)}.";
    public static string Assigned(int n, string? target) => $"{PeopleCaptions.Faces(n)} assigned to {Who(target)}.";
    public static string Accepted(int n) => $"{PeopleCaptions.Faces(n)} placed as suggested.";
    public static string NewPerson(int n, string? name) => string.IsNullOrWhiteSpace(name) ? $"New person made from {PeopleCaptions.Faces(n)}." : $"New person \"{name.Trim()}\" made from {PeopleCaptions.Faces(n)}.";
    public static string Kept(int n) => $"{PeopleCaptions.Faces(n)} kept in their group.";

    public const string UndoneText = "Undone. The faces are back as they were.";
    public const string UndoStaleText = "This can no longer be undone: the people changed since (a regrouping, another correction or new analysis). Nothing was changed.";
    public const string UndoButton = "Undo";
    public const string UndoTip = "Put the faces back exactly as they were (Ctrl+Z)";
    public const string DismissTip = "Hide this message (the change stays)";

    /// <summary>Screen-reader text of the undo bar: the result, and what the button does.</summary>
    public static string UndoAnnouncement(string result) => result + " Press Ctrl+Z or the Undo button to take it back.";

    /// <summary>The busy line shown when a correction takes long (more than about 300 ms): says what is happening, to whom.</summary>
    public static string Busy(PeopleAction a, int n, string? target) => a switch
    {
        PeopleAction.MoveTo => $"Moving {PeopleCaptions.Faces(n)} to {Who(target)}...",
        PeopleAction.AssignTo => $"Assigning {PeopleCaptions.Faces(n)} to {Who(target)}...",
        PeopleAction.NotAFace => $"Marking {PeopleCaptions.Faces(n)} as not a face...",
        PeopleAction.NotThisPerson => $"Removing {PeopleCaptions.Faces(n)}...",
        PeopleAction.NewPerson => $"Making a new person from {PeopleCaptions.Faces(n)}...",
        _ => $"Saving your change to {PeopleCaptions.Faces(n)}...",
    };

    // ---- unreadable face data (made under another Windows account) ----
    public const string RereadButton = "Read faces again (keeps names)";
    public const string RereadTip = "Drops only the face data this Windows account cannot read and analyses those photos again. Your names, groups and corrections are kept.";

    /// <summary>The note under the People title: what is wrong, the gentle remedy first, and what the destructive one costs.</summary>
    public static string UnreadableNote(int photos) =>
        $"{PeopleCaptions.Photos(photos)} {(photos == 1 ? "has" : "have")} face data this Windows account cannot read (made under another account?). 'Read faces again' drops only that data and analyses those photos again: your names and corrections are kept. " +
        "'Erase all face data' (Settings and privacy) removes everything, names and corrections included.";

    public static string RereadDone(int photos) => photos == 0 ? "Nothing was unreadable. Your names and corrections are kept." : $"Dropped the unreadable face data of {PeopleCaptions.Photos(photos)}. Your names and corrections are kept; those photos are being analysed again.";

    // ---- the picker ("Move to...", "Assign to...", "Merge with...") ----
    /// <summary>Label of the button that carries a choice out. It names the target, so nobody moves faces to the wrong person by pressing Enter on a row they did not mean: what the button says is what happens.</summary>
    public static string PickButton(PeopleAction a, int n, string? target, bool hasTarget)
    {
        if (!hasTarget) return a switch { PeopleAction.MoveTo => "Move here", PeopleAction.AssignTo => "Assign here", PeopleAction.Merge => "Merge", _ => "Choose" };
        return a switch
        {
            PeopleAction.MoveTo => $"Move {PeopleCaptions.Faces(n)} to {Who(target)}",
            PeopleAction.AssignTo => $"Assign {PeopleCaptions.Faces(n)} to {Who(target)}",
            PeopleAction.Merge => $"Merge with {Who(target)}",
            _ => $"Choose {Who(target)}",
        };
    }

    /// <summary>The line under the title of the picker: what is about to be moved, and from where.</summary>
    public static string PickHint(PeopleAction a, int n, string? from) => a switch
    {
        PeopleAction.MoveTo => $"{PeopleCaptions.Faces(n)} will leave {Who(from)} and never rejoin that person. Choose who they belong to.",
        PeopleAction.AssignTo => $"{PeopleCaptions.Faces(n)} will be confirmed for the person you choose.",
        PeopleAction.Merge => "All faces of this person join the one you choose, and stay together.",
        _ => "",
    };

    public static string PickCount(int shown, int total, string query) =>
        total == 0 ? "There is no other person yet."
        : shown == 0 ? $"Nobody is called \"{query.Trim()}\". Unnamed people have no name to search for: clear the search to see everyone."
        : shown == total ? $"{total:N0} {(total == 1 ? "person" : "people")}"
        : $"{shown:N0} of {total:N0} people match";

    // ---- when a key may act ----
    /// <summary>
    /// Whether the Delete key may carry out "Not this person". Only while the keyboard is on the faces (not in a text box, not on a button or the name box), with a selection, when nothing is being saved,
    /// not for an auto-repeat (holding the key must never act twice), and only the plain key (Shift, Ctrl or Alt with Delete mean something else in Windows). Faces that are not in a person (the not-sorted list) have nothing to be removed from.
    /// </summary>
    public static bool DeleteMayAct(bool typing, bool facesFocused, int selected, bool busy, bool repeat, bool canRemove, bool plainKey = true) =>
        plainKey && !typing && facesFocused && selected > 0 && !busy && !repeat && canRemove;

    /// <summary>Ctrl+Z takes back the last correction unless the keyboard is in a text box (where it undoes typing).</summary>
    public static bool UndoKeyMayAct(bool typing, bool hasUndo, bool busy) => !typing && hasUndo && !busy;

    // ---- asking first ----
    public static bool NeedsConfirmation(PeopleAction a, int n, int groupSize) =>
        a is PeopleAction.NotThisPerson or PeopleAction.NotAFace && (n >= ConfirmFrom || (groupSize > 1 && n >= groupSize));

    public static string ConfirmTitle(PeopleAction a, int n) => a == PeopleAction.NotAFace ? $"Mark {PeopleCaptions.Faces(n)} as not a face?" : $"Remove {PeopleCaptions.Faces(n)} from this person?";

    public static string ConfirmBody(PeopleAction a, int n, string? person, int groupSize)
    {
        bool all = groupSize > 1 && n >= groupSize;
        if (a == PeopleAction.NotAFace)
            return $"{PeopleCaptions.Faces(n)} will be hidden everywhere in DupScout (posters, reflections, false detections). The photos are not changed. You can undo this right after, or bring a face back later.";
        return (all ? $"These are all the faces of {Who(person)}: the person will be empty. " : "") +
               $"{PeopleCaptions.Faces(n)} will leave {Who(person)} and never rejoin that person. The other faces of the group stay as they are, confirmed. Nothing is deleted. You can undo this right after.";
    }

    public static string ConfirmYes(PeopleAction a, int n) => a == PeopleAction.NotAFace ? $"Mark {PeopleCaptions.Faces(n)}" : $"Remove {PeopleCaptions.Faces(n)}";
}

/// <summary>The person picker's search: names only, case-insensitive, nobody is given a made-up name. Pure, so it can run on any thread.</summary>
public static class PersonFilter
{
    public static List<PersonItem> Apply(IReadOnlyList<PersonItem> people, string? query)
    {
        var q = (query ?? "").Trim();
        if (q.Length == 0) return people.ToList();
        var res = new List<PersonItem>();
        foreach (var p in people) if (p.Name is { } n && n.Contains(q, StringComparison.CurrentCultureIgnoreCase)) res.Add(p);
        return res;
    }
}

/// <summary>
/// One slot for the correction that can still be taken back, with a deadline that does not run while the pointer or the keyboard is on the bar. The clock is given by the caller, so the rules can be tested
/// without waiting, and it is a monotonic one (<see cref="Clock.Now"/>: a change of the system time or time zone neither ends nor extends the window). A new correction replaces the old one (only the last one can be undone:
/// an earlier undo could contradict what came after).
/// </summary>
public sealed class UndoSlot<T> where T : class
{
    private TimeSpan _deadline; private TimeSpan _pausedAt; private bool _paused;
    private readonly TimeSpan _window;
    public UndoSlot(TimeSpan window) { _window = window; }

    public T? Token { get; private set; }
    public string Message { get; private set; } = "";
    public bool Active => Token != null;

    public void Offer(T token, string message, TimeSpan now) { Token = token; Message = message; _deadline = now + _window; _paused = false; }
    public void Clear() { Token = null; Message = ""; _paused = false; }

    /// <summary>Stops the clock while someone is looking at the bar (pointer over it, keyboard on it).</summary>
    public void Hold(TimeSpan now) { if (Active && !_paused) { _paused = true; _pausedAt = now; } }
    public void Release(TimeSpan now) { if (Active && _paused) { _deadline += now - _pausedAt; _paused = false; } }

    public bool Expired(TimeSpan now) => Active && !_paused && now >= _deadline;
    /// <summary>Share of the window that is left (1 = just offered, 0 = gone), for a thin bar.</summary>
    public double Remaining(TimeSpan now) => !Active ? 0 : Math.Clamp(((_paused ? _deadline + (now - _pausedAt) : _deadline) - now).TotalMilliseconds / _window.TotalMilliseconds, 0, 1);

    /// <summary>Hands the token out exactly once (a second press of Undo, or Ctrl+Z after the button, finds nothing).</summary>
    public T? Take() { var t = Token; Clear(); return t; }
}

/// <summary>
/// "Only the latest request counts": starting a request cancels the one before it, and a result that arrives for an older request is recognised and dropped. Used for the picker's list loading and filtering,
/// so a slow answer to an earlier keystroke can never overwrite the answer to the current one.
/// </summary>
public sealed class LatestRequest : IDisposable
{
    private CancellationTokenSource _cts = new(); private int _n; private bool _disposed; private readonly object _gate = new();

    /// <summary>Starts a request. After <see cref="Dispose"/> (the window is closed) it hands out a token that is already cancelled and an id that is never current, instead of throwing.</summary>
    public (int Id, CancellationToken Token) Begin()
    {
        lock (_gate)
        {
            if (_disposed) return (-1, new CancellationToken(true));
            _cts.Cancel(); _cts.Dispose(); _cts = new CancellationTokenSource(); return (++_n, _cts.Token);
        }
    }
    public bool IsCurrent(int id) { lock (_gate) return !_disposed && id == _n; }
    public void CancelAll() { lock (_gate) { if (_disposed) return; _n++; _cts.Cancel(); } }
    public void Dispose() { lock (_gate) { if (_disposed) return; _disposed = true; _n++; _cts.Cancel(); _cts.Dispose(); } }
}

/// <summary>A monotonic clock for time-limited things (never moves backwards or jumps with the system time).</summary>
public static class Clock
{
    public static TimeSpan Now => TimeSpan.FromSeconds(System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency);
}
