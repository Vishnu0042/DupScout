using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DupScout.App.Controls;
using DupScout.App.Results;
using DupScout.App.Results.Logic;
using DupScout.Core.Compare;
using DupScout.Core.Models;

namespace DupScout.App.Compare;

/// <summary>
/// Modal comparison of two members of a group. Pictures: eight views (real files side by side, overlay, difference, regions, pixels, structure, matches,
/// alignment) over one asynchronous <see cref="ImageComparer"/> run that is computed once, cached for every view and released on close.
/// Video/audio: two muted players and a property table. Documents: side-by-side text diff. Everything else: property table, open externally.
/// The Keep buttons only record the user's choice through <c>onDecision</c>; nothing here moves or deletes a file.
/// </summary>
public partial class CompareWindow : Window
{
    private readonly CompareViewModel _vm;
    private readonly Action<string?, string>? _onDecision;
    private readonly ZoomPanState _stateSbs = new(), _stateS = new();
    private ZoomPanState _active;
    private CancellationTokenSource? _cts, _thresholdCts;
    private int _gen;
    private bool _syncingZoom;

    private ImageComparison? _cmp;
    private BitmapSource? _refBmp, _otherBmp, _heatBmp, _ssimBmp, _maskBmp, _matchA, _matchB;
    private DiffAnalysis? _analysis;
    private ChangedRegion? _selectedRegion;
    private readonly DispatcherTimer _blink = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private bool _blinkOn;
    private readonly Dictionary<ImageMode, RadioButton> _modeButtons = new();

    public CompareWindow(DuplicateGroup group, GroupMember a, GroupMember b, Action<string?, string>? onDecision = null)
    {
        _onDecision = onDecision;
        _vm = new CompareViewModel(group, a, b, onDecision != null);
        DataContext = _vm;
        InitializeComponent();
        _active = _stateSbs;
        ViewA.State = _stateSbs; ViewB.State = _stateSbs; ViewS.State = _stateS;
        _stateSbs.Changed += () => OnZoomChanged(_stateSbs);
        _stateS.Changed += () => OnZoomChanged(_stateS);
        BuildModeBar();
        PaneA.PlayToggled += (p, play) => { if (SyncBox.IsChecked == true) PaneB.SetPlaying(play); };
        PaneB.PlayToggled += (p, play) => { if (SyncBox.IsChecked == true) PaneA.SetPlaying(play); };
        PaneA.Seeked += (p, t) => { if (SyncBox.IsChecked == true) PaneB.SeekTo(t); };
        PaneB.Seeked += (p, t) => { if (SyncBox.IsChecked == true) PaneA.SeekTo(t); };
        _blink.Tick += (_, _) => { _blinkOn = !_blinkOn; ViewS.LayerOpacity = _blinkOn ? 1 : 0; };
        Loaded += (_, _) => LoadPair();
        Closed += (_, _) => ReleaseAll();
        PreviewKeyDown += OnKeyDown;
    }

    /// <summary>Selects a view by name (sbs, overlay, heatmap, regions, pixels, ssim, matches, alignment). Used by the QA switch and tests.</summary>
    public void SelectMode(string name)
    {
        ImageMode? m = name.ToLowerInvariant() switch
        {
            "sbs" or "side" => ImageMode.SideBySide, "overlay" => ImageMode.Overlay, "heatmap" or "difference" => ImageMode.Heatmap, "regions" => ImageMode.Regions,
            "pixels" or "pixel" => ImageMode.PixelDiff, "ssim" or "structure" => ImageMode.Ssim, "matches" => ImageMode.Matches, "alignment" => ImageMode.Alignment, _ => null
        };
        if (m == null) return;
        void Apply() => Dispatcher.BeginInvoke(new Action(() => _modeButtons[m.Value].IsChecked = true), DispatcherPriority.Background);
        if (IsLoaded) Apply(); else Loaded += (_, _) => Apply();
    }

