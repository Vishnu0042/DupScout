using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DupScout.App.Services;
using DupScout.App.Shell;
using DupScout.Core.Triage;
using Microsoft.Win32;

namespace DupScout.App.Triage;

/// <summary>Sort files: set-up (source, destinations, shortcuts, saved sessions). The review screen is in TriagePage.Review.cs.</summary>
public partial class TriagePage : UserControl, IPageLifecycle
{
    private static readonly string[] Palette = { "#3B82F6", "#16A34A", "#D97706", "#DC2626", "#7C3AED", "#0891B2", "#DB2777", "#65A30D" };
    private static TriageStore Store => AppState.Services.Triage;

    private TriageConfig _config = new();
    private bool _loading, _editingSession;

    public TriagePage()
    {
        InitializeComponent();
        _config = Store.LoadConfig();
        BuildSetup();
        AllowDrop = true;
        Drop += (_, e) => { if (e.Data.GetData(DataFormats.FileDrop) is string[] p) { e.Handled = true; DropFolder(p); } };
        Loaded += OnLoadedAgain;
        Unloaded += OnUnloaded;
        PreviewMouseDown += (_, _) => _tabbed = false;
        SizeChanged += (_, _) => LayoutPanels();
    }

    public void OnShown()
    {
        if (_session != null) return;
        RefreshSessions();
    }

    public void DropFolder(string[] paths)
    {
        if (_session != null && !_editingSession) { Message("End or pause the session before choosing another folder."); return; }
        var folder = paths.FirstOrDefault(Directory.Exists) ?? Path.GetDirectoryName(paths.FirstOrDefault() ?? "");
        if (!string.IsNullOrEmpty(folder) && !_editingSession) { SourceBox.Text = folder; Problems(null); }
    }

    /// <summary>--triage &lt;folder&gt;: start a session on it with the saved destinations.</summary>
    public async Task StartOn(string folder) { SourceBox.Text = folder; await StartAsync(); }

    // ---------------- setup ----------------
    private void BuildSetup()
    {
        _loading = true;
        RecursiveBox.IsChecked = _config.Recursive;
        ConflictBox.SelectedIndex = (int)_config.Conflict;
        BuildDestinations();
        BuildCommands();
        _loading = false;
        ShowConflicts();
    }

    private void Changed()
    {
        if (_loading) return;
        if (!_editingSession)
        {
            try { Store.SaveConfig(_config); }
            catch (Exception ex) { AppState.Services.Log.Error("Could not save the destinations", ex); Problems(new[] { "Could not save: " + ex.Message }); return; }
        }
        ShowConflicts();
    }

    private void ShowConflicts() => Problems(Bindings.Conflicts(_config));

