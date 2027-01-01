using DupScout.App.Photos.Logic;
using DupScout.Core.Ai;
using DupScout.Core.Ai.Faces;
using DupScout.Core.Storage;

namespace DupScout.Tests.Ui;

/// <summary>The words and safety rules around People corrections (5.1.1): result lines, button labels that name their target, when a key may act, when to ask first, the undo clock, and "latest request wins".</summary>
public class PeopleActionsTests
{
    static PersonItem Person(long id, string? name, int photos = 3)
    {
        var face = new FaceItem(@"C:\p\a.jpg", 0, new FaceBox(.1f, .1f, .2f, .2f, .9f), FaceGrade.Good, 1f, null, id, LinkSource.Auto, false, 1);
        return new PersonItem(id, name, photos, photos, face, 0, false, false);
    }

    // ---- words ----
    [Fact]
    public void Result_lines_say_how_many_faces_and_to_whom()
    {
        Assert.Equal("3 faces removed from Anna. They will not rejoin.", PeopleActions.Removed(3, "Anna"));
        Assert.Equal("1 face removed from the unnamed person. They will not rejoin.", PeopleActions.Removed(1, null));
        Assert.Equal("12 faces moved to Ben.", PeopleActions.Moved(12, "Ben"));
        Assert.Equal("2 faces moved to the unnamed person.", PeopleActions.Moved(2, "  "));
        Assert.Equal("1 face marked as not a face.", PeopleActions.Excluded(1));
        Assert.Equal("4 faces assigned to Carla.", PeopleActions.Assigned(4, "Carla"));
        Assert.Equal("New person \"Dee\" made from 2 faces.", PeopleActions.NewPerson(2, " Dee "));
        Assert.Equal("New person made from 2 faces.", PeopleActions.NewPerson(2, null));
    }

    [Fact]
    public void The_button_that_carries_out_a_choice_names_the_person_it_acts_on()
    {
        Assert.Equal("Move 3 faces to Anna", PeopleActions.PickButton(PeopleAction.MoveTo, 3, "Anna", true));
        Assert.Equal("Move 1 face to the unnamed person", PeopleActions.PickButton(PeopleAction.MoveTo, 1, null, true));
        Assert.Equal("Assign 5 faces to Ben", PeopleActions.PickButton(PeopleAction.AssignTo, 5, "Ben", true));
        Assert.Equal("Merge with Cy", PeopleActions.PickButton(PeopleAction.Merge, 0, "Cy", true));
        // nobody chosen yet: the button does not pretend to know
        Assert.Equal("Move here", PeopleActions.PickButton(PeopleAction.MoveTo, 3, null, false));
        Assert.Equal("Assign here", PeopleActions.PickButton(PeopleAction.AssignTo, 3, null, false));
        Assert.Contains("will leave Anna and never rejoin", PeopleActions.PickHint(PeopleAction.MoveTo, 3, "Anna"));
        Assert.Contains("3 faces", PeopleActions.PickHint(PeopleAction.MoveTo, 3, "Anna"));
    }

    [Fact]
    public void The_picker_count_line_explains_every_state()
    {
        Assert.Equal("There is no other person yet.", PeopleActions.PickCount(0, 0, ""));
        Assert.Contains("Nobody is called \"zed\"", PeopleActions.PickCount(0, 40, " zed "));
        Assert.Equal("1 person", PeopleActions.PickCount(1, 1, ""));
        Assert.Equal("40 people", PeopleActions.PickCount(40, 40, ""));
        Assert.Equal("3 of 40 people match", PeopleActions.PickCount(3, 40, "an"));
    }

    [Fact]
    public void The_busy_line_names_what_is_happening_and_to_whom()
    {
        Assert.Equal("Moving 1,200 faces to Anna...".Replace(",", System.Globalization.CultureInfo.CurrentCulture.NumberFormat.NumberGroupSeparator), PeopleActions.Busy(PeopleAction.MoveTo, 1200, "Anna"));
        Assert.Equal("Assigning 1 face to the unnamed person...", PeopleActions.Busy(PeopleAction.AssignTo, 1, null));
        Assert.Contains("not a face", PeopleActions.Busy(PeopleAction.NotAFace, 3, null));
    }

