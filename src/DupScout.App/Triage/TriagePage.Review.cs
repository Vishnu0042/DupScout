using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using DupScout.App.Services;
using DupScout.Core.Models;
using DupScout.Core.Triage;

namespace DupScout.App.Triage;

/// <summary>The review screen: one file, its preview, and one key or button per destination.</summary>
public partial class TriagePage
{
    private sealed record QueueRow(string Text, TriageItem Item) { public override string ToString() => Text; }
    private static readonly int[] FilterCategories = { -1, (int)FileCategory.Image, (int)FileCategory.Video, (int)FileCategory.Audio, (int)FileCategory.Document, (int)FileCategory.Archive, (int)FileCategory.Other };

    private const string StillLoading = "Still loading the preview...";
    private TriageSession? _session;
    private TriageItem? _current;
    private ItemState _currentWas = ItemState.Pending;     // reviewing skipped / attention files advances within those
    private PreviewView? _view;
    private CancellationTokenSource? _previewCts;
    private (long Id, long Size, DateTime Modified, Task<ImagePreview.Decoded?> Task)? _preload;
    private TriageItem? _undoAt;                           // what was on screen when Undo was pressed
    private bool _armed, _tabbed, _paused, _full, _ending, _refreshQueued, _syncingQueue, _settingFilter;

    public event Action<bool>? FullScreenChanged;
    public bool IsFullScreen => _full;

    private void View(FrameworkElement view)
    {
        foreach (var v in new FrameworkElement[] { SetupView, ReviewView, DoneView }) v.Visibility = v == view ? Visibility.Visible : Visibility.Collapsed;
        if (view != ReviewView && _full) SetFullScreen(false);
    }

    private bool Reviewing => _session != null && !_ending && ReviewView.Visibility == Visibility.Visible;

    private void Post(TriageSession session, Action action) => Dispatcher.BeginInvoke(new Action(() => { if (session == _session) action(); }));

    // ---------------- open / close ----------------
    private async Task OpenSessionAsync(long id)
    {
        var database = AppState.Services.Database.Path;
        var session = await Task.Run(() => new TriageSession(Store, () => AppState.Services.Quarantine, id, AppState.Services.Log, database));
        session.ItemChanged += i => Post(session, () => { if (i == _current && i.State == ItemState.Missing) Message($"{i.Name} is no longer there."); RequestRefresh(); });
        session.Notice += n => Post(session, () => Message(n));
        session.Restored += i => Post(session, () => OnRestored(i));
        session.UndoNeedsAnswer += b => Post(session, () => OnUndoBlocked(b));
        _session = session;
        _current = null; _paused = false;
        PauseOverlay.Visibility = Visibility.Collapsed;
        SessionTitle.Text = session.Name;
        SessionSource.Text = session.Source; SessionSource.ToolTip = session.Source;
        _settingFilter = true; FilterBox.SelectedIndex = Math.Max(0, Array.IndexOf(FilterCategories, session.Filter)); _settingFilter = false;
        BuildDestinationButtons();
        FileName.Text = ""; FileInfoText.Text = ""; CountsText.Text = "";
        PreviewHost.Child = Centered("Reading the folder...");
        View(ReviewView);
        try { await session.Ready; }
        catch { await CloseSessionAsync(); throw; }
        if (_session != session) return;
        var cursor = session.Items.FirstOrDefault(i => i.Id == session.CursorItem && i.State == ItemState.Pending && Matches(i));
        RequestRefresh();
        Show(cursor ?? NextPending(null));
        if (session.NotListed.Length > 0) Message("Not in the queue: " + session.NotListed + ".");
    }

    /// <summary>Lets queued moves finish, then returns to the set-up screen. The session stays in the list and can be resumed.</summary>
    private async Task CloseSessionAsync()
    {
        var session = _session;
        if (session == null || _ending) return;
        _ending = true;
        try
        {
            ReleasePreview();
            if (session.Pending > 0) { Message("Finishing the moves..."); DoneText.Text = "Finishing the moves..."; await session.DrainAsync(); }
            session.Finished = session.Counts is { Remaining: 0, Attention: 0 };
            _session = null; _current = null; _preload = null;
            await Task.Run(session.Dispose);
        }
        finally
        {
            _ending = false;
            LeaveEditing();
            _config = Store.LoadConfig();
            BuildSetup();
            View(SetupView);
            RefreshSessions();
        }
    }