    private void Problems(IReadOnlyCollection<string>? problems)
    {
        ProblemBar.Visibility = problems is { Count: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        ProblemText.Text = problems == null ? "" : string.Join(Environment.NewLine, problems);
    }

    private static Button SmallButton(string text, string name, Action click)
    {
        var b = new Button { Content = text, Style = (Style)Application.Current.FindResource("SecondaryButton"), Padding = new Thickness(8, 3, 8, 3), ToolTip = name };
        AutomationProperties.SetName(b, name);
        b.Click += (_, _) => click();
        return b;
    }

    private void BuildDestinations()
    {
        DestinationList.Children.Clear();
        if (_config.Destinations.Count == 0)
            DestinationList.Children.Add(new TextBlock { Text = "No destinations yet. Add the folders you want to sort into, for example Keep, Archive and Review later.", TextWrapping = TextWrapping.Wrap });
        foreach (var d in _config.Destinations) DestinationList.Children.Add(Row(d));
    }

    private FrameworkElement Row(TriageDestination d)
    {
        var who = () => d.Name.Length == 0 ? "destination" : d.Name;
        // every control of the row says whose it is, also after the name has been edited
        var relabel = new List<Action>();
        void Label(FrameworkElement e, Func<string> text)
        {
            void Apply() { AutomationProperties.SetName(e, text()); if (e is Button) e.ToolTip = text(); }
            relabel.Add(Apply); Apply();
        }
        var color = SmallButton("    ", "", () => { });
        Label(color, () => "Colour of " + who() + " (click to change)");
        color.Background = Brush(d.Color);
        color.Click += (_, _) => { d.Color = Palette[(Array.IndexOf(Palette, d.Color) + 1) % Palette.Length]; color.Background = Brush(d.Color); Changed(); };

        var name = new TextBox { Text = d.Name, Width = 170, Margin = new Thickness(6, 0, 6, 0), VerticalContentAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(name, "Destination name");
        name.TextChanged += (_, _) => { d.Name = name.Text; foreach (var apply in relabel) apply(); Changed(); };

        var key = CaptureButton(d.Key, () => "Shortcut for " + who(), g => { d.Key = g; Changed(); });
        relabel.Add((Action)key.Tag);

        var mouse = new ComboBox { Width = 160, Margin = new Thickness(6, 0, 6, 0) };
        Label(mouse, () => "Mouse button for " + who());
        mouse.Items.Add("No mouse button");
        foreach (var m in Bindings.MouseButtons) mouse.Items.Add(Bindings.Display(m));
        mouse.SelectedIndex = Array.IndexOf(Bindings.MouseButtons, d.Mouse) + 1;
        mouse.SelectionChanged += (_, _) => { d.Mouse = mouse.SelectedIndex <= 0 ? "" : Bindings.MouseButtons[mouse.SelectedIndex - 1]; Changed(); };

        var enabled = new CheckBox { Content = "On", IsChecked = d.Enabled, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0), MinWidth = 0 };
        RoutedEventHandler onEnabled = (_, _) => { d.Enabled = enabled.IsChecked == true; Changed(); };
        enabled.Checked += onEnabled; enabled.Unchecked += onEnabled;
        var button = new CheckBox { Content = "Button", IsChecked = d.ShowButton, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0), MinWidth = 0, ToolTip = "Show an on-screen button" };
        RoutedEventHandler onButton = (_, _) => { d.ShowButton = button.IsChecked == true; Changed(); };
        button.Checked += onButton; button.Unchecked += onButton;

        var remove = SmallButton("Remove", "", () => { _config.Destinations.Remove(d); BuildDestinations(); Changed(); });
        Label(remove, () => "Remove " + who() + " (the folder and its files stay)");
        var up = SmallButton("▲", "", () =>
        {
            int i = _config.Destinations.IndexOf(d);
            if (i > 0) { _config.Destinations.RemoveAt(i); _config.Destinations.Insert(i - 1, d); BuildDestinations(); Changed(); }
        });
        Label(up, () => "Move " + who() + " up");
        up.Margin = new Thickness(0, 0, 4, 0);

        var top = new WrapPanel();
        foreach (var e in new UIElement[] { color, name, key, mouse, enabled, button, up, remove }) top.Children.Add(e);

        var folder = new TextBox { Text = d.Folder, VerticalContentAlignment = VerticalAlignment.Center };
        Label(folder, () => "Folder for " + who());
        folder.TextChanged += (_, _) => { d.Folder = folder.Text.Trim(); Changed(); };
        var browse = SmallButton("Browse...", "", () => { if (PickFolder(d.Folder) is { } f) folder.Text = f; });
        Label(browse, () => "Choose the folder for " + who());
        browse.Margin = new Thickness(6, 0, 0, 0);
        var bottom = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
        DockPanel.SetDock(browse, Dock.Right);
        bottom.Children.Add(browse);
        bottom.Children.Add(folder);

        var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        panel.Children.Add(top);
        panel.Children.Add(bottom);
        return panel;
    }

