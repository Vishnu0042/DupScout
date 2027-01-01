using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using DupScout.App.Controls;
using DupScout.App.Photos.Logic;
using DupScout.App.Services;
using DupScout.Core.Ai;
using DupScout.Core.Ai.Faces;
using DupScout.Core.Storage;

namespace DupScout.App.Photos;

/// <summary>One person tile.</summary>
public sealed partial class PersonVm(PersonItem p) : ObservableObject
{
    public PersonItem P { get; } = p;
    [ObservableProperty] private ImageSource? _crop;
    public bool Named => !string.IsNullOrWhiteSpace(P.Name);
    /// <summary>Shown under the face: the name, or an invitation to give one (unnamed people are never given a made-up name).</summary>
    public string Title => Named ? P.Name! : "Add a name";
    public string PickTitle => PeopleCaptions.DisplayName(P.Name);
    public string Sub => PeopleCaptions.PersonSub(P.Photos, P.Hidden);
    public int ReviewCount => P.NeedsReview;
    public Visibility ReviewVisibility => P.NeedsReview > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string Tip => PeopleCaptions.PersonTip(P.Name, P.Photos, P.NeedsReview, P.Hidden);
    public string Automation => PeopleCaptions.PersonAutomation(P.Name, P.Photos, P.NeedsReview, P.Hidden);
    public FaceItem Cover => P.Cover;
}

/// <summary>One face tile.</summary>
public sealed partial class FaceVm(FaceItem f, FaceNote note, string caption, string tip, float? strength) : ObservableObject
{
    public FaceItem F { get; } = f;
    [ObservableProperty] private ImageSource? _crop;
    public FaceNote Note { get; } = note;
    public string Caption { get; } = caption;
    public string Tip { get; } = (f.NeedsReview ? PeopleCaptions.CheckTip + (tip.Length > 0 ? "\n" : "") : "") + tip;
    public double MatchPercent => Math.Round((strength ?? 0) * 100);
    public Visibility MatchVisibility => strength != null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility FlagVisibility => F.NeedsReview ? Visibility.Visible : Visibility.Collapsed;
    public string Automation => System.IO.Path.GetFileName(F.Path) + (F.NeedsReview ? ", worth checking" : "") + (Caption.Length > 0 ? ", " + Caption : "");
}

/// <summary>
/// People, with names and corrections. Groups come from the face templates DupScout made on this computer (see PeopleService). Nothing here is final until the user says so:
/// every person can be renamed, merged, split; any face can be removed, moved, excluded or confirmed; doubtful faces are shown as questions, never silently assigned.
/// Keyboard: arrows move, Enter opens (a person, or a face's photo), Esc or Backspace goes back (Esc first clears a selection), Ctrl+A selects all faces,
/// Delete = "Not this person", Ctrl+F searches. Everything the mouse can do is a button with a name.
/// </summary>
public partial class PeoplePanel : UserControl
{
    private enum Mode { Gallery, Person, Unsorted, Review }
    private const int PageSize = 150;

    private static DupScout.Core.AppServices Svc => AppState.Services;
    private static PeopleService Groups => Svc.Photos.Groups;
    private IReadOnlyList<string> Roots => Svc.Settings.PhotoFolders;

    private readonly Action<string> _flash; private readonly Action _toLibrary, _toModels, _analyse;
    private Mode _mode = Mode.Gallery; private long _personId, _lastPersonId; private PersonItem? _person;
    private List<PersonItem> _people = new(); private List<FaceItem> _faces = new(); private IReadOnlyList<Suggestion> _suggest = Array.Empty<Suggestion>();
    private int _shown, _reviewCount, _unsortedCount, _version; private bool _grouping, _updating, _focusPending;
    private PeopleSummary? _last;

    public PeoplePanel(Action<string> flash, Action openLibrary, Action openModels, Action analyse)
    {
        _flash = flash; _toLibrary = openLibrary; _toModels = openModels; _analyse = analyse; InitializeComponent();
        _undoTimer.Tick += (_, _) => UndoTick();
        Unloaded += (_, _) => { _undoTimer.Stop(); _searchTimer.Stop(); };                                   // no timer keeps ticking (and keeps the panel alive) after the page is left
        base.Loaded += (_, _) => { if (_undo.Active || _noteUntil != null) _undoTimer.Start(); };
        _searchTimer.Tick += (_, _) => { _searchTimer.Stop(); if (IsLoaded && _mode == Mode.Gallery) { _shown = 0; Render(); } };
    }

    // ---------------- undo ----------------
    private readonly UndoSlot<PeopleService.PeopleUndo> _undo = new(PeopleActions.UndoWindow);
    private readonly System.Windows.Threading.DispatcherTimer _undoTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly System.Windows.Threading.DispatcherTimer _searchTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private TimeSpan? _noteUntil;

    /// <summary>Shows what was just done, with Undo, and announces it to screen readers. Only the latest correction can be undone.</summary>
    private void ShowUndo(string result, PeopleService.PeopleUndo token)
    {
        _undo.Offer(token, result, Clock.Now); _noteUntil = null;
        UndoBtn.Visibility = Visibility.Visible; UndoClock.Visibility = Visibility.Visible; UndoClock.Value = 1;
        AutomationProperties.SetName(UndoBtn, PeopleActions.UndoButton + ": " + result);
        ShowBar(result); _undoTimer.Start();
    }

    /// <summary>A short message in the same place without Undo (the result of an undo, or why it could not be done).</summary>
    private void ShowNote(string text)
    {
        _undo.Clear(); _noteUntil = Clock.Now + TimeSpan.FromSeconds(8);
        UndoBtn.Visibility = Visibility.Collapsed; UndoClock.Visibility = Visibility.Collapsed;
        ShowBar(text); _undoTimer.Start();
    }

    private void ShowBar(string text)
    {
        UndoText.Text = text; UndoBar.Visibility = Visibility.Visible;
        AutomationProperties.SetName(UndoBar, "Last change: " + text);
        if (AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged)) UIElementAutomationPeer.CreatePeerForElement(UndoText)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void HideBar()
    {
        bool hadFocus = UndoBar.IsKeyboardFocusWithin;
        _undoTimer.Stop(); _noteUntil = null; UndoBar.Visibility = Visibility.Collapsed;
        if (hadFocus) { _focusPending = true; Dispatcher.BeginInvoke(FocusContent, System.Windows.Threading.DispatcherPriority.Loaded); }      // the keyboard must not be left on something that vanished
    }

    private void ClearUndo() { _undo.Clear(); HideBar(); }

    private void UndoTick()
    {
        var now = Clock.Now;
        if (_undo.Active) { if (_undo.Expired(now)) ClearUndo(); else UndoClock.Value = _undo.Remaining(now); }
        else if (_noteUntil is { } t && now >= t && !UndoBar.IsMouseOver && !UndoBar.IsKeyboardFocusWithin) HideBar();
        else if (_noteUntil == null) _undoTimer.Stop();
    }

