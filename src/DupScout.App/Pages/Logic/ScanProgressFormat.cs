using DupScout.Core.Models;

namespace DupScout.App.Pages.Logic;

/// <summary>Pure helpers that turn the engine's phased progress into the words and numbers the scan page shows.</summary>
public static class ScanProgressFormat
{
    /// <summary>Segoe Fluent Icons glyph for a step: pending circle, running dot, done check, skipped dash.</summary>
    public static string PhaseGlyph(PhaseState s) => s switch
    {
        PhaseState.Done => "",       // check mark
        PhaseState.Active => "",     // play (running)
        PhaseState.Skipped => "",    // remove / dash
        _ => "",                     // circle outline (waiting)
    };

    /// <summary>"42%" for the overall bar, or null while the total is not known yet (the bar is then indeterminate).</summary>
    public static string? OverallPercentText(ScanProgress? p, bool finished)
    {
        if (finished) return "100%";
        if (p == null || !p.OverallKnown) return null;
        return Math.Clamp(p.Overall, 0, 0.99).ToString("P0");
    }

    /// <summary>Files still to do in the current step, or null when the step has no measurable total.</summary>
    public static long? Remaining(ScanProgress? p) =>
        p is { PhaseDeterminate: true, FilesTotal: > 0 } ? Math.Max(0, p.FilesTotal - p.FilesDone) : null;

    /// <summary>Index (1-based) and count of steps for "Step 3 of 6", or null when the plan is not known.</summary>
    public static (int Index, int Count)? StepOfCount(ScanProgress? p) =>
        p is { Phases.Count: > 0, PhaseIndex: >= 0 } ? (p.PhaseIndex + 1, p.Phases.Count) : null;
}
