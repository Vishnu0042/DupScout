using DupScout.Core.Models;
using DupScout.Core.Quarantine;

namespace DupScout.Core.Triage;

public enum ItemState { Pending, Queued, Moved, Skipped, Attention, Missing }
public enum MoveState { Queued, Intent, Done, Failed, Cancelled, SourceKept, Undoing, Undone }
public enum ConflictPolicy { Rename, Skip, Ask }

public sealed class TriageDestination
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "";
    public string Folder { get; set; } = "";
    public string Key { get; set; } = "";       // Bindings gesture, "" = none
    public string Mouse { get; set; } = "";     // "", "Middle", "XButton1", "XButton2"
    public string Color { get; set; } = "#3B82F6";
    public bool Enabled { get; set; } = true;
    /// <summary>Show a button for it on the review screen (its key and mouse button work either way).</summary>
    public bool ShowButton { get; set; } = true;
    public TriageDestination Clone() => (TriageDestination)MemberwiseClone();
}

public sealed class TriageConfig
{
    public List<TriageDestination> Destinations { get; set; } = new();
    /// <summary>Command name (Bindings.Commands) -> gesture. Missing entries use the default.</summary>
    public Dictionary<string, string> Keys { get; set; } = new();
    public ConflictPolicy Conflict { get; set; } = ConflictPolicy.Rename;
    public bool Recursive { get; set; }

    public TriageConfig Clone() => new()
    {
        Destinations = Destinations.Select(d => d.Clone()).ToList(), Keys = new(Keys), Conflict = Conflict, Recursive = Recursive,
    };
}

public sealed class TriageItem
{
    public long Id { get; set; }
    public string Path { get; set; } = "";
    public string Relative { get; set; } = "";
    public FileCategory Category { get; set; }
    public long Size { get; set; }
    public DateTime ModifiedUtc { get; set; }
    public ItemState State { get; set; }
    public string? Note { get; set; }
    public string? DestName { get; set; }
    public string Name => System.IO.Path.GetFileName(Path);
}

public sealed class TriageMove
{
    public long Id { get; set; }                  // 0 until the worker has written it
    public long ItemId { get; set; }
    public string DestName { get; set; } = "";
    public string Folder { get; set; } = "";
    public string Source { get; set; } = "";
    public string? Target { get; set; }
    public string? UndoTarget { get; set; }
    public string? Temp { get; set; }
    public string? Sha { get; set; }
    public FileStamp? Stamp { get; set; }
    public MoveState State { get; set; }
    public ConflictPolicy Conflict { get; set; }
    public bool UndoRequested { get; set; }
}

/// <summary>A session as listed on the start screen.</summary>
public sealed record TriageSessionInfo(long Id, string Name, string Source, DateTime UpdatedUtc, bool Finished, int Total, int Moved, int Skipped, int Remaining);

public sealed record TriageCounts(int Total, int Moved, int Skipped, int Remaining, int Attention, int Missing)
{
    public int Reviewed => Moved + Skipped;
}

/// <summary>Why an undo did not happen, and what the user may choose instead.</summary>
public enum UndoBlock { NameTaken, Edited, Gone, Foreign, Unreachable, Failed }
public sealed record UndoBlocked(TriageMove Move, UndoBlock Reason, string Message);