    private void UndoBar_FocusChanged(object s, DependencyPropertyChangedEventArgs e) => UndoBar_HoldChanged(s, EventArgs.Empty);
    private void UndoBar_HoldChanged(object s, EventArgs e)
    {
        if (UndoBar.IsMouseOver || UndoBar.IsKeyboardFocusWithin) _undo.Hold(Clock.Now); else _undo.Release(Clock.Now);
    }
    private void Undo_Click(object s, RoutedEventArgs e) => UndoNow();
    private void UndoDismiss_Click(object s, RoutedEventArgs e) => ClearUndo();

    /// <summary>Takes the last correction back exactly (off the UI thread, one transaction). Declines, changing nothing, when the people changed in between.</summary>
    private async void UndoNow()
    {
        if (_busy || !_undo.Active) return;
        var message = _undo.Message; var token = _undo.Take(); if (token == null) return;
        HideBar(); LockUi("Putting the faces back...");
        bool ok = false, stale = false, failed = false;
        try { ok = await Task.Run(() => Groups.Undo(token)); stale = !ok; }
        catch (Exception ex) { failed = true; Svc.Log.Error("People undo failed", ex); Dialogs.Warn("That change could not be undone", ex.Message + "\n\nNothing was changed. You can try Undo again."); }
        finally { UnlockUi(); }
        if (failed) ShowUndo(message, token);       // an error (a busy database, say) is not a reason to lose the chance: the same undo is offered again, with a fresh window
        if (ok) ShowNote(PeopleActions.UndoneText); else if (stale) ShowNote(PeopleActions.UndoStaleText);
        _focusPending = true; Refresh();
    }

    /// <summary>Raised when the panel opens or leaves a person / list (true = detail), so the page can drop the filter chips that do not apply there.</summary>
    public event Action<bool>? DetailChanged;

    // ---------------- busy state ----------------
    private int _busyTok;
    /// <summary>Shows "something is happening" (spinner, text, moving bar). With a delay, quick loads never flash it.</summary>
    private async void BeginBusy(string text, int delayMs = 0)
    {
        int t = ++_busyTok;
        if (delayMs > 0) { await Task.Delay(delayMs); if (t != _busyTok) return; }
        BusyText.Text = text; BusyRow.Visibility = Visibility.Visible; HeadActions.IsEnabled = false;
    }
    private void EndBusy() { _busyTok++; BusyRow.Visibility = Visibility.Collapsed; HeadActions.IsEnabled = true; }

    // ---------------- data ----------------
    /// <summary>Reloads whatever is showing. <paramref name="regroup"/> groups the faces again first (after new photos were analysed).</summary>
    public async void Refresh(bool regroup = false)
    {
        if (!_qaDone) { _qaDone = true; _mode = Environment.GetEnvironmentVariable("DUPSCOUT_PEOPLE_MODE") switch { "unsorted" => Mode.Unsorted, "review" => Mode.Review, "person" => Mode.Person, _ => Mode.Gallery }; if (_mode == Mode.Person) _personId = long.TryParse(Environment.GetEnvironmentVariable("DUPSCOUT_PEOPLE_ID"), out var qid) ? qid : 1; }   // QA aid for screenshots
        int v = ++_version; var roots = Roots.ToList(); bool hidden = HiddenBox.IsChecked == true; var mode = _mode; long pid = _personId;
        if (roots.Count == 0) { ShowEmpty("Choose your photo folders first", "People are found in the photos of your folders.", ("Open Library", true, _toLibrary)); return; }
        if (!Svc.Settings.PeopleFeaturesEnabled) { ShowEmpty("People features are off", "Turn them on with the switch under 'Settings and privacy' to find and name the people in your photos. Everything stays on this computer.", ("Turn on", true, () => _analyse())); return; }
        if (!Svc.Photos.Has(ModelRole.FaceRecognition))
        {
            var m = ModelCatalog.Find("sface")!;
            ShowEmpty("Recognising people needs two small models", $"{m.Name} ({m.TotalBytes / 1048576} MB) and the face finder YuNet (0.2 MB). Install them in AI models; nothing is downloaded until you press Install.", ("Open AI models", true, _toModels)); return;
        }
        if (regroup) { ClearUndo(); BeginBusy("Grouping the faces again. Your names and corrections are kept."); }
        else BeginBusy(_grouped ? "Loading..." : "Looking at the faces in your photos...", _grouped ? 400 : 250);
        try
        {
            int unreadable = 0;
            var data = await Task.Run(() =>
            {
                var stats = Svc.Photos.Stats(roots);
                if (stats.Faces == 0) return new Loaded(stats, null, new(), 0, 0, new(), Array.Empty<Suggestion>(), null);
                PeopleSummary? sum = null; IReadOnlyList<PersonItem>? everyone = null;       // hidden people included: one pass serves the list, the person's header and the "first time" test
                if (regroup) { _grouping = true; sum = Groups.Rebuild(roots); }
                else if (!_grouped) { everyone = Groups.People(roots, true); if (everyone.Count == 0) { _grouping = true; sum = Groups.Rebuild(roots); everyone = null; } }
                _grouped = true;
                everyone ??= Groups.People(roots, true);
                var ppl = hidden ? everyone.ToList() : everyone.Where(p => !p.Hidden).ToList(); unreadable = Groups.UnreadablePhotos(roots);
                int review = Groups.ReviewQueue(roots).Count, unsorted = Groups.Unsorted(roots).Count;
                List<FaceItem> faces = new(); IReadOnlyList<Suggestion> sug = Array.Empty<Suggestion>(); PersonItem? person = null;
                if (mode == Mode.Person) { person = everyone.FirstOrDefault(p => p.Id == pid); faces = Groups.FacesOf(roots, pid).ToList(); }
                else if (mode == Mode.Unsorted) { faces = Groups.Unsorted(roots).ToList(); sug = Groups.Suggestions(roots); }
                else if (mode == Mode.Review) faces = Groups.ReviewQueue(roots).ToList();
                return new Loaded(stats, sum, ppl, review, unsorted, faces, sug, person);
            });
            _grouping = false;
            if (v != _version) return;
            EndBusy();
            _unreadable = unreadable;
            if (data.sum != null) _last = data.sum;
            if (QaFakeCheck) { data = data with { ppl = data.ppl.Select((p, i) => i < 3 ? p with { NeedsReview = i + 1 } : p).ToList(), faces = data.faces.Select((f, i) => i is 1 or 4 ? f with { NeedsReview = true, Confidence = 0.31f } : f).ToList() }; }   // QA aid: shows how "check" looks when the sample data has none
            _people = data.ppl; _reviewCount = data.review; _unsortedCount = data.unsorted; _faces = data.faces; _suggest = data.sug; _person = data.person;
            if (data.stats.Faces == 0)
            {
                ShowEmpty("No faces looked at yet", "Analyse your photos once with the face models installed. DupScout finds the faces, groups the ones that look like the same person, and leaves the rest for you. Face templates are stored on this computer, encrypted for your Windows account.", ("Analyse faces and people", true, _analyse), ("Open Library", false, _toLibrary)); return;
            }
            Render();
        }
        catch (Exception ex) { _grouping = false; if (v == _version) EndBusy(); Svc.Log.Error("People page failed", ex); ShowEmpty("People could not be loaded", ex.Message + "\n\nNothing was changed. Press Try again; if it keeps failing, the log folder (Settings > Data locations) has the details.", ("Try again", true, () => Refresh())); }
    }
    private static bool QaFakeCheck => Environment.GetEnvironmentVariable("DUPSCOUT_PEOPLE_FAKE_CHECK") == "1";
    private bool _grouped, _qaDone; private int _unreadable;
    private sealed record Loaded(PhotoStats stats, PeopleSummary? sum, List<PersonItem> ppl, int review, int unsorted, List<FaceItem> faces, IReadOnlyList<Suggestion> sug, PersonItem? person);

