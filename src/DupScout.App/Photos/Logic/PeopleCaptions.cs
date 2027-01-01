using DupScout.Core.Ai.Faces;
using DupScout.Core.Storage;

namespace DupScout.App.Photos.Logic;

/// <summary>What a face tile says about itself.</summary>
public enum FaceNote { None, Confirmed, Match, Suggestion, Weak }

/// <summary>
/// The words of the People page (no WPF): captions under a face, the explanation that goes with each, names for people who have none, and the line above the face list.
/// Every confidence number is explained in plain language in a tooltip; none of it is ever presented as proof.
/// </summary>
public static class PeopleCaptions
{
    /// <summary>A face whose average similarity to the rest of its group is below this is flagged "check" (same constant as the grouping uses, see docs/V5_PEOPLE_REPORT.md).</summary>
    public const float CheckBelow = 0.40f;

    public static string Photos(int n) => n == 1 ? "1 photo" : $"{n:N0} photos";
    public static string Faces(int n) => n == 1 ? "1 face" : $"{n:N0} faces";

    /// <summary>The name to show for a person; unnamed people are described, never given a made-up name.</summary>
    public static string DisplayName(string? name) => string.IsNullOrWhiteSpace(name) ? "Unnamed person" : name;

    public static string PersonSub(int photos, bool hidden) => Photos(photos) + (hidden ? ", hidden" : "");

    public static string PersonTip(string? name, int photos, int toCheck, bool hidden) =>
        (string.IsNullOrWhiteSpace(name) ? "Not named yet" : name) + ": " + PersonSub(photos, hidden) +
        (toCheck > 0 ? $". {Faces(toCheck)} in this group may not belong (worth a look)." : ".") + " Press Enter or double-click to open" + (string.IsNullOrWhiteSpace(name) ? " and give a name." : ".");

    public static string PersonAutomation(string? name, int photos, int toCheck, bool hidden) =>
        DisplayName(name) + ", " + PersonSub(photos, hidden) + (toCheck > 0 ? $", {Faces(toCheck)} worth checking" : "");

    public static string MatchText(float c) => $"{c:P0} match";

    public static string MatchTip(float c, bool needsReview) =>
        $"{c:P0} match: how much this face looks like the other faces in this person (average similarity). " +
        (needsReview ? $"It is below {CheckBelow:P0}, so it is marked 'check'. " : $"Under {CheckBelow:P0} a face is marked 'check'. ") +
        "A best guess, not proof.";

    public static string SuggestionText(string? personName, float s) => $"Maybe {(string.IsNullOrWhiteSpace(personName) ? "an unnamed person" : personName)} ({s:P0})";

    public static string SuggestionTip(string? personName, float s) =>
        $"This face looks {s:P0} like {(string.IsNullOrWhiteSpace(personName) ? "an unnamed person" : personName)}. It is only a question: nothing is assigned until you choose 'Yes, as suggested' or 'Assign to...'.";

    public const string ConfirmedText = "confirmed";
    public const string ConfirmedTip = "You confirmed this face (by naming the person or pressing Confirm). Automatic grouping never changes it.";
    public const string WeakText = "small or turned";
    public const string WeakTip = "Small, blurred or turned away: too unclear to place with certainty, so it is only a candidate.";
    public const string CheckTip = "Worth checking: this face sits loosely in the group. Keep it if it is right, or choose 'Not this person'.";

    /// <summary>Caption, tooltip and match strength (0..1, or null for no bar) of one face in a person's page or the to-check queue.</summary>
    public static (FaceNote Note, string Caption, string Tip, float? Strength) ForMember(FaceItem f)
    {
        if (f.Source == LinkSource.User) return (FaceNote.Confirmed, ConfirmedText, ConfirmedTip, null);
        if (f.Confidence is { } c) return (FaceNote.Match, MatchText(c), MatchTip(c, f.NeedsReview), c);
        if (f.Grade == FaceGrade.Weak) return (FaceNote.Weak, WeakText, WeakTip, null);
        return (FaceNote.None, "", "", null);
    }

    /// <summary>Caption of a face in the "not sorted yet" list.</summary>
    public static (FaceNote Note, string Caption, string Tip, float? Strength) ForUnsorted(FaceItem f, Suggestion? s)
    {
        if (s != null) return (FaceNote.Suggestion, SuggestionText(s.PersonName, s.Similarity), SuggestionTip(s.PersonName, s.Similarity), s.Similarity);
        if (f.Grade == FaceGrade.Weak) return (FaceNote.Weak, WeakText, WeakTip, null);
        return (FaceNote.None, "", "", null);
    }

    /// <summary>The bar above the selection actions: counts and the next useful thing to do.</summary>
    public static string SelectionText(int selected, int shown, int total)
    {
        if (selected > 0) return selected == 1 ? "1 face selected" : $"{selected:N0} of {shown:N0} faces selected";
        string more = total > shown ? $"Showing {shown:N0} of {total:N0}. " : "";
        return more + "Select faces to correct them: click, Ctrl or Shift for several, Ctrl+A for all. Enter opens the photo.";
    }
}