    public bool HasPendingMoves => _session?.Pending > 0;

    /// <summary>The window is closing and nothing is going to stop it any more.</summary>
    public void CloseForExit()
    {
        var session = _session;
        if (session == null) return;
        ReleasePreview();
        _session = null;
        session.Close(cancel: true);
    }

    // ---------------- queue ----------------
    private bool Matches(TriageItem i) => _session!.Filter < 0 || (int)i.Category == _session.Filter;
    private static bool Reviewable(TriageItem i) => i.State is ItemState.Pending or ItemState.Skipped or ItemState.Attention;

    private TriageItem? NextInState(TriageItem? after, ItemState state)
    {
        var all = _session!.Items;
        int start = after == null ? 0 : ((System.Collections.Generic.IList<TriageItem>)all).IndexOf(after) + 1;
        for (int n = 0; n < all.Count; n++)
        {
            var i = all[(start + n) % all.Count];
            if (i != after && i.State == state && Matches(i)) return i;
        }
        return null;
    }
    private TriageItem? NextPending(TriageItem? after) => NextInState(after, ItemState.Pending);

    private void Advance(TriageItem from, ItemState was)
    {
        TriageItem? next = null;
        if (was is ItemState.Skipped or ItemState.Attention)
        {
            var all = _session!.Items.ToList();
            next = all.Skip(all.IndexOf(from) + 1).FirstOrDefault(i => i.State == was && Matches(i));
        }
        Show(next ?? NextPending(from));
    }

    private void Step(int delta)
    {
        if (_session == null || _current == null) return;
        var list = _session.Items.Where(i => i == _current || Reviewable(i) && Matches(i)).ToList();
        int at = list.IndexOf(_current) + delta;
        if (at < 0 || at >= list.Count) { Message(delta < 0 ? "This is the first file." : "This is the last file."); return; }
        Show(list[at]);
    }