    // ---------------- rendering ----------------
    private void ShowEmpty(string title, string hint, params (string Text, bool Primary, Action Do)[] actions)
    {
        EndBusy();
        PeopleList.Visibility = FaceList.Visibility = Visibility.Collapsed; Toolbar.Visibility = Visibility.Collapsed; ActionBar.Visibility = Visibility.Collapsed; BackBtn.Visibility = Visibility.Collapsed; HeadAvatar.Visibility = Visibility.Collapsed;
        HeadActions.Children.Clear(); Title.Text = "People"; Sub.Text = ""; Head.Visibility = Visibility.Collapsed; DetailChanged?.Invoke(false);
        SetInlineEmpty("", title, hint, actions);
    }

    private void SetInlineEmpty(string glyph, string title, string hint, params (string Text, bool Primary, Action Do)[] actions)
    {
        Empty.Glyph = glyph; Empty.Title = title; Empty.Hint = hint;
        if (actions.Length == 0) Empty.ActionContent = null;
        else
        {
            var sp = new WrapPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
            foreach (var (t, primary, act) in actions) { var b = new Button { Content = t, Margin = new Thickness(5, 0, 5, 6), Padding = new Thickness(18, 7, 18, 7), Style = (Style)Application.Current.FindResource(primary ? "PrimaryButton" : "SecondaryButton") }; AutomationProperties.SetName(b, t); b.Click += (_, _) => act(); sp.Children.Add(b); }
            Empty.ActionContent = sp;
        }
        Empty.Visibility = Visibility.Visible;
    }

    private Button Act(string text, Action a, bool primary = false, string? tip = null, string? key = null)
    {
        var b = new Button { Content = text, Margin = new Thickness(0, 0, 8, 0), Style = (Style)FindResource(primary ? "PrimaryButton" : "SecondaryButton") };
        AutomationProperties.SetName(b, text); if (key != null) AutomationProperties.SetAcceleratorKey(b, key);
        if (tip != null) b.ToolTip = key != null ? $"{tip} ({key})" : tip; b.Click += (_, _) => a(); return b;
    }