    // ================= mode bar =================
    private void BuildModeBar()
    {
        int i = 0;
        foreach (ImageMode m in Enum.GetValues(typeof(ImageMode)))
        {
            var rb = new RadioButton
            {
                Content = CompareModes.Label(m), GroupName = "mode", Style = (Style)FindResource("SegmentedItem"), Tag = m,
                IsChecked = m == ImageMode.SideBySide, ToolTip = $"{CompareModes.Hint(m)} ({++i})",
                Padding = new Thickness(11, 3, 11, 3), FontSize = 13
            };
            System.Windows.Automation.AutomationProperties.SetName(rb, CompareModes.Label(m) + " view");
            rb.Checked += (s, _) => { if (s is RadioButton r && r.Tag is ImageMode mode) ShowMode(mode); };
            _modeButtons[m] = rb; ModePanel.Children.Add(rb);
        }
    }

    private void RefreshModeBar()
    {
        foreach (var (m, rb) in _modeButtons)
        {
            bool ok = CompareModes.IsAvailable(m, _cmp);
            // modes stay clickable so the reason can be shown; they are dimmed while unavailable
            rb.Opacity = ok || _vm.IsBusy ? 1.0 : 0.55;
            rb.ToolTip = (ok || _cmp == null ? CompareModes.Hint(m) : CompareModes.UnavailableReason(m, _cmp)) ?? CompareModes.Hint(m);
        }
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBox) return;
        if (e.Key == Key.PageDown) { Next_Click(this, e); e.Handled = true; }
        else if (e.Key == Key.PageUp) { Prev_Click(this, e); e.Handled = true; }
        else if (_vm.IsImage && e.Key >= Key.D1 && e.Key <= Key.D8 && Keyboard.Modifiers == ModifierKeys.None)
        {
            var m = (ImageMode)(e.Key - Key.D1); if (_modeButtons.TryGetValue(m, out var rb)) rb.IsChecked = true; e.Handled = true;
        }
        else if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.None && _vm.IsImage) { _active.Fit(); e.Handled = true; }
    }

    // ================= pair loading =================
    private void Cancel() { var c = _cts; _cts = null; try { c?.Cancel(); } catch { } c?.Dispose(); }

    private void ClearImageState()
    {
        _blink.Stop();
        foreach (var v in new[] { ViewA, ViewB, ViewS }) { v.Source = null; v.Source2 = null; v.Layer = null; v.OverlayRenderer = null; v.NativePixelWidth = 0; }
        MatchView.Clear();
        _cmp = null; _analysis = null; _selectedRegion = null;
        _refBmp = _otherBmp = _heatBmp = _ssimBmp = _maskBmp = _matchA = _matchB = null;
        _stateSbs.Fit(); _stateS.Fit();
    }

    private void ReleaseAll()
    {
        Cancel(); try { _thresholdCts?.Cancel(); } catch { }
        PaneA.CloseMedia(); PaneB.CloseMedia();
        ClearImageState();
        DiffList.ItemsSource = null;
        _vm.Regions.Clear();
        GC.Collect(2, GCCollectionMode.Optimized, false);       // the comparison holds tens of MB of frames: hand them back now
    }

    private void LoadPair()
    {
        Cancel();
        int gen = ++_gen;
        var cts = _cts = new CancellationTokenSource();
        PaneA.CloseMedia(); PaneB.CloseMedia();
        ClearImageState();
        DocMessage.Visibility = Visibility.Collapsed; ImageMessage.Visibility = Visibility.Collapsed;
        FramesPanel.Visibility = Visibility.Collapsed;
        Title = $"Compare: {_vm.A.Name} and {_vm.B.Name}";
        switch (_vm.Mode)
        {
            case CompareMode.Image:
                CaptionA.Text = $"A: {_vm.A.Name}"; CaptionB.Text = $"B: {_vm.B.Name}";
                _modeButtons[ImageMode.SideBySide].IsChecked = true;
                ShowMode(ImageMode.SideBySide);
                _ = LoadSideBySideAsync(gen, cts.Token);
                _ = RunCompareAsync(gen, cts.Token);
                break;
            case CompareMode.Video:
            case CompareMode.Audio:
                bool video = _vm.Mode == CompareMode.Video;
                MediaCaptionA.Text = $"A: {_vm.A.Name}"; MediaCaptionB.Text = $"B: {_vm.B.Name}";
                PaneA.Open(_vm.A.FullPath, video, AudioNote(_vm.A)); PaneB.Open(_vm.B.FullPath, video, AudioNote(_vm.B));
                if (video && AppState.Services?.Tools?.HasFfmpeg == true) { FramesPanel.Visibility = Visibility.Visible; _ = LoadFramesAsync(gen, cts.Token); }
                break;
            case CompareMode.Document:
                _ = LoadDocumentsAsync(gen, cts.Token); break;
            default:
                OtherText.Text = _vm.A.File.Category != _vm.B.File.Category
                    ? "These two files are different kinds of file, so only their details can be compared."
                    : "There is no visual preview for this kind of file (for example PDFs or archives). Compare the details below, or open each file with its own program.";
                break;
        }
    }

    private static string AudioNote(CompareSide s)
    {
        var m = s.File.Meta; var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(m?.Format)) parts.Add(m!.Format!);
        if (!string.IsNullOrWhiteSpace(m?.Info)) parts.Add(m!.Info!);
        return parts.Count == 0 ? s.Name : string.Join("  ·  ", parts);
    }

    // ================= pictures: the real files =================
    private async Task LoadSideBySideAsync(int gen, CancellationToken ct)
    {
        string pa = _vm.A.FullPath, pb = _vm.B.FullPath;
        try
        {
            // 1) a quick reduced decode so the pictures appear at once, 2) the real pixels for inspection at 100% and beyond
            var qa = Task.Run(() => ImageLoader.LoadFull(pa, 4_000_000), ct);
            var qb = Task.Run(() => ImageLoader.LoadFull(pb, 4_000_000), ct);
            var ra = await qa; var rb = await qb;
            if (gen != _gen) return;
            ViewA.Source = ra!.Value.Image; ViewB.Source = rb!.Value.Image;
            ViewA.NativePixelWidth = ra.Value.OrigW; ViewB.NativePixelWidth = rb.Value.OrigW;
            CaptionA.Text = $"A: {_vm.A.Name}  ·  {ra.Value.OrigW}×{ra.Value.OrigH}  ·  {UiFormat.Bytes(_vm.A.File.Size)}";
            CaptionB.Text = $"B: {_vm.B.Name}  ·  {rb.Value.OrigW}×{rb.Value.OrigH}  ·  {UiFormat.Bytes(_vm.B.File.Size)}";
            bool bigA = (long)ra.Value.OrigW * ra.Value.OrigH > 4_000_000, bigB = (long)rb.Value.OrigW * rb.Value.OrigH > 4_000_000;
            if (!bigA && !bigB) return;
            FullResSpinner.Visibility = Visibility.Visible;
            var fa = bigA ? Task.Run(() => ImageLoader.LoadFull(pa, 40_000_000), ct) : null;
            var fb = bigB ? Task.Run(() => ImageLoader.LoadFull(pb, 40_000_000), ct) : null;
            if (fa != null) { var r = await fa; if (gen != _gen) return; ViewA.Source = r!.Value.Image; }
            if (fb != null) { var r = await fb; if (gen != _gen) return; ViewB.Source = r!.Value.Image; }
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            if (gen != _gen) return;
            ImageMessage.Text = "One of these images cannot be shown here (its format may need a codec Windows does not have). You can still compare the details on the right.";
            ImageMessage.Visibility = Visibility.Visible;
        }
        finally { if (gen == _gen) FullResSpinner.Visibility = Visibility.Collapsed; }
    }

    // ================= pictures: the analysis (computed once) =================
    private async Task RunCompareAsync(int gen, CancellationToken ct)
    {
        string pa = _vm.A.FullPath, pb = _vm.B.FullPath;
        _vm.IsBusy = true; _vm.BusyText = "Analysing the two pictures: alignment, differences, structure...";
        AnalysisBar.Visibility = _vm.ImageMode == ImageMode.SideBySide ? Visibility.Collapsed : Visibility.Visible;
        try
        {
            var cmp = await Task.Run(() => ImageComparer.Compare(pa, pb, new DupScout.Core.Compare.CompareOptions(), ct), ct);
            if (gen != _gen) return;
            _cmp = cmp;
            if (!cmp.Ok) { _vm.CompareError = cmp.Error ?? "These pictures could not be compared."; }
            else
            {
                _vm.Findings = Findings.Describe(cmp);
                _vm.TechLine = $"Compared in {cmp.ElapsedMs / 1000:0.0} s at {cmp.FrameWidth}×{cmp.FrameHeight} working size. {Findings.ReferenceText(cmp)}";
                _analysis = cmp.Diff;
                if (_analysis != null) _vm.SetRegions(_analysis, cmp);
                ThresholdSlider.Value = _analysis?.Threshold ?? 28;
            }
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) { if (gen == _gen) _vm.CompareError = "The comparison could not run: " + ex.Message; }
        finally
        {
            if (gen == _gen) { _vm.IsBusy = false; AnalysisBar.Visibility = Visibility.Collapsed; }
        }
        if (gen != _gen) return;
        RefreshModeBar();
        if (_vm.ImageMode != ImageMode.SideBySide) ShowMode(_vm.ImageMode);
    }

    private BitmapSource RefBmp() => _refBmp ??= FrameBitmaps.CreateOpaque(_cmp!.ReferenceBgra, _cmp.FrameWidth, _cmp.FrameHeight);

    // ================= modes =================
    private void ShowMode(ImageMode m)
    {
        if (SbsGrid == null) return;
        _vm.ImageMode = m;
        _blink.Stop(); BlinkToggle.IsChecked = false;
        OverlayOpts.Visibility = PixelOpts.Visibility = LegendOpts.Visibility = MatchOpts.Visibility = Visibility.Collapsed;
        SbsGrid.Visibility = SingleGrid.Visibility = MatchBorder.Visibility = ModeMessageBox.Visibility = Visibility.Collapsed;
        RegionPanel.Visibility = Visibility.Collapsed; RegionCol.Width = new GridLength(0);
        ViewS.Layer = null; ViewS.OverlayRenderer = null; ViewS.SourceOpacity = 1; ViewS.LayerOpacity = 1;
        HintText.Text = CompareModes.Hint(m);
        AnalysisBar.Visibility = _vm.IsBusy && m != ImageMode.SideBySide ? Visibility.Visible : Visibility.Collapsed;

        if (m == ImageMode.SideBySide) { SbsGrid.Visibility = Visibility.Visible; SetActive(_stateSbs); return; }
        if (_cmp == null || !CompareModes.IsAvailable(m, _cmp))
        {
            if (_cmp == null && _vm.IsBusy) return;                     // the analysis bar says what is happening
            ModeMessage.Text = CompareModes.UnavailableReason(m, _cmp) ?? "Nothing to show for this view.";
            ModeMessageBox.Visibility = Visibility.Visible; return;
        }
        var c = _cmp;
        if (m == ImageMode.Matches) { ShowMatches(c); return; }

        SingleGrid.Visibility = Visibility.Visible; SetActive(_stateS);
        ViewS.Source = RefBmp(); ViewS.NativePixelWidth = c.RefWidth;
        switch (m)
        {
            case ImageMode.Overlay:
                _otherBmp ??= FrameBitmaps.Create(c.OtherAlignedBgra, c.FrameWidth, c.FrameHeight);
                ViewS.Layer = _otherBmp; ViewS.LayerOpacity = OverlaySlider.Value / 100;
                OverlayOpts.Visibility = Visibility.Visible;
                HintText.Text = $"Picture {(c.Reference == 'A' ? 'B' : 'A')} laid over picture {c.Reference} after alignment. " + "Move the slider or blink between them.";
                break;
            case ImageMode.Heatmap: _ = ShowLayerAsync(m, c); break;
            case ImageMode.Ssim: _ = ShowLayerAsync(m, c); break;
            case ImageMode.Regions:
                RegionPanel.Visibility = Visibility.Visible; RegionCol.Width = new GridLength(250);
                ViewS.SourceOpacity = 1; ViewS.OverlayRenderer = DrawRegions;
                break;
            case ImageMode.PixelDiff:
                PixelOpts.Visibility = Visibility.Visible; ViewS.SourceOpacity = 0.55;
                _ = UpdateMaskAsync(c, (int)ThresholdSlider.Value);
                break;
            case ImageMode.Alignment:
                ViewS.OverlayRenderer = DrawAlignment;
                HintText.Text = CompareModes.Hint(m) + " " + c.Transform.Description;
                break;
        }
    }

    private async Task ShowLayerAsync(ImageMode m, ImageComparison c)
    {
        int gen = _gen;
        ViewS.SourceOpacity = 0.5;
        LegendOpts.Visibility = Visibility.Visible;
        if (m == ImageMode.Heatmap)
        {
            LegendBar.Background = HeatLegend(); LegendLeft.Text = "no difference"; LegendRight.Text = "large difference (amplified x4)";
            if (_heatBmp == null)
            {
                var bytes = await Task.Run(() => c.RenderHeatmap());
                if (gen != _gen || _cmp != c) return;
                _heatBmp = FrameBitmaps.Create(bytes, c.FrameWidth, c.FrameHeight);
            }
            if (_vm.ImageMode == m) ViewS.Layer = _heatBmp;
        }
        else
        {
            LegendBar.Background = SsimLegend(); LegendLeft.Text = "same structure"; LegendRight.Text = "different structure";
            if (_ssimBmp == null)
            {
                var bytes = await Task.Run(() => c.RenderSsimMap());
                if (gen != _gen || _cmp != c) return;
                _ssimBmp = FrameBitmaps.Create(bytes, c.FrameWidth, c.FrameHeight);
            }
            if (_vm.ImageMode == m) ViewS.Layer = _ssimBmp;
        }
    }

    private async Task UpdateMaskAsync(ImageComparison c, int threshold)
    {
        _thresholdCts?.Cancel();
        var cts = _thresholdCts = new CancellationTokenSource();
        int gen = _gen;
        try
        {
            await Task.Delay(120, cts.Token);
            var (a, bytes) = await Task.Run(() => { var an = c.Analyze(threshold); return (an, c.RenderMask(an)); }, cts.Token);
            if (cts.IsCancellationRequested || gen != _gen || _cmp != c) return;
            _analysis = a; _maskBmp = FrameBitmaps.Create(bytes, c.FrameWidth, c.FrameHeight);
            _vm.SetRegions(a, c);
            PixelStats.Text = $"{a.ChangedFraction * 100:0.0}% of the overlap differs · {a.Regions.Count} region{(a.Regions.Count == 1 ? "" : "s")}";
            if (_vm.ImageMode == ImageMode.PixelDiff) ViewS.Layer = _maskBmp;
            if (_vm.ImageMode == ImageMode.Regions) ViewS.InvalidateOverlay();
        }
        catch (OperationCanceledException) { }
    }

    private async void ShowMatches(ImageComparison c)
    {
        int gen = _gen;
        MatchBorder.Visibility = Visibility.Visible; MatchOpts.Visibility = Visibility.Visible;
        int inl = c.Matches.Count(x => x.Inlier);
        MatchText.Text = $"{c.TotalMatches} matched details found, {c.InlierMatches} agree with one alignment (green); showing up to {c.Matches.Count} lines.";
        try
        {
            if (_matchA == null || _matchB == null)
            {
                string pa = c.PathA, pb = c.PathB;
                var ra = await Task.Run(() => ImageLoader.LoadFull(pa, 1_600_000)); var rb = await Task.Run(() => ImageLoader.LoadFull(pb, 1_600_000));
                if (gen != _gen || _cmp != c) return;
                _matchA = ra!.Value.Image; _matchB = rb!.Value.Image;
            }
            if (_vm.ImageMode == ImageMode.Matches)
                MatchView.Set(_matchA, c.WidthA, c.HeightA, _matchB, c.WidthB, c.HeightB, c.Matches);
        }
        catch { ModeMessage.Text = "The pictures could not be drawn for this view."; ModeMessageBox.Visibility = Visibility.Visible; }
    }

    // ================= annotations =================
    private Brush Accent => TryFindResource("AccentFillColorDefaultBrush") as Brush ?? Brushes.DodgerBlue;
    private static readonly Typeface UiFont = new("Segoe UI");

    private void Label(DrawingContext dc, string text, Point at, Brush bg, Brush fg)
    {
        var ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, UiFont, 12, fg, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        dc.DrawRoundedRectangle(bg, null, new Rect(at.X, at.Y, ft.Width + 10, ft.Height + 4), 3, 3);
        dc.DrawText(ft, new Point(at.X + 5, at.Y + 2));
    }

    private void DrawRegions(DrawingContext dc, ViewerMap map)
    {
        var c = _cmp; var a = _analysis; if (c == null || a == null) return;
        var pen = new Pen(new SolidColorBrush(Color.FromRgb(255, 170, 0)), 2);
        var sel = new Pen(new SolidColorBrush(Color.FromRgb(0, 200, 255)), 3);
        var dim = new SolidColorBrush(Color.FromArgb(40, 255, 170, 0));
        int i = 0;
        foreach (var r in a.Regions.OrderByDescending(r => r.AreaFraction).Take(40))
        {
            i++;
            var n = c.Normalize(r.Rect); var rect = map.ToView(n.X, n.Y, n.Width, n.Height);
            bool isSel = _selectedRegion != null && _selectedRegion.Rect == r.Rect;
            dc.DrawRectangle(dim, isSel ? sel : pen, rect);
            Label(dc, i.ToString(), new Point(rect.X, Math.Max(0, rect.Y - 20)), new SolidColorBrush(Color.FromRgb(255, 170, 0)), Brushes.Black);
        }
    }

    private void DrawAlignment(DrawingContext dc, ViewerMap map)
    {
        var c = _cmp; if (c == null) return;
        var t = c.Transform;
        var accent = new Pen(Accent, 2.5);
        var fill = new SolidColorBrush(Color.FromArgb(34, 0, 120, 215));
        string other = c.Reference == 'A' ? "B" : "A";
        if (t.Quad.Count == 4)
        {
            var pts = t.Quad.Select(p => map.ToView(p.X / c.RefWidth, p.Y / c.RefHeight)).ToList();
            var g = new StreamGeometry();
            using (var ctx = g.Open()) { ctx.BeginFigure(pts[0], true, true); ctx.LineTo(pts[1], true, false); ctx.LineTo(pts[2], true, false); ctx.LineTo(pts[3], true, false); }
            g.Freeze(); dc.DrawGeometry(fill, accent, g);
            var corner = new[] { "TL", "TR", "BR", "BL" };
            for (int i = 0; i < 4; i++) dc.DrawEllipse(Accent, null, pts[i], 4, 4);
            Label(dc, $"Where picture {other} sits" + (t.Mirrored ? " (mirrored)" : "") + (Math.Abs(t.AngleDegrees) >= 0.5 ? $" · rotated {t.AngleDegrees:0.#}°" : ""), new Point(Math.Max(4, pts[0].X), Math.Max(4, pts[0].Y - 24)), Accent, Brushes.White);
        }
        if (t.CropRect is { } cr)
        {
            var n = c.Normalize(cr); var rect = map.ToView(n.X, n.Y, n.Width, n.Height);
            var dash = new Pen(new SolidColorBrush(Color.FromRgb(255, 170, 0)), 2) { DashStyle = DashStyles.Dash };
            dc.DrawRectangle(null, dash, rect);
            Label(dc, $"Crop: picture {other} shows only this part of picture {c.Reference}", new Point(rect.X, Math.Min(map.ImageRect.Bottom - 22, rect.Bottom + 4)), new SolidColorBrush(Color.FromRgb(255, 170, 0)), Brushes.Black);
        }
        if (t.Mirrored) Label(dc, "Mirrored (flipped left to right)", new Point(map.ImageRect.X + 8, map.ImageRect.Y + 8), Accent, Brushes.White);
    }

    private static Brush HeatLegend()
    {
        var g = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0) };
        foreach (var (off, v) in new[] { (0.0, 0), (0.25, 64), (0.5, 128), (0.75, 192), (1.0, 255) })
            g.GradientStops.Add(new GradientStop(Color.FromRgb((byte)Math.Min(255, v * 2), (byte)Math.Clamp((v - 128) * 2, 0, 255), (byte)Math.Clamp((v - 192) * 4, 0, 255)), off));
        g.Freeze(); return g;
    }

    private static Brush SsimLegend()
    {
        var g = new LinearGradientBrush(Color.FromRgb(40, 200, 90), Color.FromRgb(230, 60, 60), 0);
        g.Freeze(); return g;
    }

    // ================= toolbar =================
    private void SetActive(ZoomPanState s) { _active = s; OnZoomChanged(s); }

    private void OnZoomChanged(ZoomPanState s)
    {
        if (!ReferenceEquals(s, _active)) return;
        _syncingZoom = true;
        try { ZoomSlider.Value = Math.Clamp(CompareModes.ZoomToSlider(s.Zoom), ZoomSlider.Minimum, ZoomSlider.Maximum); ZoomLabel.Text = Math.Abs(s.Zoom - 1) < 0.02 ? "Fit" : $"{s.Zoom:0.#}×"; }
        finally { _syncingZoom = false; }
    }

    private void ZoomSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingZoom || _active == null) return;
        _active.Set(CompareModes.SliderToZoom(e.NewValue), _active.CenterX, _active.CenterY);
    }

    private void ZoomFit_Click(object sender, RoutedEventArgs e) => _active.Fit();
    private void Zoom100_Click(object sender, RoutedEventArgs e) => (SbsGrid.Visibility == Visibility.Visible ? ViewA : ViewS).ZoomToActual(1);

    private void OverlaySlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (OverlayLabel == null) return;
        OverlayLabel.Text = $"{e.NewValue:0}%";
        if (_vm.ImageMode == ImageMode.Overlay && BlinkToggle.IsChecked != true) ViewS.LayerOpacity = e.NewValue / 100;
    }

    private void Blink_Changed(object sender, RoutedEventArgs e)
    {
        if (BlinkToggle.IsChecked == true) { _blinkOn = true; ViewS.LayerOpacity = 1; _blink.Start(); }
        else { _blink.Stop(); if (_vm.ImageMode == ImageMode.Overlay) ViewS.LayerOpacity = OverlaySlider.Value / 100; }
    }

    private void Threshold_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ThresholdLabel == null) return;
        ThresholdLabel.Text = ((int)e.NewValue).ToString();
        if (_cmp != null && _cmp.Ok && (_vm.ImageMode is ImageMode.PixelDiff or ImageMode.Regions)) _ = UpdateMaskAsync(_cmp, (int)e.NewValue);
    }

    private void Outlier_Changed(object sender, RoutedEventArgs e) { if (MatchView != null) MatchView.ShowOutliers = OutlierBox.IsChecked == true; }

    private void RegionList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (RegionList.SelectedItem is not RegionItem it || _cmp == null) return;
        _selectedRegion = it.Region;
        var n = _cmp.Normalize(it.Region.Rect);
        ViewS.ZoomToNormalizedRect(n.X, n.Y, n.Width, n.Height);
        ViewS.InvalidateOverlay();
    }

    private void CancelAnalysis_Click(object sender, RoutedEventArgs e)
    {
        Cancel(); _vm.IsBusy = false; AnalysisBar.Visibility = Visibility.Collapsed;
        _vm.CompareError = "The analysis was cancelled. The pictures are still shown side by side.";
    }

    // ================= media =================
    private void PlayBoth_Click(object sender, RoutedEventArgs e) { PaneA.SetPlaying(true); PaneB.SetPlaying(true); }
    private void PauseBoth_Click(object sender, RoutedEventArgs e) { PaneA.SetPlaying(false); PaneB.SetPlaying(false); }

    private async Task LoadFramesAsync(int gen, CancellationToken ct)
    {
        var slots = new[] { (_vm.A, new[] { FrameA1, FrameA2, FrameA3 }), (_vm.B, new[] { FrameB1, FrameB2, FrameB3 }) };
        foreach (var (side, imgs) in slots)
        {
            foreach (var i in imgs) i.Source = null;
            long? dur = side.File.Meta?.DurationMs;
            for (int k = 0; k < 3; k++)
            {
                double frac = 0.25 * (k + 1);
                double at = dur is > 0 ? dur.Value / 1000.0 * frac : 1 + k;
                try
                {
                    var bmp = await FfmpegFrames.GrabBitmapAsync(side.FullPath, at, 320, ct);
                    if (gen != _gen) return;
                    imgs[k].Source = bmp;
                }
                catch (OperationCanceledException) { return; }
                catch { }
            }
        }
    }

    // ================= documents =================
    private async Task LoadDocumentsAsync(int gen, CancellationToken ct)
    {
        DocCaptionA.Text = "A: " + _vm.A.Name; DocCaptionB.Text = "B: " + _vm.B.Name;
        DocSummary.Text = "Reading the text of both documents...";
        DocMessage.Visibility = Visibility.Collapsed; DiffList.ItemsSource = null;
        string pa = _vm.A.FullPath, pb = _vm.B.FullPath;
        try
        {
            var result = await Task.Run(() =>
            {
                var ta = DocumentTextLoader.Load(pa, out var cutA); var tb = DocumentTextLoader.Load(pb, out var cutB);
                if (ta == null || tb == null) return (Missing: true, Diff: (TextDiffResult?)null);
                var diff = TextCompare.Diff(ta, tb, 20000, 2500, ct);
                diff.Partial = cutA || cutB;
                return (Missing: false, Diff: diff);
            }, ct);
            if (gen != _gen) return;
            if (result.Missing)
            {
                DocSummary.Text = "The text of one or both documents could not be read.";
                DocMessage.Text = "Text could not be extracted from this kind of document (it may be encrypted, scanned, or an unsupported format). Compare the details on the right.";
                DocMessage.Visibility = Visibility.Visible; return;
            }
            var d = result.Diff!;
            if (d.TooLarge) { DocSummary.Text = d.Reason ?? "Too large to diff."; DocMessage.Text = d.Reason + " Compare the details on the right."; DocMessage.Visibility = Visibility.Visible; return; }
            DocSummary.Text = d.Identical ? "The extracted text of both documents is identical (formatting or metadata may still differ)."
                : d.Partial && d.ChangedLines + d.OnlyInA + d.OnlyInB == 0 ? "The first parts of both texts are the same. The rest was too long to compare, so the documents may still differ."
                : (d.Partial ? "Only the first part of the text was compared. " : "") +
                  $"{d.ChangedLines:N0} changed line{(d.ChangedLines == 1 ? "" : "s")}, {d.OnlyInA:N0} only in A, {d.OnlyInB:N0} only in B. About {TextCompare.SameLineFraction(d) * 100:0}% of the lines are the same.";
            DiffList.ItemsSource = d.Rows;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (gen == _gen) DocSummary.Text = "Could not compare the text: " + ex.Message; }
    }

    // ================= misc =================
    private void Prev_Click(object sender, RoutedEventArgs e) { if (_vm.Prev()) LoadPair(); }
    private void Next_Click(object sender, RoutedEventArgs e) { if (_vm.Next()) LoadPair(); }

    private void OpenLocation_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is CompareSide s) ShellActions.RevealInExplorer(s.FullPath);
    }

    private void CopyPath_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is CompareSide s) _vm.DecisionText = ShellActions.CopyText(s.FullPath) ? "Path copied to the clipboard." : "Could not access the clipboard.";
    }

    private void OpenA_Click(object sender, RoutedEventArgs e) { if (!ResultsActions.OpenExternally(_vm.A.FullPath)) _vm.DecisionText = "File A was not opened: only pictures, video, audio, ordinary documents and archives are opened from here."; }
    private void OpenB_Click(object sender, RoutedEventArgs e) { if (!ResultsActions.OpenExternally(_vm.B.FullPath)) _vm.DecisionText = "File B was not opened: only pictures, video, audio, ordinary documents and archives are opened from here."; }

    // decisions only mark the user's choice in the results
    private void KeepA_Click(object sender, RoutedEventArgs e) => Decide(_vm.A, _vm.B, $"You chose to keep A ({_vm.A.Name}). It is marked in the results; nothing was moved.");
    private void KeepB_Click(object sender, RoutedEventArgs e) => Decide(_vm.B, _vm.A, $"You chose to keep B ({_vm.B.Name}). It is marked in the results; nothing was moved.");
    private void KeepBoth_Click(object sender, RoutedEventArgs e)
    {
        _onDecision?.Invoke(null, _vm.A.FullPath); _onDecision?.Invoke(null, _vm.B.FullPath);
        _vm.DecisionText = "You chose to keep both. Neither copy will be offered for the review folder.";
    }

    private void Decide(CompareSide keep, CompareSide other, string text)
    {
        _onDecision?.Invoke(keep.FullPath, other.FullPath);
        _vm.DecisionText = text;
    }

    private void Close_Click(object sender, RoutedEventArgs e) { ReleaseAll(); Close(); }
}
