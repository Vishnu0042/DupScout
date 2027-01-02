using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DupScout.App.Results.Logic;

namespace DupScout.App.Compare;

/// <summary>
/// A muted-by-default player with play/pause and seek, for video and audio-only files (both use one MediaElement).
/// The file handle is released by <see cref="CloseMedia"/> so the user can move the file right after.
/// </summary>
public partial class MediaPane : UserControl
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private bool _updating, _dragging, _playing, _opened, _isVideo;
    private TimeSpan _duration;

    /// <summary>The user pressed play (true) or pause (false); the window mirrors it to the other pane when synchronised.</summary>
    public event Action<MediaPane, bool>? PlayToggled;
    /// <summary>The user moved the seek bar.</summary>
    public event Action<MediaPane, TimeSpan>? Seeked;

    public MediaPane()
    {
        InitializeComponent();
        _timer.Tick += (_, _) => UpdatePosition();
        Seek.AddHandler(UIElement.PreviewMouseLeftButtonUpEvent, new MouseButtonEventHandler((_, _) => _dragging = false), true);
    }

    /// <summary>The file's length is known (it opened).</summary>
    public event Action? Opened;
    /// <summary>Windows could not play it.</summary>
    public event Action? Failed;
    /// <summary>What the user can still do when a file cannot be played.</summary>
    public string ErrorHint { get; set; } = "You can still compare the details.";

    public bool IsPlaying => _playing;
    public (int Width, int Height)? VideoSize => _isVideo && _opened && Player.NaturalVideoWidth > 0 ? (Player.NaturalVideoWidth, Player.NaturalVideoHeight) : null;
    public void Unmute() => MuteButton.IsChecked = false;
    public void ToggleMute() => MuteButton.IsChecked = MuteButton.IsChecked != true;
    public TimeSpan Position => Player.Position;
    public TimeSpan Duration => _duration;

    public void Open(string path, bool isVideo, string? audioNote = null)
    {
        CloseMedia();
        _isVideo = isVideo;
        ErrorText.Visibility = Visibility.Collapsed;
        PlayButton.IsEnabled = true;
        AudioNote.Visibility = isVideo ? Visibility.Collapsed : Visibility.Visible;
        AudioNoteText.Text = audioNote ?? "";
        // Audio also goes through the MediaElement (it has nothing to draw there). A separate MediaPlayer that had been unmuted left the process
        // hanging on exit, spinning in native code.
        Player.Visibility = Visibility.Visible;
        MuteButton.IsChecked = true;
        try
        {
            Player.Source = new Uri(path);
            Player.IsMuted = true;
            // Manual behaviour: Pause() loads a video's first frame. An audio-only file loaded that way reports "opened" only after as long as it lasts,
            // so it is started (still muted) and paused as soon as it opens.
            if (isVideo) Player.Pause(); else Player.Play();
            _timer.Start();
        }
        catch (Exception ex) { ShowError("This file could not be opened for preview: " + ex.Message); }
    }

    private void ShowError(string msg)
    {
        ErrorText.Text = msg; ErrorText.Visibility = Visibility.Visible; AudioNote.Visibility = Visibility.Collapsed;
        PlayButton.IsEnabled = false; Seek.IsEnabled = false;
        Failed?.Invoke();
    }

    /// <summary>Stops playback and releases the file handle.</summary>
    public void CloseMedia()
    {
        _timer.Stop();
        try { Player.Stop(); } catch { }
        try { Player.Close(); } catch { }
        Player.Source = null;
        _playing = false; _opened = false; _duration = TimeSpan.Zero;
        PlayGlyph.Text = ""; PlayButton.IsEnabled = true;
        _updating = true; Seek.Value = 0; Seek.IsEnabled = false; _updating = false;
        TimeText.Text = "0:00 / 0:00";
    }

    private void OnOpened(TimeSpan duration)
    {
        _opened = true; _duration = duration;
        _updating = true; Seek.Maximum = Math.Max(1, _duration.TotalSeconds); Seek.IsEnabled = _duration > TimeSpan.Zero; _updating = false;
        UpdatePosition();
        Opened?.Invoke();
    }

    private void Player_MediaOpened(object sender, RoutedEventArgs e)
    {
        if (!_isVideo) { Player.Pause(); Player.Position = TimeSpan.Zero; }
        OnOpened(Player.NaturalDuration.HasTimeSpan ? Player.NaturalDuration.TimeSpan : TimeSpan.Zero);
        Player.IsMuted = MuteButton.IsChecked == true;
    }

    private void Player_MediaFailed(object? sender, ExceptionRoutedEventArgs e) =>
        ShowError("This file cannot be previewed here (Windows has no codec for it). " + ErrorHint);

    private void Player_MediaEnded(object sender, RoutedEventArgs e) { SetPlaying(false); Player.Position = TimeSpan.Zero; }

    private void UpdatePosition()
    {
        if (!_opened) return;
        var pos = Position;
        TimeText.Text = $"{Fmt(pos)} / {Fmt(_duration)}";
        if (_dragging) return;
        _updating = true; Seek.Value = Math.Min(Seek.Maximum, pos.TotalSeconds); _updating = false;
    }

    private static string Fmt(TimeSpan t) => UiFormat.Duration((long)t.TotalMilliseconds);

    public void SetPlaying(bool play)
    {
        if (!_opened && play) return;
        _playing = play;
        try
        {
            // pausing before the file has opened stops it from ever opening
            if (play) Player.Play(); else if (_opened) Player.Pause();
        }
        catch { }
        PlayGlyph.Text = play ? "" : "";
    }

    public void SeekTo(TimeSpan t)
    {
        if (!_opened) return;
        if (_duration > TimeSpan.Zero && t > _duration) t = _duration;
        Player.Position = t;
        UpdatePosition();
    }

    private void Play_Click(object sender, RoutedEventArgs e)
    {
        SetPlaying(!_playing);
        PlayToggled?.Invoke(this, _playing);
    }

    private void Seek_Down(object sender, MouseButtonEventArgs e) { _dragging = true; }

    private void Seek_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updating || !_opened) return;
        var t = TimeSpan.FromSeconds(e.NewValue);
        SeekTo(t);
        Seeked?.Invoke(this, t);
    }

    private void Volume_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (Player == null) return;                          // raised while the XAML is still loading
        Player.Volume = e.NewValue;
        if (IsLoaded && MuteButton.IsChecked == true && e.NewValue > 0) MuteButton.IsChecked = false;
    }

    private void Mute_Changed(object sender, RoutedEventArgs e)
    {
        if (Player == null || MuteGlyph == null) return;     // raised while the XAML is still loading
        bool muted = MuteButton.IsChecked == true;
        Player.IsMuted = muted || !_opened;   // nothing is heard before the file has opened and been paused
        MuteGlyph.Text = muted ? "" : "";
    }
}