    private void Render()
    {
        Empty.Visibility = Visibility.Collapsed; Head.Visibility = Visibility.Visible; HeadActions.Children.Clear(); Actions.Children.Clear(); _updating = true;
        DetailChanged?.Invoke(_mode != Mode.Gallery);
        bool gallery = _mode == Mode.Gallery;
        BackBtn.Visibility = gallery ? Visibility.Collapsed : Visibility.Visible; HeadAvatar.Visibility = _mode == Mode.Person ? Visibility.Visible : Visibility.Collapsed;
        PeopleList.Visibility = gallery ? Visibility.Visible : Visibility.Collapsed; FaceList.Visibility = gallery ? Visibility.Collapsed : Visibility.Visible;
        Toolbar.Visibility = Visibility.Visible;
        SearchBox.Visibility = HiddenBox.Visibility = ReviewChip.Visibility = UnsortedChip.Visibility = gallery ? Visibility.Visible : Visibility.Collapsed;
        NameHost.Visibility = SaveNameBtn.Visibility = _mode == Mode.Person ? Visibility.Visible : Visibility.Collapsed;
        ReviewChip.Content = $"To check  {_reviewCount:N0}"; UnsortedChip.Content = $"Not sorted yet  {_unsortedCount:N0}";
        ReviewChip.IsEnabled = _reviewCount > 0; UnsortedChip.IsEnabled = _unsortedCount > 0; ReviewChip.IsChecked = false; UnsortedChip.IsChecked = false;
        switch (_mode)
        {
            case Mode.Gallery:
            {
                var q = SearchBox.Text.Trim(); var list = _people.Where(p => q.Length == 0 || (p.Name?.Contains(q, StringComparison.CurrentCultureIgnoreCase) ?? false)).ToList();
                Title.Text = "People"; int named = _people.Count(p => p.Name != null);
                Sub.Text = $"{_people.Count:N0} {(_people.Count == 1 ? "person" : "people")} found, {named:N0} named. Groups are best guesses: open one to check it." + (_last != null ? $" ({_last.WithTemplate:N0} faces compared)" : "") + (_unreadable > 0 ? " " + PeopleActions.UnreadableNote(_unreadable) : "");
                if (_unreadable > 0) HeadActions.Children.Add(Act(PeopleActions.RereadButton, RereadFaces, primary: true, tip: PeopleActions.RereadTip));
                HeadActions.Children.Add(Act("Group again", () => Refresh(regroup: true), tip: "Group the faces again after analysing new photos. Your names and corrections are kept."));
                if (_people.Count == 0) { ShowEmpty(_unsortedCount > 0 ? "No one appears in two photos yet" : "No faces found", _unsortedCount > 0 ? $"{_unsortedCount:N0} faces were found but none of them matched another photo with enough certainty. Open 'Not sorted yet' to name them yourself." : "The face finder did not find faces in the analysed photos.", ("Not sorted yet", true, () => { _mode = Mode.Unsorted; Refresh(); })); ReviewChip.Visibility = UnsortedChip.Visibility = Visibility.Visible; Toolbar.Visibility = Visibility.Visible; }
                else if (list.Count == 0) { PeopleList.Visibility = Visibility.Collapsed; SetInlineEmpty("", "No one is called that", $"Nobody matches \"{q}\". Unnamed people have no name to search for: clear the search to see everyone.", ("Clear search", true, () => SearchBox.Clear())); }
                _shown = Math.Min(_keepShown ? Math.Max(_shown, PageSize) : PageSize, list.Count); _keepShown = false; Show(list.Take(_shown).Select(p => new PersonVm(p)).ToList(), list.Count);
                ActionBar.Visibility = list.Count > _shown ? Visibility.Visible : Visibility.Collapsed; ActionText.Text = $"Showing {_shown:N0} of {list.Count:N0} people"; MoreBtn.Visibility = list.Count > _shown ? Visibility.Visible : Visibility.Collapsed; _moreSource = list.Count;
                SelectAllBtn.Visibility = ClearBtn.Visibility = Actions.Visibility = Visibility.Collapsed;
                break;
            }
            case Mode.Person:
            {
                Title.Text = PeopleCaptions.DisplayName(_person?.Name); NameBox.Text = _person?.Name ?? "";
                int photos = _faces.Select(f => f.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count();
                Sub.Text = $"{PeopleCaptions.Faces(_faces.Count)} in {PeopleCaptions.Photos(photos)}. Faces marked 'check' sit loosely in this group." + (_person?.Hidden == true ? " This person is hidden from the list." : "");
                HeadActions.Children.Add(Act("Merge with...", MergeWith, tip: "This person and another are the same: join them."));
                HeadActions.Children.Add(Act(_person?.Hidden == true ? "Show again" : "Hide person", () => { var pid = _personId; var hide = _person?.Hidden != true; Do(() => Groups.Hide(pid, hide), hide ? "Person hidden." : "Person shown again.", toGallery: true); }, tip: "Keep this person out of the list (nothing is deleted)."));
                SetAvatar(_person?.Cover);
                SetFaces(f => PeopleCaptions.ForMember(f));
                break;
            }
            case Mode.Unsorted:
            {
                Title.Text = "Not sorted yet"; Sub.Text = $"{PeopleCaptions.Faces(_faces.Count)} DupScout could not place with enough certainty (small, turned away, blurred, or only seen once). Nothing here is guessed: a 'Maybe' is a question for you.";
                var sug = _suggest.ToDictionary(s => (s.Face.Path, s.Face.Index));
                SetFaces(f => PeopleCaptions.ForUnsorted(f, sug.TryGetValue((f.Path, f.Index), out var s) ? s : null));
                if (_faces.Count == 0) SetInlineEmpty("", "Everything is sorted", "No face is waiting to be placed. Faces of new photos appear here after you analyse them.", ("Back to all people", true, GoBack));
                break;
            }
            default:
                Title.Text = "Faces to check"; Sub.Text = "These sit loosely in their group. Keep the ones that are right and remove the others; removed faces never rejoin that person.";
                SetFaces(f => PeopleCaptions.ForMember(f));
                if (_faces.Count == 0) SetInlineEmpty("", "Nothing to check", "No face looks out of place right now. Faces that sit loosely in their group are listed here after the next analysis.", ("Back to all people", true, GoBack));
                break;
        }
        _updating = false; UpdateActions();
        if (_focusPending) { _focusPending = false; Dispatcher.BeginInvoke(FocusContent, System.Windows.Threading.DispatcherPriority.Loaded); }
        QaSelect();
    }

    private async void SetAvatar(FaceItem? cover)
    {
        HeadAvatarBrush.ImageSource = null; if (cover == null) return;
        if (FaceCrops.TryGet(cover, out var hit)) { HeadAvatarBrush.ImageSource = hit; return; }
        try { var img = await FaceCrops.LoadAsync(cover); if (_mode == Mode.Person) HeadAvatarBrush.ImageSource = img; } catch { }
    }

    private int _moreSource;
    private void Show(IEnumerable<PersonVm> items, int total) { var l = items.ToList(); PeopleList.ItemsSource = l; if (l.Count > 0) PeopleList.ScrollIntoView(l[0]); }

    private void SetFaces(Func<FaceItem, (FaceNote Note, string Caption, string Tip, float? Strength)> describe)
    {
        _shown = Math.Min(Math.Max(_shown, PageSize), _faces.Count); if (_mode != Mode.Gallery && _shownFor != _mode) { _shown = Math.Min(PageSize, _faces.Count); _shownFor = _mode; }
        var fl = _faces.Take(_shown).Select(f => { var d = describe(f); return new FaceVm(f, d.Note, d.Caption, d.Tip, d.Strength); }).ToList(); FaceList.ItemsSource = fl; if (fl.Count > 0 && _shown <= PageSize) FaceList.ScrollIntoView(fl[0]);
        FaceList.Visibility = fl.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        MoreBtn.Visibility = _faces.Count > _shown ? Visibility.Visible : Visibility.Collapsed; _moreSource = _faces.Count;
    }
    private Mode? _shownFor;

    private void More_Click(object s, RoutedEventArgs e) { _shown += PageSize; _keepShown = true; Render(); }
    private bool _keepShown;

    private IEnumerable<FaceItem> Selected() => FaceList.SelectedItems.Cast<FaceVm>().Select(v => v.F).ToList();

    private void UpdateActions()
    {
        if (_updating) return;
        Actions.Children.Clear();
        if (_mode == Mode.Gallery) { return; }
        if (_faces.Count == 0) { ActionBar.Visibility = Visibility.Collapsed; return; }
        var sel = Selected().ToList(); int n = sel.Count;
        ActionBar.Visibility = Visibility.Visible;
        ActionText.Text = PeopleCaptions.SelectionText(n, FaceList.Items.Count, _faces.Count);
        SelectAllBtn.Visibility = n < FaceList.Items.Count ? Visibility.Visible : Visibility.Collapsed; ClearBtn.Visibility = n > 0 ? Visibility.Visible : Visibility.Collapsed;
        Actions.Visibility = n == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (n == 0) return;
        int groupSize = _mode == Mode.Person ? _faces.Count : 0; string? pname = _person?.Name; long ppid = _personId;
        AutomationProperties.SetHelpText(FaceList, _mode == Mode.Unsorted ? "" : "Delete removes the selected faces from their person; the result can be undone with Ctrl+Z for a short time.");
        switch (_mode)
        {
            case Mode.Person:
                Actions.Children.Add(Act("Not this person", () => RemoveSelected(sel), tip: "Take the selected faces out of this person. They will not rejoin; you can undo right after, and 'Move to...' puts them with someone else", key: "Delete"));
                Actions.Children.Add(Act("Move to new person", () => DoUndoable(() => Groups.SplitUndoable(sel, ppid).Undo, PeopleActions.NewPerson(n, null), PeopleActions.Busy(PeopleAction.NewPerson, n, null), toGallery: true), tip: "Make a new person from the selected faces. They will not rejoin this one."));
                Actions.Children.Add(Act("Move to...", () => MoveTo(sel), tip: "Move the selected faces to another person. You choose who in the next step, and the button there names them."));
                Actions.Children.Add(Act("Confirm", () => { NoteFocus(); DoUndoable(() => Groups.AssignMany(sel, ppid), PeopleActions.Confirmed(n, pname), PeopleActions.Busy(PeopleAction.Confirm, n, null)); }, tip: "Mark these faces as correct; they stay with this person."));
                Actions.Children.Add(Act("Not a face", () => NotAFace(sel), tip: "A poster, a reflection or a false detection: hide it everywhere. You can undo right after, or bring it back later."));
                break;
            case Mode.Unsorted:
                Actions.Children.Add(Act("Assign to...", () => AssignTo(sel), primary: true, tip: "Choose the person these faces belong to. The button in the next step names them."));
                Actions.Children.Add(Act("New person", () => { var name = Prompt("Name of the new person (you can leave it empty)", "", true); if (name == null) return; string? nm = name.Length == 0 ? null : name; DoUndoable(() => Groups.SplitUndoable(sel, null, nm).Undo, PeopleActions.NewPerson(n, nm), PeopleActions.Busy(PeopleAction.NewPerson, n, null)); }));
                var sug = _suggest.ToDictionary(x => (x.Face.Path, x.Face.Index));
                var yes = sel.Where(f => sug.ContainsKey((f.Path, f.Index))).ToList();
                if (yes.Count > 0) Actions.Children.Add(Act($"Yes, as suggested ({yes.Count})", () => DoUndoable(() => Groups.AssignEach(yes.Select(f => (f, sug[(f.Path, f.Index)].PersonId)).ToList()), PeopleActions.Accepted(yes.Count), PeopleActions.Busy(PeopleAction.AcceptSuggestions, yes.Count, null))));
                Actions.Children.Add(Act("Not a face", () => NotAFace(sel), tip: "A poster, a reflection or a false detection: hide it everywhere. You can undo right after, or bring it back later."));
                break;
            default:
                Actions.Children.Add(Act("Keep", () => { var keep = sel.Where(f => f.PersonId != null).Select(f => (f, f.PersonId!.Value)).ToList(); DoUndoable(() => Groups.AssignEach(keep), PeopleActions.Kept(keep.Count), PeopleActions.Busy(PeopleAction.Confirm, keep.Count, null)); }, primary: true));
                Actions.Children.Add(Act("Not this person", () => RemoveFromTheirPeople(sel), tip: "Take the selected faces out of the person they are in. They will not rejoin; you can undo right after.", key: "Delete"));
                break;
        }
        Actions.Children.Add(Act("Show in Explorer", () => ShellActions.RevealInExplorer(sel[0].Path)));
    }

    private int _focusIndex = -1;
    /// <summary>Remembers where the keyboard was in the face list, so after a correction it lands on the tile that took the place of the removed one instead of jumping to the first.</summary>
    private void NoteFocus() { _focusIndex = FaceList.SelectedItems.Count == 0 ? -1 : FaceList.SelectedItems.Cast<FaceVm>().Min(v => FaceList.Items.IndexOf(v)); }

    /// <summary>Asks first only for what is hard to take back: many faces at once, or a whole person. Small corrections just happen and can be undone.</summary>
    private bool OkToGo(PeopleAction a, int n, int groupSize, string? person) =>
        !PeopleActions.NeedsConfirmation(a, n, groupSize) || Dialogs.Confirm(PeopleActions.ConfirmTitle(a, n), PeopleActions.ConfirmBody(a, n, person, groupSize), PeopleActions.ConfirmYes(a, n));

    private void RemoveSelected(List<FaceItem> sel)
    {
        int n = sel.Count; var roots = Roots.ToList(); var pid = _personId; var name = _person?.Name;
        if (!OkToGo(PeopleAction.NotThisPerson, n, _faces.Count, name)) return;
        NoteFocus(); DoUndoable(() => Groups.RemoveMany(roots, sel, pid), PeopleActions.Removed(n, name), PeopleActions.Busy(PeopleAction.NotThisPerson, n, null));
    }

    private void RemoveFromTheirPeople(List<FaceItem> sel)
    {
        int n = sel.Count; var roots = Roots.ToList();
        if (!OkToGo(PeopleAction.NotThisPerson, n, 0, null)) return;
        NoteFocus(); DoUndoable(() => Groups.RemoveFromTheirPeople(roots, sel), PeopleActions.RemovedFromTheirs(n), PeopleActions.Busy(PeopleAction.NotThisPerson, n, null));
    }

    private void NotAFace(List<FaceItem> sel)
    {
        int n = sel.Count; var name = _person?.Name;
        if (!OkToGo(PeopleAction.NotAFace, n, _mode == Mode.Person ? _faces.Count : 0, name)) return;
        NoteFocus(); DoUndoable(() => Groups.ExcludeMany(sel), PeopleActions.Excluded(n), PeopleActions.Busy(PeopleAction.NotAFace, n, null));
    }

    private void LockUi(string busyText)
    {
        _busy = true; ActionBar.IsEnabled = false; UndoBar.IsEnabled = false; PeopleList.IsEnabled = FaceList.IsEnabled = false; PeopleList.Opacity = FaceList.Opacity = 0.55; BeginBusy(busyText, 300);
    }
    private void UnlockUi() { _busy = false; ActionBar.IsEnabled = true; UndoBar.IsEnabled = true; PeopleList.IsEnabled = FaceList.IsEnabled = true; PeopleList.Opacity = FaceList.Opacity = 1; }

    /// <summary>
    /// Runs a face correction off the UI thread as ONE transaction (all of it or nothing), then shows what was done with Undo. A failure is shown, not swallowed, and nothing was changed.
    /// A grouping in progress is waited for (it never races the correction). Input is locked meanwhile; the busy line (with what is being done, to whom) appears only if it takes over 300 ms.
    /// </summary>
    private async void DoUndoable(Func<PeopleService.PeopleUndo> work, string result, string busyText, bool toGallery = false)
    {
        if (_busy) return; LockUi(busyText);
        PeopleService.PeopleUndo? token = null;
        try { token = await Task.Run(work); }
        catch (Exception ex) { Svc.Log.Error("People correction failed", ex); Dialogs.Warn("That change could not be saved", ex.Message + "\n\nNothing was changed."); }
        finally { UnlockUi(); }
        if (token != null) { ShowUndo(result, token); if (toGallery) _mode = Mode.Gallery; }
        _focusPending = true; Refresh();
    }

    /// <summary>
    /// "Read faces again (keeps names)": drops only the unreadable face templates (off the UI thread, under the grouping lock), then starts the face analysis so those photos are read again. Nothing the user decided is touched.
    /// </summary>
    private async void RereadFaces()
    {
        if (_busy) return;
        if (PhotoIndexJob.IsRunning) { Dialogs.Info("Analysis is running", "Wait for the analysis to finish (or stop it), then read the faces again."); return; }
        var roots = Roots.ToList(); LockUi("Dropping the face data that cannot be read...");
        int n = 0; bool ok = false;
        try { n = await Task.Run(() => Groups.DiscardUnreadableTemplates(roots)); ok = true; }
        catch (Exception ex) { Svc.Log.Error("Dropping unreadable face data failed", ex); Dialogs.Warn("The face data could not be dropped", ex.Message + "\n\nNothing was changed."); }
        finally { UnlockUi(); }
        if (ok) { ClearUndo(); _flash(PeopleActions.RereadDone(n)); if (n > 0) _analyse(); }
        _focusPending = true; Refresh();
    }

    /// <summary>Runs a change that cannot be undone from the bar (renaming, merging, hiding) off the UI thread, then refreshes. Input is locked meanwhile.</summary>
    private async void Do(Action work, string message, bool toGallery = false, Action? onOk = null)
    {
        if (_busy) return; LockUi("Saving your change...");
        bool ok = false;
        try { await Task.Run(work); ok = true; _flash(message); }
        catch (Exception ex) { Svc.Log.Error("People correction failed", ex); Dialogs.Warn("That change could not be saved", ex.Message + "\n\nNothing was changed."); }
        finally { UnlockUi(); }
        if (ok) { ClearUndo(); if (toGallery) _mode = Mode.Gallery; onOk?.Invoke(); }
        _focusPending = true; Refresh();
    }
    private bool _busy;

    // ---------------- navigation ----------------
    private void GoBack() { if (_mode == Mode.Gallery) return; if (_mode == Mode.Person) _lastPersonId = _personId; _mode = Mode.Gallery; _personId = 0; _focusPending = true; Refresh(); }
    private void Back_Click(object s, RoutedEventArgs e) => GoBack();
    private void OpenPerson(PersonItem p) { _lastPersonId = p.Id; _mode = Mode.Person; _personId = p.Id; _shown = 0; _shownFor = null; _focusPending = true; Refresh(); }
    private void ReviewChip_Click(object s, RoutedEventArgs e) { _mode = Mode.Review; _shown = 0; _shownFor = null; _focusPending = true; Refresh(); }
    private void UnsortedChip_Click(object s, RoutedEventArgs e) { _mode = Mode.Unsorted; _shown = 0; _shownFor = null; _focusPending = true; Refresh(); }
    private void Hidden_Click(object s, RoutedEventArgs e) => Refresh();
    /// <summary>Typing in the search box redraws the people once the typing pauses (150 ms), not once per key.</summary>
    private void Search_Changed(object s, TextChangedEventArgs e) { if (!_updating && IsLoaded && _mode == Mode.Gallery) { _searchTimer.Stop(); _searchTimer.Start(); } }

    /// <summary>Puts the keyboard on the list that is showing: the last opened person after "back", otherwise the first tile.</summary>
    private void FocusContent()
    {
        var lb = _mode == Mode.Gallery ? PeopleList : FaceList; if (lb.Visibility != Visibility.Visible || lb.Items.Count == 0) { if (BackBtn.IsVisible) BackBtn.Focus(); return; }
        lb.UpdateLayout();
        object? target = _mode == Mode.Gallery && _lastPersonId != 0 ? lb.Items.Cast<PersonVm>().FirstOrDefault(v => v.P.Id == _lastPersonId) : null;
        if (target == null && _mode != Mode.Gallery && _focusIndex >= 0) target = lb.Items[Math.Min(_focusIndex, lb.Items.Count - 1)];
        _focusIndex = -1;
        target ??= lb.Items[0];
        lb.ScrollIntoView(target); lb.UpdateLayout();
        if (lb.ItemContainerGenerator.ContainerFromItem(target) is ListBoxItem c) { if (_mode == Mode.Gallery) lb.SelectedItem = target; c.Focus(); }
    }

    private void Panel_PreviewKeyDown(object s, KeyEventArgs e)
    {
        bool inText = Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase;
        bool ctrl = Keyboard.Modifiers == ModifierKeys.Control;
        if (e.Key == Key.F && ctrl && _mode == Mode.Gallery && SearchBox.IsVisible) { SearchBox.Focus(); SearchBox.SelectAll(); e.Handled = true; return; }
        if (e.Key == Key.Z && ctrl && PeopleActions.UndoKeyMayAct(inText, _undo.Active, _busy)) { UndoNow(); e.Handled = true; return; }
        if (_mode == Mode.Gallery || _busy) return;
        if (e.Key == Key.Escape && !inText)
        {
            if (FaceList.SelectedItems.Count > 0) FaceList.UnselectAll(); else GoBack();
            e.Handled = true;
        }
        else if ((e.Key == Key.Back && !inText && Keyboard.Modifiers == ModifierKeys.None) || (e.Key == Key.Left && Keyboard.Modifiers == ModifierKeys.Alt)) { GoBack(); e.Handled = true; }
        else if (e.Key == Key.Delete)
        {
            // Delete = "Not this person", but only while the keyboard is on the faces (not in a text box or on a button), with faces selected, not repeating, and where faces belong to a person.
            // Big selections ask first; every other use just happens and can be undone (Ctrl+Z).
            if (!PeopleActions.DeleteMayAct(inText, FacesHaveFocus(), FaceList.SelectedItems.Count, _busy, e.IsRepeat, _mode is Mode.Person or Mode.Review, Keyboard.Modifiers == ModifierKeys.None)) return;
            var sel = Selected().ToList();
            if (_mode == Mode.Person) RemoveSelected(sel); else RemoveFromTheirPeople(sel);
            e.Handled = true;
        }
    }

    /// <summary>True when the keyboard (or, when this window is not the active one, its logical focus) is on the face list or one of its tiles.</summary>
    private bool FacesHaveFocus()
    {
        if (FaceList.IsKeyboardFocusWithin) return true;
        if (Window.GetWindow(this) is not { } win || FocusManager.GetFocusedElement(win) is not DependencyObject d) return false;
        for (DependencyObject? p = d; p != null; p = p is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(p) : LogicalTreeHelper.GetParent(p)) if (ReferenceEquals(p, FaceList)) return true;
        return false;
    }

    private static T? FocusedVm<T>(ListBox lb) where T : class => (Keyboard.FocusedElement as ListBoxItem)?.DataContext as T ?? lb.SelectedItem as T;
    private void PeopleList_DoubleClick(object s, MouseButtonEventArgs e) { if (PeopleList.SelectedItem is PersonVm v && e.OriginalSource is DependencyObject d && ItemsControl.ContainerFromElement(PeopleList, d) != null) OpenPerson(v.P); }
    private void PeopleList_KeyDown(object s, KeyEventArgs e) { if (e.Key is Key.Enter or Key.Return && FocusedVm<PersonVm>(PeopleList) is { } v) { OpenPerson(v.P); e.Handled = true; } }
    private void FaceList_SelectionChanged(object s, SelectionChangedEventArgs e) => UpdateActions();
    private void FaceList_DoubleClick(object s, MouseButtonEventArgs e) { if (FaceList.SelectedItem is FaceVm v && e.OriginalSource is DependencyObject d && ItemsControl.ContainerFromElement(FaceList, d) != null) OpenPhoto(v.F.Path); }
    private void FaceList_KeyDown(object s, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Return && FocusedVm<FaceVm>(FaceList) is { } v) { OpenPhoto(v.F.Path); e.Handled = true; }
        else if (e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.Control) { FaceList.SelectAll(); e.Handled = true; }
    }
    private void SelectAll_Click(object s, RoutedEventArgs e) { FaceList.SelectAll(); FaceList.Focus(); }
    private void ClearSel_Click(object s, RoutedEventArgs e) { FaceList.UnselectAll(); }