    // ---- keys ----
    [Theory]
    [InlineData(false, true, 2, false, false, true, true)]       // keyboard on the faces, two selected: acts
    [InlineData(true, true, 2, false, false, true, false)]       // typing in a text box (rename, search): never
    [InlineData(false, false, 2, false, false, true, false)]     // keyboard on a button or the name box, not on the faces
    [InlineData(false, true, 0, false, false, true, false)]      // nothing selected
    [InlineData(false, true, 2, true, false, true, false)]       // a change is being saved
    [InlineData(false, true, 2, false, true, true, false)]       // key repeat: holding Delete never acts twice
    [InlineData(false, true, 2, false, false, false, false)]     // faces that belong to nobody have nothing to be removed from
    public void Delete_acts_only_when_it_is_clearly_meant(bool typing, bool facesFocused, int selected, bool busy, bool repeat, bool canRemove, bool expected) =>
        Assert.Equal(expected, PeopleActions.DeleteMayAct(typing, facesFocused, selected, busy, repeat, canRemove));

    [Theory]
    [InlineData(false, true, false, true)]
    [InlineData(true, true, false, false)]      // Ctrl+Z in a text box undoes typing, not faces
    [InlineData(false, false, false, false)]    // nothing to undo
    [InlineData(false, true, true, false)]      // busy
    public void Ctrl_Z_takes_back_the_last_correction_unless_typing(bool typing, bool hasUndo, bool busy, bool expected) =>
        Assert.Equal(expected, PeopleActions.UndoKeyMayAct(typing, hasUndo, busy));

    // ---- asking first ----
    [Fact]
    public void Small_corrections_just_happen_and_big_ones_ask_first()
    {
        Assert.False(PeopleActions.NeedsConfirmation(PeopleAction.NotThisPerson, 1, 40));
        Assert.False(PeopleActions.NeedsConfirmation(PeopleAction.NotThisPerson, PeopleActions.ConfirmFrom - 1, 40));
        Assert.True(PeopleActions.NeedsConfirmation(PeopleAction.NotThisPerson, PeopleActions.ConfirmFrom, 40));
        Assert.True(PeopleActions.NeedsConfirmation(PeopleAction.NotAFace, 25, 0));
        Assert.True(PeopleActions.NeedsConfirmation(PeopleAction.NotThisPerson, 3, 3));            // all the faces of the person: it would be left empty
        Assert.False(PeopleActions.NeedsConfirmation(PeopleAction.NotThisPerson, 1, 1));           // a person of one face (the group needs two): not a "whole group" worth asking about
        Assert.False(PeopleActions.NeedsConfirmation(PeopleAction.MoveTo, 100, 100));             // the picker already names the target and the button says what happens
        Assert.False(PeopleActions.NeedsConfirmation(PeopleAction.Confirm, 100, 100));            // confirming loses nothing
    }

    [Fact]
    public void The_question_says_what_will_happen_to_whom_and_that_it_can_be_undone()
    {
        var all = PeopleActions.ConfirmBody(PeopleAction.NotThisPerson, 5, "Anna", 5);
        Assert.Contains("all the faces of Anna", all); Assert.Contains("never rejoin", all); Assert.Contains("undo", all);
        var some = PeopleActions.ConfirmBody(PeopleAction.NotThisPerson, 12, null, 40);
        Assert.Contains("the unnamed person", some); Assert.DoesNotContain("all the faces", some);
        Assert.Contains("The photos are not changed", PeopleActions.ConfirmBody(PeopleAction.NotAFace, 12, null, 0));
        Assert.Contains("12 faces", PeopleActions.ConfirmTitle(PeopleAction.NotAFace, 12));
    }