    // ---------------- showing a file ----------------
    private static TextBlock Centered(string text)
    {
        var t = new TextBlock { Text = text, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        t.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        return t;
    }

    private void Show(TriageItem? item)
    {
        if (_session == null || _ending) return;           // "Finishing the moves...": nothing new is opened
        ReleasePreview();
        _current = item;
        if (item == null) { ShowDone(); return; }
        _currentWas = item.State;
        View(ReviewView);
        _session.CursorItem = item.Id;
        FileName.Text = item.Name; FileName.ToolTip = item.Path;
        var folder = Path.GetDirectoryName(item.Relative);
        FileInfoText.Text = string.Join("  ·  ", new[]
        {
            Fmt.CategoryName(item.Category), Fmt.Bytes(item.Size), Fmt.Absolute(item.ModifiedUtc),
            string.IsNullOrEmpty(folder) ? "" : "in " + folder, item.State == ItemState.Skipped ? "skipped before" : "", item.Note ?? "",
        }.Where(s => s.Length > 0));
        UpdateInfo();
        RequestRefresh();
        var cts = _previewCts = new CancellationTokenSource();
        PreviewHost.Child = Centered("Loading...");
        // a key pressed before the new file can be seen must not sort it: armed only once its preview (or the reason there is none) is on screen
        _armed = false;
        if (!(Keyboard.FocusedElement is TextBox { IsReadOnly: false })) Focus();
        _tabbed = false;
        _ = LoadPreviewAsync(item, cts.Token);
    }

    private async Task LoadPreviewAsync(TriageItem item, CancellationToken ct)
    {
        try
        {
            var preload = _preload is { } p && p.Id == item.Id && p.Size == item.Size && p.Modified == item.ModifiedUtc ? p.Task : null;
            if (_session?.ReachedThroughLink(item) == true) { PreviewHost.Child = Centered("A folder on the way to this file is now a link to another place, so it is not shown."); _armed = true; return; }
            var view = await Previews.LoadAsync(item.Path, preload, ct);
            if (ct.IsCancellationRequested) { view.Release(); return; }
            _view = view;
            view.FactsChanged += () => { if (_view == view) UpdateInfo(); };
            PreviewHost.Child = view.Element;
            _armed = true;
            if (MessageText.Text == StillLoading) Message("");
            UpdateInfo();
            PreloadNext(item);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppState.Services.Log.Error("Could not show " + item.Path, ex);
            if (!ct.IsCancellationRequested) { PreviewHost.Child = Centered("This file cannot be previewed. It can still be sorted or skipped."); _armed = true; }
        }
    }

    /// <summary>Pictures are what people rush through: the next one is decoded while this one is looked at.</summary>
    private void PreloadNext(TriageItem current)
    {
        if (_session == null || NextPending(current) is not { } next || !Previews.IsImage(next.Path) || _session.ReachedThroughLink(next)) { _preload = null; return; }
        _preload = (next.Id, next.Size, next.ModifiedUtc, Task.Run(() => ImagePreview.Decode(next.Path)));
    }

    private void ReleasePreview()
    {
        _previewCts?.Cancel(); _previewCts = null;
        _view?.Release(); _view = null;
        PreviewHost.Child = null;
        _armed = false;
    }

    private void UpdateInfo()
    {
        if (InfoPanel.Visibility != Visibility.Visible) return;
        InfoList.Children.Clear();
        var item = _current;
        if (item == null) return;
        void Add(string label, string value)
        {
            if (value.Length == 0) return;
            var l = new TextBlock { Text = label, FontSize = 12 };
            l.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
            InfoList.Children.Add(l);
            InfoList.Children.Add(new TextBox { Text = value, IsReadOnly = true, BorderThickness = new Thickness(0), Background = System.Windows.Media.Brushes.Transparent, TextWrapping = TextWrapping.Wrap, Padding = new Thickness(0), Margin = new Thickness(0, 0, 0, 8), MinHeight = 0 });
            AutomationProperties.SetName((TextBox)InfoList.Children[^1], label);
        }
        Add("Name", item.Name);
        Add("Folder", Path.GetDirectoryName(item.Path) ?? "");
        Add("Type", Fmt.CategoryName(item.Category));
        Add("Extension", Path.GetExtension(item.Path));
        Add("Size", Fmt.Bytes(item.Size));
        try { var created = File.GetCreationTimeUtc(item.Path); if (created.Year > 1601) Add("Created", Fmt.Absolute(created)); } catch (Exception) { }
        Add("Modified", Fmt.Absolute(item.ModifiedUtc));
        if (_view != null) foreach (var (k, v) in _view.Facts) Add(k, v);
        Add("Note", item.Note ?? "");
    }

    // ---------------- actions ----------------
    private void Sort(string destinationId)
    {
        var session = _session; var item = _current;
        if (session == null || item == null || _paused || !Reviewing) return;
        if (!_armed) { Message(StillLoading); return; }       // said out loud: a key that silently does nothing looks broken
        var dest = session.Config.Destinations.FirstOrDefault(d => d.Id == destinationId && d.Enabled);
        if (dest == null) return;
        if (!session.CanSort(item)) { Message(item.Note ?? $"{item.Name} cannot be sorted."); return; }
        ConflictPolicy? policy = null;
        var existing = Path.Combine(dest.Folder, item.Name);
        if (session.Config.Conflict == ConflictPolicy.Ask && File.Exists(existing))
        {
            var (answer, always) = ConflictDialog.Ask(Window.GetWindow(this), item.Path, existing, dest.Name);
            if (answer == null || session != _session || item != _current) return;
            if (always) { var c = session.Config.Clone(); c.Conflict = answer.Value; session.UpdateConfig(c); }
            if (answer == ConflictPolicy.Skip) { SkipCurrent(); return; }
            policy = ConflictPolicy.Rename;
        }
        var was = _currentWas;
        ReleasePreview();          // lets go of the file (video and audio hold it open)
        if (!session.Sort(item.Id, dest.Id, policy)) { Show(item); return; }
        Message($"{item.Name} → {dest.Name}");
        Advance(item, was);
    }

    private void SkipCurrent()
    {
        var item = _current;
        if (_session == null || item == null || _paused || !Reviewing) return;
        var was = _currentWas;
        if (!_session.Skip(item.Id)) return;
        Message("Skipped " + item.Name);
        Advance(item, was);
    }

    private void Undo()
    {
        if (_session == null || _paused || _ending) return;
        _undoAt = _current;
        var item = _session.Undo();
        if (item == null) { Message("There is nothing to undo."); return; }
        if (item.State == ItemState.Pending) { Message($"Undone: {item.Name} was not moved."); ShowRestored(item); }
        else Message($"Moving {item.Name} back...");
    }

    private void OnRestored(TriageItem item)
    {
        RequestRefresh();
        // a long undo must not swap the file under someone who has moved on: their next key was meant for what they are looking at
        bool stillThere = _current == _undoAt;
        Message(stillThere ? $"Undone: {item.Name} is back." : $"Undone: {item.Name} is back in the queue.");
        if (stillThere && !_paused && !_editingSession) ShowRestored(item);
    }

    private void ShowRestored(TriageItem item)
    {
        if (!Matches(item)) FilterBox.SelectedIndex = 0;
        Show(item);
    }

    private void OnUndoBlocked(UndoBlocked blocked)
    {
        var session = _session!;
        Message(blocked.Message);
        switch (blocked.Reason)
        {
            case UndoBlock.NameTaken when Dialogs.Confirm("Undo", blocked.Message, "Restore under a new name"):
                if (session == _session) session.UndoAnyway(blocked.Move, allowRename: true, acceptEdited: false);
                break;
            case UndoBlock.Edited when Dialogs.Confirm("Undo", blocked.Message, "Move it back"):
                if (session == _session) session.UndoAnyway(blocked.Move, allowRename: false, acceptEdited: true);
                break;
            case UndoBlock.NameTaken or UndoBlock.Edited:
                break;
            default:
                Dialogs.Warn("Undo", blocked.Message);
                break;
        }
    }

    private void Message(string text) { MessageText.Text = text; MessageText.ToolTip = text; }

    // ---------------- counts, queue, done ----------------
    private void RequestRefresh()
    {
        if (_refreshQueued) return;
        _refreshQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _refreshQueued = false;
            if (_session == null) return;
            var c = _session.Counts;
            Progress.Value = c.Total == 0 ? 0 : (double)c.Reviewed / c.Total;
            CountsText.Text = $"{c.Reviewed} of {c.Total} reviewed  ·  {c.Moved} moved  ·  {c.Skipped} skipped  ·  {c.Remaining} left" + (c.Missing > 0 ? $"  ·  {c.Missing} missing" : "");
            AttentionButton.Visibility = c.Attention > 0 ? Visibility.Visible : Visibility.Collapsed;
            AttentionButton.Content = c.Attention == 1 ? "1 file needs attention" : $"{c.Attention} files need attention";
            UpdateQueue();
            if (DoneView.Visibility == Visibility.Visible) UpdateDone();
        }));
    }

    private void UpdateQueue()
    {
        if (QueueList.Visibility != Visibility.Visible || _session == null) return;
        _syncingQueue = true;
        var rows = _session.Items.Where(i => i == _current || Reviewable(i) && Matches(i))
            .Select(i => new QueueRow((i.State == ItemState.Skipped ? "↷ " : i.State == ItemState.Attention ? "! " : "") + i.Name, i)).ToList();
        QueueList.ItemsSource = rows;
        var selected = rows.FirstOrDefault(r => r.Item == _current);
        QueueList.SelectedItem = selected;
        if (selected != null) QueueList.ScrollIntoView(selected);
        _syncingQueue = false;
    }

    private void ShowDone()
    {
        View(DoneView);
        UpdateDone();
        Focus();
        var session = _session;
        if (session != null && session.Pending > 0) _ = session.DrainAsync().ContinueWith(_ => Post(session, RequestRefresh), TaskScheduler.Default);
    }

    private void UpdateDone()
    {
        if (_session == null) return;
        var c = _session.Counts;
        DoneTitle.Text = c.Total == 0 ? "No files here" : _session.Filter >= 0 ? "All files of this type reviewed" : "All files reviewed";
        DoneText.Text = c.Total == 0 ? "The folder has no files to sort." :
            $"{c.Moved} moved, {c.Skipped} skipped, {c.Attention} need attention, {c.Missing} missing, {c.Remaining} left, of {c.Total}."
            + (_session.Pending > 0 ? " Finishing the last moves..." : "")
            + (_session.NotListed.Length > 0 ? "\n\nStill in the folder and not offered here: " + _session.NotListed + "." : "");
        DoneList.Children.Clear();
        foreach (var g in _session.Items.Where(i => i.State is ItemState.Moved or ItemState.Queued).GroupBy(i => i.DestName ?? "").OrderBy(g => g.Key))
            DoneList.Children.Add(new TextBlock { Text = $"{g.Key}: {g.Count()}", Margin = new Thickness(0, 2, 0, 2) });
        if (DoneList.Children.Count == 0) DoneList.Children.Add(new TextBlock { Text = "Nothing was moved." });
        ReviewSkippedButton.Visibility = _session.Items.Any(i => i.State == ItemState.Skipped && Matches(i)) ? Visibility.Visible : Visibility.Collapsed;
        ReviewAttentionButton.Visibility = c.Attention > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---------------- keyboard and mouse ----------------
    /// <summary>Window-level key handling while this page is shown. True = the key was used.</summary>
    public bool HandleKey(KeyEventArgs e)
    {
        if (_session == null || SetupView.Visibility == Visibility.Visible) return false;
        if (_ending) return true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Tab) { _tabbed = true; return false; }
        var focused = Keyboard.FocusedElement;
        if (focused is TextBox { IsReadOnly: false } or ComboBoxItem or ComboBox { IsDropDownOpen: true }) return false;
        // someone who Tabbed to a control is operating that control
        if (_tabbed && focused is ButtonBase or Slider or ComboBox && key is Key.Space or Key.Enter or Key.Left or Key.Right) return false;
        if (key == Key.Escape) { if (_full) { SetFullScreen(false); return true; } return false; }
        var mods = Keyboard.Modifiers;
        var gesture = Bindings.Normalize(key.ToString(), mods.HasFlag(ModifierKeys.Control), mods.HasFlag(ModifierKeys.Shift), mods.HasFlag(ModifierKeys.Alt));
        return Run(gesture, e.IsRepeat);
    }

    public bool HandleMouse(MouseButton button) =>
        _session != null && !_ending && SetupView.Visibility != Visibility.Visible && button is MouseButton.Middle or MouseButton.XButton1 or MouseButton.XButton2
        && Run(button.ToString(), false);

    private bool Run(string gesture, bool repeat)
    {
        var (destination, command) = Bindings.Resolve(_session!.Config, gesture);
        if (destination == null && command == null) return false;
        // holding a key down must not sort a run of files
        if (repeat && command is not ("ZoomIn" or "ZoomOut" or "PageNext" or "PagePrevious")) return true;
        if (_paused) { if (command == "Pause") Resume_Click(this, new RoutedEventArgs()); return true; }
        if (destination != null) { Sort(destination.Id); return true; }
        switch (command)
        {
            case "Skip": if (_armed) SkipCurrent(); else if (Reviewing) Message(StillLoading); return true;
            case "Undo": Undo(); return true;
            case "Previous": if (Reviewing) Step(-1); return true;
            case "Next": if (Reviewing) Step(1); return true;
            case "Info": InfoButton.IsChecked = InfoButton.IsChecked != true; return true;
            case "FullScreen": if (Reviewing) SetFullScreen(!_full); return true;
            case "Pause": if (Reviewing) Pause_Click(this, new RoutedEventArgs()); return true;
            default: return Reviewing && _view?.Command(command!) == true;       // not used by this preview: let the control scroll as usual
        }
    }

    private void BuildDestinationButtons()
    {
        DestinationButtons.Children.Clear();
        var config = _session!.Config;
        foreach (var d in config.Destinations.Where(d => d.Enabled && d.ShowButton))
        {
            var keys = string.Join(" / ", new[] { d.Key, d.Mouse }.Where(k => k.Length > 0).Select(Bindings.Display));
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            panel.Children.Add(new Border { Width = 6, Height = 26, CornerRadius = new CornerRadius(3), Background = Brush(d.Color), Margin = new Thickness(0, 0, 8, 0) });
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock { Text = d.Name, FontWeight = FontWeights.SemiBold, MaxWidth = 180, TextTrimming = TextTrimming.CharacterEllipsis });
            if (keys.Length > 0) text.Children.Add(new TextBlock { Text = keys, FontSize = 11 });
            panel.Children.Add(text);
            var b = new Button { Content = panel, Style = (Style)Application.Current.FindResource("SecondaryButton"), MinHeight = 44, MinWidth = 104, Padding = new Thickness(10, 4, 12, 4), Margin = new Thickness(0, 0, 6, 6), ToolTip = "Move to " + d.Folder };
            AutomationProperties.SetName(b, $"Move to {d.Name}" + (keys.Length > 0 ? $" ({keys})" : ""));
            var id = d.Id;
            b.Click += (_, _) => Sort(id);
            DestinationButtons.Children.Add(b);
        }
        string Label(string text, string command) => Bindings.CommandGesture(config, command) is { Length: > 0 } g ? $"{text}  ({Bindings.Display(g)})" : text;
        SkipButton.Content = Label("Skip", "Skip");
        UndoButton.Content = Label("Undo", "Undo");
    }

    // ---------------- header buttons ----------------
    private void Previous_Click(object sender, RoutedEventArgs e) => Step(-1);
    private void Next_Click(object sender, RoutedEventArgs e) => Step(1);
    private void Skip_Click(object sender, RoutedEventArgs e) => SkipCurrent();
    private void Undo_Click(object sender, RoutedEventArgs e) => Undo();
    private void FullScreen_Click(object sender, RoutedEventArgs e) => SetFullScreen(!_full);

    public void SetFullScreen(bool on)
    {
        if (_full == on) return;
        _full = on;
        HeaderPanel.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        FullScreenChanged?.Invoke(on);
        if (on) { Message("Full screen: press Esc to leave."); Focus(); }
    }

    private void Filter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_settingFilter || _session == null || FilterBox.SelectedIndex < 0) return;
        _session.Filter = FilterCategories[FilterBox.SelectedIndex];
        _session.Save();
        RequestRefresh();
        if (_current == null || !Matches(_current)) Show(NextPending(null));
    }

    private void LayoutPanels()
    {
        // on a narrow window only one side panel at a time, so the preview keeps a usable width
        if (ActualWidth < 1000 && QueueList.Visibility == Visibility.Visible && InfoPanel.Visibility == Visibility.Visible)
        {
            QueueButton.IsChecked = false; QueueList.Visibility = Visibility.Collapsed;
        }
    }

    private void Queue_Click(object sender, RoutedEventArgs e)
    {
        QueueList.Visibility = QueueButton.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (QueueButton.IsChecked == true && ActualWidth < 1000) { InfoButton.IsChecked = false; InfoPanel.Visibility = Visibility.Collapsed; }
        UpdateQueue();
    }

    private void Info_Click(object sender, RoutedEventArgs e)
    {
        InfoPanel.Visibility = InfoButton.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        LayoutPanels();
        UpdateInfo();
    }

    private void Queue_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncingQueue && QueueList.SelectedItem is QueueRow row && row.Item != _current) Show(row.Item);
    }

    private void Pause_Click(object sender, RoutedEventArgs e)
    {
        if (_session == null) return;
        _paused = true;
        ReleasePreview();
        _session.Save();
        var c = _session.Counts;
        PauseText.Text = $"{c.Reviewed} of {c.Total} reviewed. You can also close DupScout and resume later.";
        PauseOverlay.Visibility = Visibility.Visible;
        ResumeButton.Focus();
    }

    private async void Resume_Click(object sender, RoutedEventArgs e)
    {
        var session = _session;
        if (session == null) return;
        _paused = false;
        PauseOverlay.Visibility = Visibility.Collapsed;
        try { await session.RefreshAsync(); }           // files may have changed while paused
        catch (Exception ex) { AppState.Services.Log.Error("Could not check the folder again", ex); Message("The folder could not be checked again: " + ex.Message); }
        if (session != _session || _paused) return;
        RequestRefresh();
        Show(_current is { } c && Reviewable(c) ? c : NextPending(_current));
    }

    private async void End_Click(object sender, RoutedEventArgs e)
    {
        try { await CloseSessionAsync(); }
        catch (Exception ex) { AppState.Services.Log.Error("Could not end the session", ex); Dialogs.Warn("End session", ex.Message); }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        var session = _session;
        if (session == null) return;
        try { await session.RefreshAsync(); }
        catch (Exception ex) { AppState.Services.Log.Error("Could not check the folder again", ex); Message("The folder could not be checked again: " + ex.Message); }
        if (session != _session) return;
        RequestRefresh();
        Show(NextPending(null));
    }

    private void ReviewSkipped_Click(object sender, RoutedEventArgs e) { if (_session != null) Show(NextInState(null, ItemState.Skipped)); }

    private void Attention_Click(object sender, RoutedEventArgs e)
    {
        if (_session == null || _paused) return;
        var next = NextInState(_current?.State == ItemState.Attention ? _current : null, ItemState.Attention);
        if (next == null) { FilterBox.SelectedIndex = 0; next = NextInState(null, ItemState.Attention); }
        if (next != null) Show(next);
    }

    // ---------------- leaving the page ----------------
    private void OnLoadedAgain(object sender, RoutedEventArgs e) { if (Reviewing && !_paused && _view == null && _current != null) Show(_current); }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        SetFullScreen(false);
        ReleasePreview();          // stops playback when another page is opened
        _session?.Save();
    }
}
