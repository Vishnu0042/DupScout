using DupScout.App.Photos.Logic;
using DupScout.Core.Ai;
using DupScout.Core.Ai.Faces;
using DupScout.Core.Storage;

namespace DupScout.Tests.Ui;

/// <summary>The wording of the People page: captions, explanations of every confidence number, names for unnamed people, the selection line.</summary>
public class PeopleCaptionsTests
{
    private static FaceItem Face(float? conf = null, bool review = false, LinkSource src = LinkSource.Auto, FaceGrade grade = FaceGrade.Good) =>
        new(@"C:\Pics\a.jpg", 0, new FaceBox(0.1f, 0.1f, 0.2f, 0.2f, 0.9f), grade, 1f, conf, 1, src, review, 1);

    [Fact]
    public void Unnamed_people_are_described_never_given_a_made_up_name()
    {
        Assert.Equal("Unnamed person", PeopleCaptions.DisplayName(null));
        Assert.Equal("Unnamed person", PeopleCaptions.DisplayName("   "));
        Assert.Equal("Ada", PeopleCaptions.DisplayName("Ada"));
    }

    [Fact]
    public void Counts_use_singular_and_thousands_separators()
    {
        Assert.Equal("1 photo", PeopleCaptions.Photos(1));
        Assert.Equal("9 photos", PeopleCaptions.Photos(9));
        Assert.Equal("1 face", PeopleCaptions.Faces(1));
        Assert.Equal(string.Format("{0:N0} faces", 12345), PeopleCaptions.Faces(12345));
        Assert.Equal("3 photos, hidden", PeopleCaptions.PersonSub(3, true));
    }

    [Fact]
    public void A_confirmed_face_says_so_and_has_no_match_bar()
    {
        var (note, cap, tip, strength) = PeopleCaptions.ForMember(Face(conf: 0.9f, src: LinkSource.User));
        Assert.Equal(FaceNote.Confirmed, note); Assert.Equal("confirmed", cap); Assert.Null(strength); Assert.Contains("never changes", tip);
    }

    [Fact]
    public void A_match_shows_the_percentage_and_explains_what_it_is()
    {
        var (note, cap, tip, strength) = PeopleCaptions.ForMember(Face(conf: 0.70f));
        Assert.Equal(FaceNote.Match, note); Assert.Equal(string.Format("{0:P0} match", 0.70f), cap); Assert.Equal(0.70f, strength);
        Assert.Contains("average similarity", tip); Assert.Contains("not proof", tip);
        Assert.DoesNotContain("so it is marked", PeopleCaptions.MatchTip(0.7f, false));
    }

    [Fact]
    public void A_loose_face_explains_why_it_is_flagged()
    {
        var tip = PeopleCaptions.MatchTip(0.31f, needsReview: true);
        Assert.Contains("below", tip); Assert.Contains("so it is marked 'check'", tip);
        Assert.Contains("worth checking", PeopleCaptions.CheckTip, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_weak_face_without_a_score_is_called_small_or_turned()
    {
        var (note, cap, _, strength) = PeopleCaptions.ForMember(Face(grade: FaceGrade.Weak));
        Assert.Equal(FaceNote.Weak, note); Assert.Equal("small or turned", cap); Assert.Null(strength);
        var none = PeopleCaptions.ForMember(Face());
        Assert.Equal(FaceNote.None, none.Note); Assert.Equal("", none.Caption);
    }

    [Fact]
    public void A_suggestion_is_a_question_never_an_assignment()
    {
        var f = Face();
        var s = new Suggestion(f, 7, null, 0.57f);
        var (note, cap, tip, strength) = PeopleCaptions.ForUnsorted(f, s);
        Assert.Equal(FaceNote.Suggestion, note); Assert.StartsWith("Maybe an unnamed person", cap); Assert.Equal(0.57f, strength);
        Assert.Contains("only a question", tip); Assert.Contains("nothing is assigned", tip);
        Assert.StartsWith("Maybe Ada", PeopleCaptions.SuggestionText("Ada", 0.5f));
    }

    [Fact]
    public void Selection_line_counts_and_says_what_to_do_next()
    {
        Assert.Equal("1 face selected", PeopleCaptions.SelectionText(1, 9, 9));
        Assert.Equal(string.Format("{0:N0} of {1:N0} faces selected", 3, 9), PeopleCaptions.SelectionText(3, 9, 9));
        var idle = PeopleCaptions.SelectionText(0, 150, 400);
        Assert.Contains("Showing", idle); Assert.Contains("Ctrl+A", idle); Assert.Contains("Enter opens the photo", idle);
        Assert.DoesNotContain("Showing", PeopleCaptions.SelectionText(0, 9, 9));
    }

    [Fact]
    public void Person_tile_text_mentions_faces_worth_a_look_and_how_to_open()
    {
        Assert.Contains("worth checking", PeopleCaptions.PersonAutomation(null, 8, 2, false));
        Assert.Contains("give a name", PeopleCaptions.PersonTip(null, 8, 0, false));
        Assert.DoesNotContain("give a name", PeopleCaptions.PersonTip("Ada", 8, 0, false));
        Assert.StartsWith("Ada, 8 photos", PeopleCaptions.PersonAutomation("Ada", 8, 0, false));
    }
}