    // ---- undo clock ----
    [Fact]
    public void An_offered_correction_can_be_taken_once_and_expires_after_the_window()
    {
        var slot = new UndoSlot<string>(TimeSpan.FromSeconds(20)); var t0 = TimeSpan.Zero;
        Assert.False(slot.Active); Assert.False(slot.Expired(t0)); Assert.Null(slot.Take());
        slot.Offer("A", "3 faces removed", t0);
        Assert.True(slot.Active); Assert.Equal("3 faces removed", slot.Message);
        Assert.False(slot.Expired((t0 + TimeSpan.FromSeconds(19.9)))); Assert.True(slot.Expired((t0 + TimeSpan.FromSeconds(20))));
        Assert.Equal(1.0, slot.Remaining(t0), 3); Assert.Equal(0.5, slot.Remaining((t0 + TimeSpan.FromSeconds(10))), 3); Assert.Equal(0.0, slot.Remaining((t0 + TimeSpan.FromSeconds(25))), 3);
        Assert.Equal("A", slot.Take()); Assert.False(slot.Active); Assert.Null(slot.Take());       // a second press finds nothing
    }

    [Fact]
    public void A_new_correction_replaces_the_old_one_and_only_the_latest_can_be_undone()
    {
        var slot = new UndoSlot<string>(TimeSpan.FromSeconds(20)); var t0 = TimeSpan.Zero;
        slot.Offer("first", "one", t0); slot.Offer("second", "two", (t0 + TimeSpan.FromSeconds(5)));
        Assert.Equal("two", slot.Message); Assert.Equal("second", slot.Take()); Assert.Null(slot.Take());
        slot.Offer("third", "x", t0); slot.Clear(); Assert.False(slot.Active); Assert.False(slot.Expired((t0 + TimeSpan.FromDays(1))));
    }

