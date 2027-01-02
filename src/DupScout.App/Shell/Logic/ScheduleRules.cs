using System.IO;

namespace DupScout.App.Shell.Logic;

/// <summary>Rules for Windows Task Scheduler registration (no WPF, so they are unit-tested).</summary>
public static class ScheduleRules
{
    /// <summary>
    /// Why this copy must not be registered as a recurring task, or null when it may be. A task keeps starting whatever sits at the program's path: on a removable or network drive,
    /// or for a portable copy on another drive than Windows (USB hard disks report themselves as fixed drives), another drive can later get the same letter.
    /// </summary>
    public static string? TaskRefusal(string exePath, bool portable, DriveType driveType, string systemRoot)
    {
        bool onSystemDrive = string.Equals(Path.GetPathRoot(exePath), systemRoot, StringComparison.OrdinalIgnoreCase);
        if (driveType == DriveType.Fixed && (!portable || onSystemDrive)) return null;
        return "Windows Task Scheduler is not used for " + (driveType == DriveType.Fixed ? "a portable copy on another drive than Windows" : "a program on a removable or network drive") +
            ": another drive can later get the same letter, and Windows would start whatever is there. The schedule still runs while DupScout is open.";
    }
}
