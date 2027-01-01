using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace DupScout.App.Photos;

/// <summary>
/// QA aid, off unless DUPSCOUT_UI_PROBE=&lt;file&gt; is set: measures how long the UI thread is blocked. A 5 ms timer runs on the UI dispatcher; the gap between two ticks is the longest single piece of work any handler did
/// in between (layout and rendering included). Used by the scripted scenarios of the People panel (DUPSCOUT_PEOPLE_BENCH=pick|gallery) to compare versions with numbers measured in the running app, never estimated.
/// </summary>
internal sealed class UiProbe
{
    public static string? File => Environment.GetEnvironmentVariable("DUPSCOUT_UI_PROBE") is { Length: > 0 } f ? f : null;
    public static bool On => File != null;

    private readonly DispatcherTimer _t = new(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(5) };
    private readonly Stopwatch _sw = Stopwatch.StartNew(); private double _last; private readonly List<(double At, double Gap)> _gaps = new();
    private UiProbe() { _t.Tick += (_, _) => { var now = _sw.Elapsed.TotalMilliseconds; var gap = now - _last - 5; if (gap > 12) _gaps.Add((now, gap)); _last = now; }; }

    public static UiProbe? Start() { if (!On) return null; var p = new UiProbe(); p._last = p._sw.Elapsed.TotalMilliseconds; p._t.Start(); return p; }

    /// <summary>Stops and writes one line: longest gap, number of gaps over 50 ms, total time blocked beyond a 16 ms frame.</summary>
    public string Stop(string label, string extra = "")
    {
        _t.Stop(); var max = _gaps.Count == 0 ? 0 : _gaps.Max(g => g.Gap); int over = _gaps.Count(g => g.Gap > 50); double blocked = _gaps.Where(g => g.Gap > 16).Sum(g => g.Gap);
        var line = $"{DateTime.Now:HH:mm:ss.fff} {label}: longest UI block {max:0} ms, blocks over 50 ms: {over}, total blocked {blocked:0} ms over {_sw.Elapsed.TotalMilliseconds:0} ms{(extra.Length > 0 ? "; " + extra : "")}";
        try { System.IO.File.AppendAllText(File!, line + Environment.NewLine); } catch { }
        return line;
    }

    public static void Note(string text) { if (On) try { System.IO.File.AppendAllText(File!, $"{DateTime.Now:HH:mm:ss.fff} {text}{Environment.NewLine}"); } catch { } }
}

public partial class PeoplePanel
{
    private static string? QaBench => Environment.GetEnvironmentVariable("DUPSCOUT_PEOPLE_BENCH");

    /// <summary>Scripted scenario: type into the picker's search box like a person would, then close the dialog. Results go to the probe file.</summary>
    private static void QaPickerScript(Window w, Controls.SearchBox search, Stopwatch sinceCall, Func<string> state)
    {
        if (QaBench != "pick" || !UiProbe.On) return;
        var probe = UiProbe.Start(); double firstPaint = -1;
        w.ContentRendered += async (_, _) =>
        {
            firstPaint = sinceCall.Elapsed.TotalMilliseconds; UiProbe.Note($"picker: first paint {firstPaint:0} ms after the call; {state()}");
            await Task.Delay(1200);                                                                                   // let the list fill (async versions) and the crops start
            foreach (var q in new[] { "a", "an", "ann", "anna", "anna a", "anna ad" }) { search.Text = q; await Task.Delay(90); }   // 90 ms between keys
            await Task.Delay(1200);
            probe?.Stop("picker (open, 1.2 s idle, typing 6 keys, 1.2 s idle)", $"first paint {firstPaint:0} ms; {state()}");
            w.Close();
            Application.Current.Shutdown();
        };
    }

