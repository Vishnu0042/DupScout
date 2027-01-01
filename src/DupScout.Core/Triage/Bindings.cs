namespace DupScout.Core.Triage;

/// <summary>
/// Shortcut rules (pure). A gesture is "Ctrl+Shift+Z" style using WPF key names, or a mouse button name (Middle, XButton1, XButton2).
/// The number pad and the number row are the same key.
/// </summary>
public static class Bindings
{
    public static readonly string[] MouseButtons = { "Middle", "XButton1", "XButton2" };

    /// <summary>Commands and their default gestures (destinations default to 1..9).</summary>
    public static readonly (string Command, string Label, string Default)[] Commands =
    {
        ("Skip", "Skip", "Space"), ("Undo", "Undo last move", "Ctrl+Z"), ("Previous", "Previous file", "Left"), ("Next", "Next file", "Right"),
        ("PlayPause", "Play / pause", "K"), ("Mute", "Mute", "M"), ("ZoomIn", "Zoom in", "OemPlus"), ("ZoomOut", "Zoom out", "OemMinus"), ("Fit", "Fit to window", "F"),
        ("ActualSize", "Actual size", "D0"), ("Rotate", "Rotate", "R"), ("PagePrevious", "Previous page / slide", "PageUp"), ("PageNext", "Next page / slide", "PageDown"),
        ("Info", "File information", "I"), ("FullScreen", "Full screen", "F11"), ("Pause", "Pause session", "P"),
    };

    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    { "Ctrl+D1", "Ctrl+D2", "Ctrl+D3", "Ctrl+D4", "Ctrl+D5", "Ctrl+D6", "Ctrl+D7", "Ctrl+D8", "Ctrl+D9", "Ctrl+B", "Ctrl+N", "Ctrl+T", "Tab", "Shift+Tab", "Escape", "Return", "Enter" };

    public static string Normalize(string key, bool ctrl = false, bool shift = false, bool alt = false)
    {
        if (key.Length == 7 && key.StartsWith("NumPad", StringComparison.Ordinal)) key = "D" + key[6];
        key = key switch { "Add" => "OemPlus", "Subtract" => "OemMinus", "Next" => "PageDown", "Prior" => "PageUp", _ => key };
        return (ctrl ? "Ctrl+" : "") + (alt ? "Alt+" : "") + (shift ? "Shift+" : "") + key;
    }

    /// <summary>Why a gesture cannot be assigned, or null.</summary>
    public static string? Refusal(string gesture)
    {
        if (gesture.Length == 0) return null;
        if (Reserved.Contains(gesture)) return Display(gesture) + " is used by DupScout or Windows.";
        var key = gesture[(gesture.LastIndexOf('+') + 1)..];
        if (gesture.Contains("Alt+") || key is "System" or "F10" or "LWin" or "RWin" or "LeftCtrl" or "RightCtrl" or "LeftShift" or "RightShift" or "LeftAlt" or "RightAlt" or "Apps")
            return Display(gesture) + " cannot be used as a shortcut.";
        return null;
    }

    public static string CommandGesture(TriageConfig c, string command) =>
        c.Keys.TryGetValue(command, out var g) ? g : Commands.First(x => x.Command == command).Default;

    private static IEnumerable<(string Gesture, string Owner)> All(TriageConfig c)
    {
        foreach (var d in c.Destinations.Where(d => d.Enabled))
        {
            if (d.Key.Length > 0) yield return (d.Key, d.Name);
            if (d.Mouse.Length > 0) yield return (d.Mouse, d.Name);
        }
        foreach (var (command, label, _) in Commands) if (CommandGesture(c, command) is { Length: > 0 } g) yield return (g, label);
    }

    /// <summary>Every problem with the current shortcuts, in words.</summary>
    public static List<string> Conflicts(TriageConfig c)
    {
        var all = All(c).ToList();
        var problems = all.Select(a => Refusal(a.Gesture)).Where(r => r != null).Select(r => r!).Distinct().ToList();
        problems.AddRange(all.GroupBy(a => a.Gesture, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1)
            .Select(g => $"{Display(g.Key)} is assigned to {string.Join(" and ", g.Select(x => $"\"{x.Owner}\""))}."));
        return problems;
    }

    /// <summary>What a gesture does: a destination, or a command name, or neither.</summary>
    public static (TriageDestination? Destination, string? Command) Resolve(TriageConfig c, string gesture)
    {
        var d = c.Destinations.FirstOrDefault(d => d.Enabled && (Same(d.Key, gesture) || Same(d.Mouse, gesture)));
        if (d != null) return (d, null);
        foreach (var (command, _, _) in Commands) if (Same(CommandGesture(c, command), gesture)) return (null, command);
        return (null, null);
    }

    private static bool Same(string a, string b) => a.Length > 0 && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    public static string NextFreeKey(TriageConfig c)
    {
        var used = All(c).Select(a => a.Gesture).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i <= 9; i++) if (!used.Contains("D" + i)) return "D" + i;
        return "";
    }

    public static void RestoreDefaults(TriageConfig c)
    {
        c.Keys.Clear();
        for (int i = 0; i < c.Destinations.Count; i++) { c.Destinations[i].Key = i < 9 ? "D" + (i + 1) : ""; c.Destinations[i].Mouse = ""; }
    }

    public static string Display(string gesture)
    {
        if (gesture.Length == 0) return "";
        var parts = gesture.Split('+');
        var key = parts[^1];
        parts[^1] = key switch
        {
            "OemPlus" => "+", "OemMinus" => "-", "Back" => "Backspace", "Middle" => "Middle click", "XButton1" => "Mouse Back", "XButton2" => "Mouse Forward",
            "PageUp" => "PgUp", "PageDown" => "PgDn", "Left" => "←", "Right" => "→", "Up" => "↑", "Down" => "↓",
            _ => key.Length == 2 && key[0] == 'D' && char.IsAsciiDigit(key[1]) ? key[1..] : key,
        };
        return string.Join("+", parts);
    }
}