    [Fact]
    public void The_clock_stops_while_the_pointer_or_keyboard_is_on_the_bar()
    {
        var slot = new UndoSlot<string>(TimeSpan.FromSeconds(20)); var t0 = TimeSpan.Zero;
        slot.Offer("A", "x", t0);
        slot.Hold((t0 + TimeSpan.FromSeconds(15)));                                                                  // pointer arrives with 5 s left
        Assert.False(slot.Expired((t0 + TimeSpan.FromMinutes(10))));                                                 // it can stay as long as someone is looking
        Assert.Equal(0.25, slot.Remaining((t0 + TimeSpan.FromMinutes(10))), 3);                                      // and does not run down meanwhile
        slot.Release((t0 + TimeSpan.FromMinutes(10)));                                                               // pointer leaves: the 5 s that were left start again
        Assert.False(slot.Expired((t0 + TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(4.9)))); Assert.True(slot.Expired((t0 + TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(5))));
        slot.Hold((t0 + TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1))); slot.Hold((t0 + TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(2)));       // a second hold does not restart the pause
        slot.Release((t0 + TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(3))); Assert.True(slot.Active);
    }

    // ---- latest request wins ----
    [Fact]
    public void A_newer_request_cancels_the_older_one_and_an_old_answer_is_recognised_as_stale()
    {
        using var req = new LatestRequest();
        var (id1, t1) = req.Begin(); Assert.True(req.IsCurrent(id1)); Assert.False(t1.IsCancellationRequested);
        var (id2, t2) = req.Begin();
        Assert.True(t1.IsCancellationRequested); Assert.False(t2.IsCancellationRequested);
        Assert.False(req.IsCurrent(id1)); Assert.True(req.IsCurrent(id2));
        req.CancelAll(); Assert.True(t2.IsCancellationRequested); Assert.False(req.IsCurrent(id2));   // closing the window drops whatever is still in flight
    }

    [Fact]
    public async Task A_slow_answer_to_an_earlier_keystroke_never_overwrites_the_current_one()
    {
        var people = Enumerable.Range(0, 50).Select(i => Person(i + 1, i % 2 == 0 ? $"Anna {i}" : $"Ben {i}")).ToList();
        using var req = new LatestRequest(); var shown = new List<string>(); object gate = new();
        async Task Type(string q, int slowMs)
        {
            var (id, ct) = req.Begin();
            List<PersonItem> found;
            try { found = await Task.Run(async () => { await Task.Delay(slowMs, ct); return PersonFilter.Apply(people, q); }, ct); }
            catch (OperationCanceledException) { return; }
            if (!req.IsCurrent(id)) return;
            lock (gate) shown.Add($"{q}:{found.Count}");
        }
        var first = Type("a", 400);        // an early, slow request ...
        await Task.Delay(30);
        var second = Type("anna", 10);     // ... and the keystroke that follows it, answered quickly
        await Task.WhenAll(first, second);
        Assert.Equal(new[] { "anna:25" }, shown);                                                      // only the latest result was ever shown
    }

    // ---- unreadable face data ----
    [Fact]
    public void The_unreadable_data_note_offers_the_gentle_remedy_first_and_says_what_erasing_costs()
    {
        var note = PeopleActions.UnreadableNote(3);
        Assert.Contains("3 photos have face data", note); Assert.Contains("Read faces again", note); Assert.Contains("names and corrections are kept", note);
        Assert.Contains("Erase all face data", note); Assert.Contains("names and corrections included", note);
        Assert.Contains("1 photo has face data", PeopleActions.UnreadableNote(1));
        Assert.Contains("keeps names", PeopleActions.RereadButton);
        Assert.Contains("kept", PeopleActions.RereadDone(0)); Assert.Contains("2 photos", PeopleActions.RereadDone(2)); Assert.Contains("analysed again", PeopleActions.RereadDone(2));
    }

    // ---- the picker's search ----
    [Fact]
    public void The_picker_search_matches_names_only_ignoring_case_and_never_invents_names()
    {
        var people = new List<PersonItem> { Person(1, "Anna Adams"), Person(2, null), Person(3, "Ben"), Person(4, "  "), Person(5, "hANNAh") };
        Assert.Equal(5, PersonFilter.Apply(people, "").Count); Assert.Equal(5, PersonFilter.Apply(people, null).Count); Assert.Equal(5, PersonFilter.Apply(people, "   ").Count);
        Assert.Equal(new long[] { 1, 5 }, PersonFilter.Apply(people, "anna").Select(p => p.Id));
        Assert.Equal(new long[] { 1, 5 }, PersonFilter.Apply(people, "  ANNA  ").Select(p => p.Id));
        Assert.Empty(PersonFilter.Apply(people, "unnamed"));                                           // an unnamed person is not found by the words used to describe it
        Assert.Empty(PersonFilter.Apply(people, "zzz"));
        var copy = PersonFilter.Apply(people, ""); copy.Clear(); Assert.Equal(5, people.Count);        // never hands out the source list itself
    }

    [Theory]
    [InlineData(true, true)]       // no modifier
    [InlineData(false, false)]     // Shift, Ctrl or Alt held: those mean something else in Windows
    public void Delete_acts_only_as_the_plain_key(bool plain, bool expected) =>
        Assert.Equal(expected, PeopleActions.DeleteMayAct(false, true, 2, false, false, true, plain));

    [Fact]
    public void A_closed_window_cannot_start_or_cancel_requests_and_never_throws()
    {
        var req = new LatestRequest(); var (id, t) = req.Begin(); req.Dispose();
        Assert.True(t.IsCancellationRequested); Assert.False(req.IsCurrent(id));
        var (id2, t2) = req.Begin();                                   // a late keystroke or a slow answer after the dialog closed
        Assert.True(t2.IsCancellationRequested); Assert.False(req.IsCurrent(id2));
        req.CancelAll(); req.Dispose();                                // and closing twice is harmless
    }

    [Fact]
    public void The_undo_clock_is_monotonic_and_independent_of_the_system_time()
    {
        var a = Clock.Now; Thread.Sleep(20); var b = Clock.Now;
        Assert.True(b > a); Assert.InRange((b - a).TotalMilliseconds, 10, 5000);
    }
}