    private bool _qaGalleryDone;
    /// <summary>Scripted scenario (DUPSCOUT_PEOPLE_BENCH=gallery): type into the gallery's search box, then quit. Results go to the probe file.</summary>
    private void QaGalleryScript()
    {
        if (QaBench != "gallery" || !UiProbe.On || _qaGalleryDone || _mode != Mode.Gallery || SearchBox.Visibility != Visibility.Visible) return;
        _qaGalleryDone = true;
        Dispatcher.BeginInvoke(async () =>
        {
            await Task.Delay(1500); var probe = UiProbe.Start();
            foreach (var q in new[] { "a", "an", "ann", "anna", "anna a", "anna ad" }) { SearchBox.Text = q; await Task.Delay(90); }
            await Task.Delay(1000);
            probe?.Stop("gallery search (typing 6 keys, 90 ms apart)", $"{_people.Count} people");
            Application.Current.Shutdown();
        }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    private bool _qaFlowDone;
    /// <summary>
    /// Scripted end-to-end scenario (DUPSCOUT_PEOPLE_BENCH=flow or flow-hold, in a person's page): select three faces, press Delete (a real routed key event on the face list), check that the faces are gone and the
    /// undo bar says so, then (flow) press the Undo button and check that exactly the same faces are back; (flow-hold) leave the bar up for a screenshot. Results go to the probe file.
    /// </summary>
    private void QaFlowScript()
    {
        if (QaBench is not ("flow" or "flow-hold") || !UiProbe.On || _qaFlowDone || _mode != Mode.Person || _faces.Count < 6) return;
        _qaFlowDone = true;
        Dispatcher.BeginInvoke(async () =>
        {
            await Task.Delay(1200);
            static void Press(UIElement target, Key k)
            {
                var src = PresentationSource.FromVisual(target)!;
                target.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, src, Environment.TickCount, k) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            }
            var before = _faces.Select(f => f.Path + "#" + f.Index).OrderBy(x => x).ToList(); string who = _person?.Name ?? "(unnamed)";
            foreach (var v in FaceList.Items.Cast<FaceVm>().Take(3)) FaceList.SelectedItems.Add(v);
            var first = FaceList.ItemContainerGenerator.ContainerFromIndex(0) as ListBoxItem; first?.Focus(); Keyboard.Focus(first);
            UiProbe.Note($"flow: person {who}, {before.Count} faces, 3 selected, keyboard on the faces: {FaceList.IsKeyboardFocusWithin}, window active: {Window.GetWindow(this)?.IsActive}");
            // 1. keyboard in the name box (typing): Delete must do nothing to the faces; 2. keyboard on a button: nothing either
            NameBox.Focus(); Keyboard.Focus(NameBox); Press(NameBox, Key.Delete); await Task.Delay(400);
            UiProbe.Note($"flow: Delete while the name box has the keyboard: {_faces.Count} faces (unchanged: {_faces.Count == before.Count}), undo bar visible: {UndoBar.Visibility == Visibility.Visible}");
            ClearBtn.Focus(); Keyboard.Focus(ClearBtn); Press(ClearBtn, Key.Delete); await Task.Delay(400);
            UiProbe.Note($"flow: Delete while a button has the keyboard: {_faces.Count} faces (unchanged: {_faces.Count == before.Count}), undo bar visible: {UndoBar.Visibility == Visibility.Visible}");
            first?.Focus(); Keyboard.Focus(first);
            Press(FaceList, Key.Delete);                          // Panel_PreviewKeyDown handles it exactly as a real key press
            for (int i = 0; i < 100 && (_busy || UndoBar.Visibility != Visibility.Visible); i++) await Task.Delay(50);
            await Task.Delay(600);
            UiProbe.Note($"flow: after Delete: {_faces.Count} faces (expected {before.Count - 3}); bar visible {UndoBar.Visibility == Visibility.Visible}; text \"{UndoText.Text}\"; Undo button {UndoBtn.Visibility}");
            if (QaBench == "flow-hold") return;
            UiProbe.Note($"flow: undo available: {_undo.Active}");
            UndoBtn.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));    // the Undo button
            for (int i = 0; i < 100 && (_busy || !UndoText.Text.StartsWith("Undone")); i++) await Task.Delay(50);
            await Task.Delay(800);
            var after = _faces.Select(f => f.Path + "#" + f.Index).OrderBy(x => x).ToList();
            UiProbe.Note($"flow: after Undo: {_faces.Count} faces; identical to before: {before.SequenceEqual(after)}; bar text \"{UndoText.Text}\"");
            Application.Current.Shutdown();
        }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }
}