    private void OpenPhoto(string path)
    {
        try { new FaceViewWindow(path, Svc.Photos.FacesOf(path), Svc.Photos.ObjectsOf(path)) { Owner = Window.GetWindow(this) }.ShowDialog(); }
        catch (Exception ex) { Svc.Log.Error("Photo view failed", ex); Dialogs.Warn("Could not show this photo", ex.Message); }
    }

    /// <summary>QA aid for screenshots only: DUPSCOUT_PEOPLE_SELECT=n selects the first n faces.</summary>
    private void QaSelect()
    {
        if (_mode == Mode.Person && Environment.GetEnvironmentVariable("DUPSCOUT_PEOPLE_PICK") == "move" && _faces.Count >= 3)
            Dispatcher.BeginInvoke(() => { foreach (var v in FaceList.Items.Cast<FaceVm>().Take(3)) FaceList.SelectedItems.Add(v); MoveTo(Selected().ToList()); }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        if (_mode == Mode.Person && Environment.GetEnvironmentVariable("DUPSCOUT_PEOPLE_PICK") == "1") Dispatcher.BeginInvoke(() => PickPerson("Merge with which person?", _personId, t => PeopleActions.PickButton(PeopleAction.Merge, 0, Label(t), t != null), PeopleActions.PickHint(PeopleAction.Merge, 0, null)), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        QaGalleryScript();
        QaFlowScript();
        if (_mode == Mode.Gallery || !int.TryParse(Environment.GetEnvironmentVariable("DUPSCOUT_PEOPLE_SELECT"), out var n) || n <= 0) return;
        Dispatcher.BeginInvoke(() => { foreach (var v in FaceList.Items.Cast<FaceVm>().Take(n)) FaceList.SelectedItems.Add(v); }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    // ---------------- tiles load their picture when they appear ----------------
    private async void Tile_Loaded(object s, RoutedEventArgs e)
    {
        if (s is not FrameworkElement fe) return;
        var dc = fe.DataContext;
        FaceItem? face = dc switch { PersonVm p => p.Cover, FaceVm f => f.F, _ => null }; if (face == null) return;
        if (FaceCrops.TryGet(face, out var hit)) { Put(dc, hit); return; }
        try { Put(dc, await FaceCrops.LoadAsync(face)); } catch { }
    }
    private static void Put(object? dc, ImageSource? img) { if (dc is PersonVm p) p.Crop = img; else if (dc is FaceVm f) f.Crop = img; }

    // ---------------- naming, merging, moving ----------------
    private void SaveName_Click(object s, RoutedEventArgs e) => SaveName();
    private void NameBox_KeyDown(object s, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { SaveName(); e.Handled = true; }
        else if (e.Key == Key.Escape) { NameBox.Text = _person?.Name ?? ""; FocusContent(); e.Handled = true; }
    }
    private void SaveName()
    {
        var name = NameBox.Text.Trim();
        if (name.Length == 0 && _person?.Name == null) return;
        var roots = Roots.ToList(); var pid = _personId; Do(() => Groups.Rename(roots, pid, name.Length == 0 ? null : name), name.Length == 0 ? "Name removed." : $"Saved \"{name}\". Faces you looked at are now confirmed for this person.");
    }

    /// <summary>How a person is named in a button or a result line: the name, or (people without one) a description that tells two unnamed people apart.</summary>
    private static string? Label(PersonItem? p) => p == null ? null : !string.IsNullOrWhiteSpace(p.Name) ? p.Name : $"the unnamed person with {PeopleCaptions.Photos(p.Photos)}";

    private void MergeWith()
    {
        var thisName = _person?.Name;
        var other = PickPerson("Merge with which person?", _personId, t => PeopleActions.PickButton(PeopleAction.Merge, 0, Label(t), t != null), PeopleActions.PickHint(PeopleAction.Merge, 0, null)); if (other == null) return;
        if (!Dialogs.Confirm("Merge these two people?", $"All faces of {PeopleCaptions.DisplayName(thisName)} will join \"{other.Name ?? "the unnamed person"}\" and stay together. This cannot be undone from here (you can split them again later).")) return;
        var from = _personId; Do(() => Groups.Merge(other.Id, from), "People merged.", onOk: () => _personId = other.Id);       // the page follows the merge only once it has happened
    }

    private void MoveTo(List<FaceItem> sel)
    {
        int n = sel.Count; var roots = Roots.ToList(); var from = _personId; var fromName = _person?.Name;
        var target = PickPerson($"Move {PeopleCaptions.Faces(n)} to which person?", from, t => PeopleActions.PickButton(PeopleAction.MoveTo, n, Label(t), t != null), PeopleActions.PickHint(PeopleAction.MoveTo, n, fromName)); if (target == null) return;
        NoteFocus(); DoUndoable(() => Groups.MoveMany(roots, sel, from, target.Id), PeopleActions.Moved(n, Label(target)), PeopleActions.Busy(PeopleAction.MoveTo, n, Label(target)));
    }

    private void AssignTo(List<FaceItem> sel)
    {
        int n = sel.Count;
        var target = PickPerson($"Assign {PeopleCaptions.Faces(n)} to which person?", 0, t => PeopleActions.PickButton(PeopleAction.AssignTo, n, Label(t), t != null), PeopleActions.PickHint(PeopleAction.AssignTo, n, null)); if (target == null) return;
        NoteFocus(); DoUndoable(() => Groups.AssignMany(sel, target.Id), PeopleActions.Assigned(n, Label(target)), PeopleActions.Busy(PeopleAction.AssignTo, n, Label(target)));
    }

    /// <summary>
    /// Choose a person: every row shows the person's face (people without a name look alike in a text list), type to filter, Enter or double-click chooses, Esc cancels. The button names the person it will act on
    /// ("Move 3 faces to Anna"), so what the button says is what happens. Nothing heavy runs on the UI thread: the list the page already holds is shown at once, the stored state is read again in the background
    /// (choosing stays off until that is done), and every keystroke is filtered in the background after a short pause; an answer to an older request is dropped, never shown.
    /// </summary>
    internal PersonItem? PickPerson(string title, long exclude, Func<PersonItem?, string> okText, string? hint = null)
    {
        var sinceCall = System.Diagnostics.Stopwatch.StartNew();
        var roots = Roots.ToList();
        var all = _people.Where(p => p.Id != exclude && !p.Hidden).ToList();
        bool verified = false, pending = true; PersonItem? result = null; string loadNote = "";
        var loadReq = new LatestRequest(); var filterReq = new LatestRequest();
        var w = new Window { Title = title, Width = 460, Height = 560, MinWidth = 380, MinHeight = 440, WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = Window.GetWindow(this), ShowInTaskbar = false, ResizeMode = ResizeMode.CanResize };
        w.SetResourceReference(Window.BackgroundProperty, "SolidBackgroundFillColorBaseBrush");
        var search = new Controls.SearchBox { MinHeight = 34, Placeholder = "Search by name", Margin = new Thickness(0, 8, 0, 6) }; AutomationProperties.SetName(search, "Search people by name");
        var list = new ListBox { BorderThickness = new Thickness(0), Background = Brushes.Transparent, ItemTemplate = (DataTemplate)FindResource("PickRowTpl"), ItemContainerStyle = (Style)FindResource("PickRowItem") };
        AutomationProperties.SetName(list, "People. Enter chooses the selected person.");
        var status = new TextBlock { Text = "Loading people...", Margin = new Thickness(2, 0, 0, 6), TextWrapping = TextWrapping.Wrap }; status.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush"); AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var okLabel = new TextBlock { Text = okText(null), TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center };
        var ok = new Button { Content = okLabel, IsDefault = true, IsEnabled = false, Style = (Style)FindResource("PrimaryButton"), MinWidth = 100, Margin = new Thickness(0, 0, 8, 0), HorizontalContentAlignment = HorizontalAlignment.Center };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Style = (Style)FindResource("SecondaryButton"), MinWidth = 90 };
        void UpdateOk() { var sel = (list.SelectedItem as PersonVm)?.P; var t = okText(sel); okLabel.Text = t; ok.ToolTip = t; AutomationProperties.SetName(ok, t); ok.IsEnabled = verified && !pending && sel != null; }
        list.SelectionChanged += (_, _) => UpdateOk();

        // filtering: debounced, computed off the UI thread, newest request wins, the person that was selected stays selected
        async Task Refill()
        {
            var (id, ct) = filterReq.Begin(); var q = search.Text; var src = all; var prev = (list.SelectedItem as PersonVm)?.P.Id;
            List<PersonVm> items;
            try { items = await Task.Run(() => PersonFilter.Apply(src, q).Select(p => new PersonVm(p)).ToList(), ct); }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { Svc.Log.Error("Person picker could not filter", ex); status.Text = "The list could not be filtered: " + ex.Message; return; }
            if (!filterReq.IsCurrent(id)) return;
            list.ItemsSource = items;
            var keep = items.FirstOrDefault(v => v.P.Id == prev) ?? items.FirstOrDefault();
            if (keep != null) { list.SelectedItem = keep; list.ScrollIntoView(keep); }
            status.Text = loadNote.Length > 0 ? loadNote : verified || all.Count > 0 ? PeopleActions.PickCount(items.Count, src.Count, q) : "Loading people...";
            pending = false; UpdateOk();
        }
        var debounce = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        debounce.Tick += (_, _) => { debounce.Stop(); _ = Refill(); };
        search.TextChanged += (_, _) => { pending = true; UpdateOk(); debounce.Stop(); debounce.Start(); };

        // the stored state, read again off the UI thread (the page's copy could be a moment old)
        async Task LoadFresh()
        {
            var (id, ct) = loadReq.Begin(); List<PersonItem> fresh;
            try { fresh = await Task.Run(() => Groups.People(roots, false).Where(p => p.Id != exclude).ToList(), ct); }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { Svc.Log.Error("Person picker could not load the people", ex); loadNote = "The people could not be loaded: " + ex.Message + " Close this window and try again."; status.Text = loadNote; return; }
            if (!loadReq.IsCurrent(id)) return;
            bool same = fresh.Count == all.Count && fresh.SequenceEqual(all);            // nothing changed since the page loaded (the usual case): the list on screen is already right, do not rebuild it
            all = fresh; verified = true;
            if (same && !pending) { status.Text = PeopleActions.PickCount(list.Items.Count, all.Count, search.Text); UpdateOk(); } else await Refill();
        }

        PersonItem? Chosen() => verified && !pending && list.SelectedItem is PersonVm v ? v.P : null;
        void Choose() { if (Chosen() is { } p) { result = p; w.DialogResult = true; } }
        ok.Click += (_, _) => Choose();
        list.MouseDoubleClick += (_, e) => { if (e.OriginalSource is DependencyObject d && ItemsControl.ContainerFromElement(list, d) != null) Choose(); };
        search.PreviewKeyDown += (_, e) => { if (e.Key == Key.Down && list.Items.Count > 0) { list.Focus(); (list.ItemContainerGenerator.ContainerFromIndex(Math.Max(0, list.SelectedIndex)) as ListBoxItem)?.Focus(); e.Handled = true; } };
        var row = new DockPanel { Margin = new Thickness(0, 12, 0, 0), LastChildFill = true }; DockPanel.SetDock(cancel, Dock.Right); row.Children.Add(cancel); row.Children.Add(ok);      // the button that names the person takes the width it needs; a long name wraps to a second line
        var head = new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap }; head.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
        var sub = new TextBlock { Text = hint ?? "", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0), Visibility = string.IsNullOrEmpty(hint) ? Visibility.Collapsed : Visibility.Visible }; sub.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        var grid = new Grid { Margin = new Thickness(22, 18, 22, 16) };
        for (int i = 0; i < 6; i++) grid.RowDefinitions.Add(new RowDefinition { Height = i == 4 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        Grid.SetRow(sub, 1); Grid.SetRow(search, 2); Grid.SetRow(status, 3); Grid.SetRow(list, 4); Grid.SetRow(row, 5);
        grid.Children.Add(head); grid.Children.Add(sub); grid.Children.Add(search); grid.Children.Add(status); grid.Children.Add(list); grid.Children.Add(row); w.Content = grid;
        w.Loaded += (_, _) => { search.Focus(); _ = Refill(); _ = LoadFresh(); };
        w.Closed += (_, _) => { debounce.Stop(); loadReq.Dispose(); filterReq.Dispose(); };
        QaPickerScript(w, search, sinceCall, () => $"{all.Count} people, verified={verified}");
        w.ShowDialog(); return result;
    }

    private string? Prompt(string title, string initial, bool allowEmpty = false)
    {
        var w = new Window { Title = title, Width = 420, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = Window.GetWindow(this), ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false };
        w.SetResourceReference(Window.BackgroundProperty, "SolidBackgroundFillColorBaseBrush");
        var box = new TextBox { Text = initial, MinHeight = 34, FontSize = 14, Margin = new Thickness(0, 10, 0, 16) }; AutomationProperties.SetName(box, title);
        var ok = new Button { Content = "OK", IsDefault = true, Style = (Style)FindResource("PrimaryButton"), MinWidth = 90, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Style = (Style)FindResource("SecondaryButton"), MinWidth = 90 };
        ok.Click += (_, _) => w.DialogResult = true;
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right }; row.Children.Add(ok); row.Children.Add(cancel);
        var head = new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap }; head.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
        var panel = new StackPanel { Margin = new Thickness(22, 20, 22, 18) }; panel.Children.Add(head); panel.Children.Add(box); panel.Children.Add(row); w.Content = panel;
        w.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        return w.ShowDialog() == true && (allowEmpty || box.Text.Trim().Length > 0) ? box.Text.Trim() : null;
    }
}
