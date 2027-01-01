using System.Windows;

namespace DupScout.App.Services;

/// <summary>
/// Reduced motion: Windows "Animation effects" off (Settings > Accessibility > Visual effects) shows up as <see cref="SystemParameters.ClientAreaAnimation"/> = false.
/// Decorative animations (navigation slide, page fade-in, skeleton pulse) check <see cref="Enabled"/> and jump straight to the end state when it is false.
/// A busy spinner is NOT decorative (it is the only sign that work is going on) and keeps turning, like Windows' own progress rings.
/// QA aid: DUPSCOUT_QA_REDUCEDMOTION=1 forces the reduced mode for one run.
/// </summary>
internal static class Motion
{
    public static bool Enabled => SystemParameters.ClientAreaAnimation && Environment.GetEnvironmentVariable("DUPSCOUT_QA_REDUCEDMOTION") != "1";
}
