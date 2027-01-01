namespace DupScout.Core.Quarantine;

public enum OutcomeKind
{
    /// <summary>The file is now in the review folder (verified).</summary>
    Moved,
    /// <summary>DupScout decided not to move it just before the move (changed, keeper gone, protected...). The original was not touched.</summary>
    NotMoved,
    /// <summary>The move failed (access denied, in use, ...). The original was left in place.</summary>
    Failed,
    /// <summary>The user cancelled before this file's turn. Untouched.</summary>
    Cancelled,
}

/// <summary>What happened to one file, in words a non-technical person can act on.</summary>
public sealed record FileOutcome(string Path, string? ReviewPath, OutcomeKind Kind, string Headline, string? Guidance)
{
    public bool IsProblem => Kind is OutcomeKind.Failed or OutcomeKind.NotMoved;
}

/// <summary>Thrown when DupScout itself decides not to move a file (the original is left exactly as it was).</summary>
public sealed class MoveRefusedException : Exception
{
    public RefusalKind Kind { get; }
    public MoveRefusedException(RefusalKind kind, string message) : base(message) { Kind = kind; }
}

/// <summary>Turns exceptions from the file system into a headline plus a recovery hint. Pure, unit-tested.</summary>
public static class RemovalGuidance
{
    private const int ErrSharingViolation = 0x20, ErrLockViolation = 0x21, ErrHandleDiskFull = 0x27, ErrDiskFull = 0x70, ErrAccessDenied = 0x5, ErrPathNotFound = 0x3, ErrFileNotFound = 0x2, ErrFilenameTooLong = 0xCE;

    public static (OutcomeKind Kind, string Headline, string Guidance) Describe(Exception ex)
    {
        switch (ex)
        {
            case MoveRefusedException r:
                return (OutcomeKind.NotMoved, "Not moved: " + r.Message, r.Kind switch
                {
                    RefusalKind.ChangedSinceScan => "The file was edited after the scan, so it may no longer be a copy. Run the scan again and review the new results.",
                    RefusalKind.KeeperMissing or RefusalKind.LastCopy => "DupScout always keeps one copy in place. The copy that should have stayed is missing or changed, so nothing was moved. Check that folder, then scan again.",
                    RefusalKind.Protected => "DupScout never moves files out of system or program folders.",
                    _ => "The original was left exactly where it was.",
                });
            case OperationCanceledException:
                return (OutcomeKind.Cancelled, "Cancelled", "This file was not touched.");
            case PathTooLongException:
                return (OutcomeKind.Failed, "The path is too long for Windows", "Shorten a folder name or move the file closer to the drive's top level, or choose a shorter review folder in Settings. The original is still in place.");
            case UnauthorizedAccessException:
                return (OutcomeKind.Failed, "Access denied", "Windows did not allow the move. The file may belong to another user, be locked by security software, or sit in a protected folder. Check its Properties > Security tab. The original is still in place.");
            case FileNotFoundException or DirectoryNotFoundException:
                return (OutcomeKind.Failed, "The file is no longer there", "It was moved, renamed or removed after the scan. Nothing needs to be done.");
            case IOException io:
                {
                    int code = io.HResult & 0xFFFF;
                    if (code is ErrSharingViolation or ErrLockViolation)
                        return (OutcomeKind.Failed, "The file is in use by another program", "Close the program that has it open (a photo editor, a preview pane, a backup or cloud-sync tool), then try again. The original is still in place.");
                    if (code is ErrDiskFull or ErrHandleDiskFull)
                        return (OutcomeKind.Failed, "Not enough free space in the review folder's drive", "Free some space or choose another review folder in Settings. The original is still in place.");
                    if (code == ErrFilenameTooLong)
                        return (OutcomeKind.Failed, "The path is too long for Windows", "Shorten a folder name or choose a shorter review folder in Settings. The original is still in place.");
                    if (code is ErrAccessDenied)
                        return (OutcomeKind.Failed, "Access denied", "Windows did not allow the move. The original is still in place.");
                    if (io.Message.Contains("verification", StringComparison.OrdinalIgnoreCase))
                        return (OutcomeKind.Failed, "The copy could not be verified", "The copy in the review folder did not match the original, so the original was kept (or put back). If this repeats, check the drive's health. The original is safe.");
                    if (io.Message.Contains("already exists", StringComparison.OrdinalIgnoreCase))
                        return (OutcomeKind.Failed, "A file with that name is already in the review folder", "DupScout never overwrites. Try again; a new name is chosen.");
                    return (OutcomeKind.Failed, "The file could not be moved: " + io.Message, "The original was left in place. The details are in the log file.");
                }
            default:
                return (OutcomeKind.Failed, "The file could not be moved: " + ex.Message, "The original was left in place. The details are in the log file.");
        }
    }
}