    /// <summary>A button that records the next key pressed. Esc cancels, Delete or Backspace clears.</summary>
    private Button CaptureButton(string gesture, Func<string> name, Action<string> set)
    {
        var b = SmallButton("", "", () => { });      // named by Show() below
        b.MinWidth = 96;
        string current = gesture;
        bool capturing = false;
        void Show(string? text = null)
        {
            b.Content = text ?? (current.Length == 0 ? "Set key" : Bindings.Display(current));
            AutomationProperties.SetName(b, name() + ": " + (current.Length == 0 ? "not set" : Bindings.Display(current)));
            b.ToolTip = name() + ". Click, then press a key. Delete clears it.";
        }
        Show();
        b.Tag = (Action)(() => Show());             // for a caller whose name can change
        b.Click += (_, _) => { capturing = true; Show("Press a key..."); };
        b.LostKeyboardFocus += (_, _) => { capturing = false; Show(); };
        b.PreviewKeyDown += (_, e) =>
        {
            if (!capturing) return;
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin) { e.Handled = true; return; }
            if (key == Key.Tab) return;
            e.Handled = true;
            capturing = false;
            if (key == Key.Escape) { Show(); return; }
            var mods = Keyboard.Modifiers;
            var g = key is Key.Delete or Key.Back && mods == ModifierKeys.None ? ""
                : Bindings.Normalize(key.ToString(), mods.HasFlag(ModifierKeys.Control), mods.HasFlag(ModifierKeys.Shift), mods.HasFlag(ModifierKeys.Alt));
            if (Bindings.Refusal(g) is { } why) { Show(); Problems(new[] { why }); return; }
            current = g; Show(); set(g);
        };
        return b;
    }

    private void BuildCommands()
    {
        CommandList.Children.Clear();
        foreach (var (command, label, _) in Bindings.Commands)
        {
            var row = new DockPanel { Width = 270, Margin = new Thickness(0, 0, 16, 4) };
            var key = CaptureButton(Bindings.CommandGesture(_config, command), () => "Shortcut for " + label, g => { _config.Keys[command] = g; Changed(); });
            DockPanel.SetDock(key, Dock.Right);
            row.Children.Add(key);
            row.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
            CommandList.Children.Add(row);
        }
    }

    private static Brush Brush(string color)
    {
        try { return (Brush)new BrushConverter().ConvertFromString(color)!; } catch (FormatException) { return Brushes.SteelBlue; }
    }

    private static string? PickFolder(string current)
    {
        var dialog = new OpenFolderDialog { Title = "Choose a folder" };
        if (Directory.Exists(current)) dialog.InitialDirectory = current;
        return dialog.ShowDialog(Application.Current.MainWindow) == true ? dialog.FolderName : null;
    }

    private void BrowseSource_Click(object sender, RoutedEventArgs e) { if (PickFolder(SourceBox.Text) is { } f) SourceBox.Text = f; }
    private void Recursive_Click(object sender, RoutedEventArgs e) { _config.Recursive = RecursiveBox.IsChecked == true; Changed(); }
    private void Conflict_Changed(object sender, SelectionChangedEventArgs e) { if (ConflictBox.SelectedIndex >= 0) { _config.Conflict = (ConflictPolicy)ConflictBox.SelectedIndex; Changed(); } }

    private void AddDestination_Click(object sender, RoutedEventArgs e)
    {
        var folder = PickFolder(_config.Destinations.LastOrDefault()?.Folder is { Length: > 0 } last ? Path.GetDirectoryName(last) ?? "" : SourceBox.Text);
        if (folder == null) return;
        var name = Path.GetFileName(folder.TrimEnd('\\'));
        _config.Destinations.Add(new TriageDestination
        {
            Name = name.Length == 0 ? folder : name, Folder = folder, Key = Bindings.NextFreeKey(_config),
            Color = Palette[_config.Destinations.Count % Palette.Length],
        });
        BuildDestinations();
        Changed();
    }

    private void RestoreDefaults_Click(object sender, RoutedEventArgs e)
    {
        if (!Dialogs.Confirm("Restore default shortcuts", "Destinations get the keys 1 to 9 in order, mouse buttons are cleared and the other shortcuts go back to their defaults.\n\nRestore the defaults?", "Restore")) return;
        Bindings.RestoreDefaults(_config);
        BuildSetup();
        Changed();
    }

    private void Start_Click(object sender, RoutedEventArgs e) => _ = StartAsync();

    private async Task StartAsync()
    {
        if (_session != null || !StartButton.IsEnabled) return;
        StartButton.IsEnabled = false;
        try
        {
            var source = SourceBox.Text.Trim().Trim('"');
            var config = _config.Clone();
            var mover = AppState.Services.Quarantine;
            var (problems, id) = await Task.Run(() =>
            {
                var p = TriageSession.Validate(mover, source, config);
                return (p, p.Count == 0 ? TriageSession.Create(Store, source, config) : 0L);
            });
            if (problems.Count > 0) { Problems(problems); return; }
            await OpenSessionAsync(id);
        }
        catch (Exception ex)
        {
            AppState.Services.Log.Error("Could not start sorting", ex);
            Problems(new[] { "Could not start: " + ex.Message });
        }
        finally { StartButton.IsEnabled = true; }
    }

    private void RefreshSessions()
    {
        List<TriageSessionInfo> sessions;
        try { sessions = Store.ListSessions(12); }
        catch (Exception ex) { AppState.Services.Log.Error("Could not list sessions", ex); return; }
        SessionList.Children.Clear();
        ResumeSection.Visibility = sessions.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var s in sessions)
        {
            var resume = SmallButton(s.Finished || s.Remaining == 0 ? "Open" : "Resume", "Resume " + s.Name, () => _ = ResumeAsync(s.Id));
            var forget = SmallButton("Forget", "Forget the record of " + s.Name + " (files stay where they are)", () =>
            {
                if (!Dialogs.Confirm("Forget this session", "Only DupScout's record of the session is removed. Files stay where they are now, but these moves can no longer be undone here.\n\nForget this session?", "Forget")) return;
                try { TriageSession.Forget(Store, s.Id, AppState.Services.Database.Path); }
                catch (Exception ex) { Dialogs.Warn("Forget this session", ex.Message); }
                RefreshSessions();
            });
            forget.Margin = new Thickness(6, 0, 0, 0);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            buttons.Children.Add(resume); buttons.Children.Add(forget);
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = s.Name, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            text.Children.Add(new TextBlock { Text = $"{s.Source}  ·  {s.Moved} moved, {s.Skipped} skipped, {s.Remaining} left", TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = s.Source });
            var row = new DockPanel();
            DockPanel.SetDock(buttons, Dock.Right);
            row.Children.Add(buttons);
            row.Children.Add(text);
            var card = new Border { Child = row, Margin = new Thickness(0, 0, 0, 8) };
            card.SetResourceReference(StyleProperty, "Card");
            SessionList.Children.Add(card);
        }
    }

    private bool _opening;

    private async Task ResumeAsync(long id)
    {
        if (_session != null || _opening) return;
        _opening = true;                    // two quick clicks must not open two sessions, one of which nothing would ever close
        try { await OpenSessionAsync(id); }
        catch (Exception ex)
        {
            AppState.Services.Log.Error("Could not resume session " + id, ex);
            Problems(new[] { ex.Message });
        }
        finally { _opening = false; }
    }

    // ---------------- editing the destinations of an open session ----------------
    private void EditDestinations_Click(object sender, RoutedEventArgs e)
    {
        if (_session == null) return;
        ReleasePreview();
        _editingSession = true;
        _config = _session.Config.Clone();
        SourceBox.Text = _session.Source;
        SourceBox.IsEnabled = BrowseSource.IsEnabled = RecursiveBox.IsEnabled = false;
        StartButton.Visibility = Visibility.Collapsed;
        BackToSessionButton.Visibility = Visibility.Visible;
        ResumeSection.Visibility = Visibility.Collapsed;
        BuildSetup();
        View(SetupView);
    }

    private void BackToSession_Click(object sender, RoutedEventArgs e)
    {
        if (_session == null) return;
        var problems = TriageSession.Validate(AppState.Services.Quarantine, _session.Source, _config);
        if (problems.Count > 0) { Problems(problems); return; }
        _session.UpdateConfig(_config);
        try { Store.SaveConfig(_config); } catch (Exception ex) { AppState.Services.Log.Error("Could not save the destinations", ex); }
        LeaveEditing();
        BuildDestinationButtons();
        View(ReviewView);
        Show(_current ?? NextPending(null));
    }

    private void LeaveEditing()
    {
        _editingSession = false;
        SourceBox.IsEnabled = BrowseSource.IsEnabled = RecursiveBox.IsEnabled = true;
        StartButton.Visibility = Visibility.Visible;
        BackToSessionButton.Visibility = Visibility.Collapsed;
    }
}
