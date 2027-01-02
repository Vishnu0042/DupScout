using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DupScout.App.Compare;
using DupScout.App.Controls;
using DupScout.Core.Ai.Faces;
using DupScout.Core.Analysis.Documents;
using DupScout.Core.Analysis.Images;
using DupScout.Core.Triage.Preview;
using Windows.Data.Pdf;
using Windows.Storage.Streams;

namespace DupScout.App.Triage;

/// <summary>What is shown for one file. Commands are the names in <see cref="Core.Triage.Bindings.Commands"/>.</summary>
internal abstract class PreviewView
{
    public FrameworkElement Element { get; protected set; } = null!;
    /// <summary>Extra facts for the information panel (dimensions, duration, pages...).</summary>
    public Dictionary<string, string> Facts { get; } = new();
    public event Action? FactsChanged;
    protected void Fact(string name, string value) { Facts[name] = value; FactsChanged?.Invoke(); }
    public virtual bool Command(string command) => false;
    /// <summary>Stops playback and lets go of the file so it can be moved.</summary>
    public virtual void Release() { }

    protected static Button Btn(string text, string name, Action click)
    {
        var b = new Button { Content = text, Style = (Style)Application.Current.FindResource("SecondaryButton"), Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 6, 0), Focusable = true };
        AutomationProperties.SetName(b, name);
        b.ToolTip = name;
        b.Click += (_, _) => click();
        return b;
    }

    protected static TextBlock Note(string text)
    {
        var t = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 6, 0), TextWrapping = TextWrapping.Wrap };
        t.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        return t;
    }

    /// <summary>A tool row above the content.</summary>
    protected static Grid WithBar(UIElement content, params UIElement[] bar)
    {
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition());
        var row = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        foreach (var e in bar) row.Children.Add(e);
        grid.Children.Add(row);
        Grid.SetRow(content, 1);
        grid.Children.Add(content);
        return grid;
    }
}

internal static class Previews
{
    private static readonly HashSet<string> Images = Set(".jpg .jpeg .jpe .jfif .png .bmp .dib .gif .tif .tiff .ico .webp .heic .heif .avif .jxr .wdp .dng .cr2 .cr3 .nef .arw .orf .rw2 .raf");
    private static readonly HashSet<string> Videos = Set(".mp4 .m4v .mov .avi .wmv .mkv .webm .mpg .mpeg .3gp .mts .m2ts .flv .vob .ogv");
    private static readonly HashSet<string> Audios = Set(".mp3 .wav .wma .m4a .aac .flac .ogg .opus .aiff .aif .mid .midi .amr");
    private static readonly HashSet<string> Words = Set(".docx .docm .dotx .dotm");
    private static readonly HashSet<string> Sheets = Set(".xlsx .xlsm .xltx .xltm");
    private static readonly HashSet<string> Decks = Set(".pptx .pptm .potx .potm .ppsx .ppsm");
    private static readonly HashSet<string> TextOnly = Set(".rtf .odt .ods .odp .epub");
    private static readonly HashSet<string> Legacy = Set(".doc .dot .xls .xlt .xlsb .ppt .pot .pps .msg .one .pub .vsd .vsdx");
    private static readonly HashSet<string> Archives = Set(".zip .7z .rar .tar .gz .tgz .bz2 .xz .jar .cbz .apk");
    private static HashSet<string> Set(string s) => new(s.Split(' '), StringComparer.OrdinalIgnoreCase);

    /// <summary>Builds the preview for a file. Reading and decoding happen off the UI thread. Never throws for a bad file: it returns an information card.</summary>
    public static async Task<PreviewView> LoadAsync(string path, Task<ImagePreview.Decoded?>? preloaded, CancellationToken ct)
    {
        var ext = Path.GetExtension(path);
        try
        {
            if (!File.Exists(path)) return new CardPreview(path, "The file is no longer there.");
            if (Images.Contains(ext))
            {
                var decoded = preloaded != null ? await preloaded : null;
                decoded ??= await Task.Run(() => ImagePreview.Decode(path), ct);
                return decoded != null ? new ImagePreview(decoded) : new CardPreview(path, "This picture could not be decoded. It is damaged, or Windows has no codec for this format.");
            }
            if (Videos.Contains(ext)) return new MediaPreview(path, true);
            if (Audios.Contains(ext)) return new MediaPreview(path, false);
            if (ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase)) return await PdfPreview.OpenAsync(path, ct);
            if (Words.Contains(ext))
                return await Task.Run(() => OfficePreview.Docx(path, ct), ct) is { } doc ? new WordPreview(doc) : Damaged(path);
            if (Sheets.Contains(ext))
                return await Task.Run(() => OfficePreview.Xlsx(path, ct), ct) is { } book ? new SheetPreview(book) : Damaged(path);
            if (Decks.Contains(ext))
                return await Task.Run(() => OfficePreview.Pptx(path, ct), ct) is { } deck ? new SlidePreview(deck) : Damaged(path);
            if (TextOnly.Contains(ext))
                return await Task.Run(() => DocumentText.TryExtract(path, 200_000, out var cut) is { } text ? new TextData(text, "extracted", cut) : null, ct) is { } extracted
                    ? new TextPreviewView(extracted, "Text only: layout and pictures are not shown.")
                    : Damaged(path);
            if (Legacy.Contains(ext)) return new CardPreview(path, "DupScout cannot draw this older or specialised Office format. To look at it, use Show in Explorer and open it in its own program.");
            if (Archives.Contains(ext))
                return await Task.Run(() => TextPreview.ReadArchive(path, ct), ct) is { } a ? new ArchivePreview(a)
                    : new CardPreview(path, "The list of files inside could not be read (unsupported or damaged archive).");
            // .ts is both a video stream (starts with 0x47) and TypeScript source
            if (ext.Equals(".ts", StringComparison.OrdinalIgnoreCase) && await Task.Run(() => FirstByte(path), ct) == 0x47) return new MediaPreview(path, true);
            var data = await Task.Run(() => TextPreview.Read(path), ct);
            return data != null ? new TextPreviewView(data, null) : new CardPreview(path, "There is no built-in preview for this type of file.");
        }
        catch (OperationCanceledException) { throw; }
        catch (UnauthorizedAccessException) { return new CardPreview(path, "Access to this file was denied."); }
        catch (IOException ex) { return new CardPreview(path, "The file could not be read: " + ex.Message); }
        catch (Exception ex)
        {
            AppState.Services.Log.Error("Preview failed: " + path, ex);
            return new CardPreview(path, "This file could not be previewed. It may be damaged.");
        }
    }

    /// <summary>Pictures inside documents: a small file can declare an enormous picture, so neither side is decoded past <paramref name="maxEdge"/>.</summary>
    public static BitmapSource DecodeSmall(byte[] data, int maxEdge)
    {
        using var peek = new MemoryStream(data);
        var frame = BitmapDecoder.Create(peek, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
        int w = frame.PixelWidth, h = frame.PixelHeight, edge = Math.Max(w, h);
        if ((long)w * h > 100_000_000) throw new NotSupportedException("picture too large");
        return ImageLoader.DecodeBytes(data, edge > maxEdge ? Math.Max(1, (int)((long)w * maxEdge / edge)) : 0);
    }

    public static bool IsImage(string path) => Images.Contains(Path.GetExtension(path));
    private static CardPreview Damaged(string path) => new(path, "This document could not be read. It may be damaged, password protected or larger than the preview limit.");
    private static int FirstByte(string path) { using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); return s.ReadByte(); }
}

internal sealed class PictureLimitException : Exception;

/// <summary>
/// The pictures of one document or slide, decoded on the UI thread: a picture used again is decoded once, and both the work (source pixels) and the memory
/// (decoded pixels) are bounded, because a small file can hold hundreds of very large pictures. Lives as long as the view that shows them.
/// </summary>
internal sealed class EmbeddedPictures
{
    private readonly Dictionary<byte[], (int Edge, BitmapSource Bitmap)> _shown = new();
    private long _source = 600_000_000, _decoded = 100_000_000;

    public BitmapSource Decode(byte[] data, int maxEdge)
    {
        if (_decoded < 30_000_000) maxEdge = Math.Min(maxEdge, 640);      // many pictures: the later ones are kept smaller rather than left out
        if (_shown.TryGetValue(data, out var known) && known.Edge >= maxEdge) return known.Bitmap;
        using (var peek = new MemoryStream(data))
        {
            var frame = BitmapDecoder.Create(peek, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
            long pixels = (long)frame.PixelWidth * frame.PixelHeight;
            if (pixels > _source || _decoded <= 0) throw new PictureLimitException();
            _source -= pixels;
        }
        var bitmap = Previews.DecodeSmall(data, maxEdge);
        _decoded -= (long)bitmap.PixelWidth * bitmap.PixelHeight;
        _shown[data] = (maxEdge, bitmap);
        return bitmap;
    }
}

// ================= pictures =================
internal sealed class ImagePreview : PreviewView
{
    public sealed record Decoded(BitmapSource First, int Width, int Height, IReadOnlyList<(BitmapSource Image, int DelayMs)>? Animation, int Pages, string Path);

    private const long MaxPixels = 500_000_000;

    public static Decoded? Decode(string path)
    {
        try
        {
            var size = ImageLoader.PixelSize(path);
            if (size is { } s && (long)s.W * s.H > MaxPixels) return null;
            var ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
            if (ext == ".gif" && Gif(path) is { } gif) return gif;
            var (image, w, h) = ImageLoader.LoadForView(path, 4096)!.Value;
            int o = ExifOrient.Read(path);
            if (o != 1)
            {
                var px = WicDecoder.ToBgra(image, out int pw, out int ph);
                var (t, tw, th) = ExifOrient.Apply(px, pw, ph, o);
                image = BitmapSource.Create(tw, th, 96, 96, PixelFormats.Bgra32, null, t, tw * 4); image.Freeze();
                if (o >= 5) (w, h) = (h, w);
            }
            int pages = ext is ".tif" or ".tiff" ? FrameCount(path) : 1;
            return new Decoded(image, w, h, null, pages, path);
        }
        catch (Exception) { return null; }
    }

    private static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private static int FrameCount(string path)
    {
        using var fs = Open(path);
        return BitmapDecoder.Create(fs, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames.Count;
    }

    private static BitmapSource Page(string path, int index)
    {
        using var fs = Open(path);
        BitmapSource page = BitmapDecoder.Create(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnDemand).Frames[index];
        if ((long)page.PixelWidth * page.PixelHeight > 100_000_000) throw new NotSupportedException("page too large");
        var scale = Math.Min(1, 4096.0 / Math.Max(page.PixelWidth, page.PixelHeight));
        if (scale < 1) page = new TransformedBitmap(page, new ScaleTransform(scale, scale));
        var copy = new WriteableBitmap(page); copy.Freeze(); return copy;       // read in full while the file is open
    }

    /// <summary>GIF frames are patches on a shared canvas: each one is composed before it can be shown.</summary>
    private static Decoded? Gif(string path)
    {
        using var fs = Open(path);
        // frames are decoded one by one as they are composed below, so the size limits apply before the memory is used
        var decoder = BitmapDecoder.Create(fs, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
        if (decoder.Frames.Count < 2) return null;
        static int Query(BitmapMetadata? m, string q, int fallback) { try { return m?.GetQuery(q) is { } v ? Convert.ToInt32(v) : fallback; } catch { return fallback; } }
        var screen = decoder.Metadata;
        int w = Query(screen, "/logscrdesc/Width", decoder.Frames[0].PixelWidth), h = Query(screen, "/logscrdesc/Height", decoder.Frames[0].PixelHeight);
        if (w <= 0 || h <= 0 || (long)w * h > 4_000_000) return null;          // too big to animate: the first frame is shown instead
        var canvas = new byte[w * h * 4];
        var frames = new List<(BitmapSource, int)>();
        long budget = 200L << 20, decode = 100_000_000;
        foreach (var frame in decoder.Frames)
        {
            if ((long)frame.PixelWidth * frame.PixelHeight > 4_000_000) return null;     // a frame larger than any canvas we animate
            // the canvas budget does not count the frames' own pixels: huge frames on a tiny screen would all be decoded
            if (frames.Count > 0 && (decode -= (long)frame.PixelWidth * frame.PixelHeight) < 0) break;
            var md = frame.Metadata as BitmapMetadata;
            int left = Query(md, "/imgdesc/Left", 0), top = Query(md, "/imgdesc/Top", 0), delay = Query(md, "/grctlext/Delay", 10), disposal = Query(md, "/grctlext/Disposal", 1);
            var patch = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
            var px = new byte[patch.PixelWidth * patch.PixelHeight * 4];
            patch.CopyPixels(px, patch.PixelWidth * 4, 0);
            var before = disposal == 3 ? (byte[])canvas.Clone() : null;
            for (int y = 0; y < patch.PixelHeight && y + top < h; y++)
                for (int x = 0; x < patch.PixelWidth && x + left < w; x++)
                {
                    int s = (y * patch.PixelWidth + x) * 4, d = ((y + top) * w + x + left) * 4;
                    if (px[s + 3] != 0) System.Buffer.BlockCopy(px, s, canvas, d, 4);
                }
            var image = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, canvas, w * 4); image.Freeze();
            frames.Add((image, delay <= 1 ? 100 : delay * 10));
            budget -= canvas.Length;
            if (budget < 0 || frames.Count >= 300) break;
            if (disposal == 2)
                for (int y = top; y < Math.Min(h, top + patch.PixelHeight); y++) Array.Clear(canvas, (y * w + left) * 4, Math.Max(0, Math.Min(patch.PixelWidth, w - left)) * 4);
            else if (before != null) canvas = before;
        }
        return new Decoded(frames[0].Item1, w, h, frames, 1, path);
    }

    private readonly ZoomPanViewer _viewer = new();
    private readonly Decoded _d;
    private DispatcherTimer? _timer;
    private int _frame, _page, _turns;
    private BitmapSource _source;
    private readonly TextBlock _pageText = Note("");

    public ImagePreview(Decoded d)
    {
        _d = d; _source = d.First;
        _viewer.Source = d.First; _viewer.NativePixelWidth = d.Width;
        AutomationProperties.SetName(_viewer, "Picture");
        var bar = new List<UIElement>
        {
            Btn("Fit", "Fit to window", () => Command("Fit")), Btn("100%", "Actual size", () => Command("ActualSize")),
            Btn("+", "Zoom in", () => Command("ZoomIn")), Btn("−", "Zoom out", () => Command("ZoomOut")), Btn("Rotate", "Rotate (view only; the file is not changed)", () => Command("Rotate")),
        };
        if (d.Pages > 1) { bar.Add(Btn("◀ Page", "Previous page", () => Command("PagePrevious"))); bar.Add(Btn("Page ▶", "Next page", () => Command("PageNext"))); bar.Add(_pageText); _pageText.Text = $"Page 1 of {d.Pages}"; }
        Element = WithBar(_viewer, bar.ToArray());
        Fact("Dimensions", $"{d.Width} × {d.Height} pixels");
        if (d.Animation != null)
        {
            Fact("Animation", $"{d.Animation.Count} frames");
            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(d.Animation[0].DelayMs) };
            _timer.Tick += (_, _) => { _frame = (_frame + 1) % d.Animation.Count; _source = d.Animation[_frame].Image; Apply(); _timer.Interval = TimeSpan.FromMilliseconds(d.Animation[_frame].DelayMs); };
            _timer.Start();
        }
    }

    private void Apply()
    {
        BitmapSource s = _source;
        if (_turns != 0) { var t = new TransformedBitmap(_source, new RotateTransform(90 * _turns)); t.Freeze(); s = t; }
        _viewer.NativePixelWidth = _turns % 2 == 0 ? _d.Width : _d.Height;
        _viewer.Source = s;
    }

    public override bool Command(string command)
    {
        var state = _viewer.State!;
        switch (command)
        {
            case "Fit": state.Fit(); return true;
            case "ActualSize": _viewer.ZoomToActual(1); return true;
            case "ZoomIn": state.Set(state.Zoom * 1.25, state.CenterX, state.CenterY); return true;
            case "ZoomOut": state.Set(state.Zoom / 1.25, state.CenterX, state.CenterY); return true;
            case "Rotate": _turns = (_turns + 1) % 4; Apply(); state.Fit(); return true;
            case "PageNext" or "PagePrevious" when _d.Pages > 1:
                var next = Math.Clamp(_page + (command == "PageNext" ? 1 : -1), 0, _d.Pages - 1);
                if (next != _page)
                    try { _source = Page(_d.Path, next); _page = next; Apply(); _pageText.Text = $"Page {next + 1} of {_d.Pages}"; }
                    catch (Exception) { _pageText.Text = $"Page {next + 1} cannot be shown"; }
                return true;
            default: return false;
        }
    }

    public override void Release() => _timer?.Stop();
}

// ================= video and audio =================
internal sealed class MediaPreview : PreviewView
{
    private readonly MediaPane _pane = new() { ErrorHint = "You can still sort it, or open it in another program." };
    private readonly Grid _host = new();
    private readonly CancellationTokenSource _cts = new();

    public MediaPreview(string path, bool video)
    {
        _host.Children.Add(_pane);
        Element = _host;
        _pane.Opened += () =>
        {
            Fact("Duration", _pane.Duration > TimeSpan.Zero ? _pane.Duration.ToString(_pane.Duration.TotalHours >= 1 ? @"h\:mm\:ss" : @"m\:ss") : "unknown");
            if (video && _pane.VideoSize is { } s) Fact("Dimensions", $"{s.Width} × {s.Height} pixels");
        };
        if (video) _pane.Failed += () => _ = ShowPosterAsync(path);
        _pane.Open(path, video, Path.GetFileName(path));
        _pane.Unmute();
    }

    /// <summary>Windows cannot decode it: if ffmpeg is installed, one still frame is better than nothing.</summary>
    private async Task ShowPosterAsync(string path)
    {
        try
        {
            var frame = await FfmpegFrames.GrabBitmapAsync(path, 1, 960, _cts.Token);
            if (frame == null || _cts.IsCancellationRequested) return;
            var text = Note("Windows cannot play this video (no codec). This is a still frame; the file can still be sorted.");
            text.HorizontalAlignment = HorizontalAlignment.Center;
            var panel = new DockPanel();
            DockPanel.SetDock(text, Dock.Bottom);
            panel.Children.Add(text);
            panel.Children.Add(new Image { Source = frame, Stretch = Stretch.Uniform });
            _host.Children.Clear();
            _host.Children.Add(panel);
        }
        catch (OperationCanceledException) { }
    }

    public override bool Command(string command)
    {
        if (command == "PlayPause") { _pane.SetPlaying(!_pane.IsPlaying); return true; }
        if (command == "Mute") { _pane.ToggleMute(); return true; }
        return false;
    }

    public override void Release() { _cts.Cancel(); _pane.CloseMedia(); }
}

// ================= PDF (the renderer built into Windows) =================
internal sealed class PdfPreview : PreviewView
{
    private const long MaxBytes = 256L << 20;
    private readonly PdfDocument _doc;
    private readonly InMemoryRandomAccessStream _copy;
    private readonly Image _image = new() { Stretch = Stretch.Uniform };
    private readonly ScrollViewer _scroll = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = true };
    private readonly TextBlock _pageText = Note("");
    private int _page, _render;
    private double _zoom = 1;                    // relative to the fit mode
    private bool _fitWidth, _released;

    public static async Task<PreviewView> OpenAsync(string path, CancellationToken ct)
    {
        // The renderer gets a Windows stream holding a copy, never a .NET stream: it keeps what it is given until the process ends, and letting go of a
        // .NET object then calls into a runtime that is already gone (DupScout hung or crashed on exit after any PDF). The file is closed again at once.
        if (new FileInfo(path).Length > MaxBytes) return new CardPreview(path, "This PDF is too large to preview here. Open it in another program to look at it.");
        var copy = new InMemoryRandomAccessStream();
        try
        {
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                var sink = copy.AsStreamForWrite();       // not disposed: that would close the stream behind it
                await file.CopyToAsync(sink, ct);
                await sink.FlushAsync(ct);
            }
            copy.Seek(0);
            // the renderer's objects live on pool threads only (see RenderAsync)
            var doc = await Task.Run(() => PdfDocument.LoadFromStreamAsync(copy).AsTask(ct), ct);
            if (doc.PageCount == 0) { copy.Dispose(); return new CardPreview(path, "This PDF has no pages."); }
            return new PdfPreview(doc, copy);
        }
        catch (OperationCanceledException) { copy.Dispose(); throw; }
        catch (Exception) { copy.Dispose(); return new CardPreview(path, "This PDF could not be opened. It is damaged or password protected."); }
    }

    private PdfPreview(PdfDocument doc, InMemoryRandomAccessStream copy)
    {
        _doc = doc; _copy = copy;
        _image.HorizontalAlignment = HorizontalAlignment.Center; _image.VerticalAlignment = VerticalAlignment.Top;
        _scroll.Content = _image;
        AutomationProperties.SetName(_scroll, "PDF page");
        _scroll.SizeChanged += (_, _) => Layout();
        Element = WithBar(_scroll,
            Btn("◀ Page", "Previous page", () => Command("PagePrevious")), Btn("Page ▶", "Next page", () => Command("PageNext")), _pageText,
            Btn("Fit page", "Fit page", () => Command("Fit")), Btn("Fit width", "Fit width", () => Command("ActualSize")),
            Btn("+", "Zoom in", () => Command("ZoomIn")), Btn("−", "Zoom out", () => Command("ZoomOut")));
        Fact("Pages", doc.PageCount.ToString());
        _ = RenderAsync();
    }

    private async Task RenderAsync()
    {
        int generation = ++_render;
        _pageText.Text = $"Page {_page + 1} of {_doc.PageCount}";
        try
        {
            var index = (uint)_page;
            var wanted = Math.Clamp(Math.Max(_scroll.ActualWidth, 800) * Math.Max(1, _zoom) * 1.25, 400, 4000);
            var png = await Task.Run(async () =>
            {
                using var page = _doc.GetPage(index);
                using var memory = new InMemoryRandomAccessStream();
                var tall = page.Size.Width > 0 ? page.Size.Height / page.Size.Width : 1;
                var width = wanted * tall > 8000 ? Math.Max(1, 8000 / tall) : wanted;
                await page.RenderToStreamAsync(memory, new PdfPageRenderOptions { DestinationWidth = (uint)width });
                memory.Seek(0);
                var copy = new MemoryStream();
                await memory.AsStreamForRead().CopyToAsync(copy);
                copy.Position = 0;
                return copy;
            });
            if (generation != _render || _released) return;
            var bitmap = new BitmapImage();
            bitmap.BeginInit(); bitmap.CacheOption = BitmapCacheOption.OnLoad; bitmap.StreamSource = png; bitmap.EndInit(); bitmap.Freeze();
            _image.Source = bitmap;
            Layout();
        }
        catch (Exception) { if (generation == _render && !_released) { _image.Source = null; _pageText.Text = $"Page {_page + 1} of {_doc.PageCount} cannot be shown"; } }
    }

    private void Layout()
    {
        if (_image.Source is not BitmapSource b || _scroll.ActualWidth < 40) return;
        double w = _scroll.ActualWidth - 20, h = Math.Max(40, _scroll.ActualHeight - 4);
        double fit = _fitWidth ? w / b.PixelWidth : Math.Min(w / b.PixelWidth, h / b.PixelHeight);
        _image.Width = b.PixelWidth * fit * _zoom; _image.Height = b.PixelHeight * fit * _zoom;
    }

    public override bool Command(string command)
    {
        switch (command)
        {
            case "PageNext" or "PagePrevious":
                var next = Math.Clamp(_page + (command == "PageNext" ? 1 : -1), 0, (int)_doc.PageCount - 1);
                if (next != _page) { _page = next; _scroll.ScrollToTop(); _ = RenderAsync(); }
                return true;
            case "Fit": _fitWidth = false; _zoom = 1; Layout(); return true;
            case "ActualSize": _fitWidth = true; _zoom = 1; Layout(); return true;
            case "ZoomIn" or "ZoomOut": _zoom = Math.Clamp(_zoom * (command == "ZoomIn" ? 1.25 : 0.8), 0.25, 5); Layout(); if (_zoom > 1) _ = RenderAsync(); return true;
            default: return false;
        }
    }

    public override void Release() { _released = true; _render++; _copy.Dispose(); }
}

// ================= Word =================
internal sealed class WordPreview : PreviewView
{
    private readonly FlowDocumentScrollViewer _viewer = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Zoom = 100, MinZoom = 40, MaxZoom = 300 };

    private readonly EmbeddedPictures _pictures = new();

    public WordPreview(DocData data)
    {
        var doc = new FlowDocument
        {
            Background = Brushes.White, Foreground = Brushes.Black, FontFamily = new FontFamily("Calibri, Segoe UI"), FontSize = 15,
            PagePadding = new Thickness(40, 28, 40, 28), ColumnWidth = double.PositiveInfinity,
        };
        foreach (var block in data.Blocks) doc.Blocks.Add(Build(block));
        if (data.Truncated) doc.Blocks.Add(new Paragraph(new Run("… the rest of the document is not shown in the preview.") { Foreground = Brushes.Gray }));
        if (data.Blocks.Count == 0) doc.Blocks.Add(new Paragraph(new Run("This document is empty.") { Foreground = Brushes.Gray }));
        _viewer.Document = doc;
        AutomationProperties.SetName(_viewer, "Document");
        Element = WithBar(_viewer, Btn("+", "Zoom in", () => Command("ZoomIn")), Btn("−", "Zoom out", () => Command("ZoomOut")), Note("Simplified layout: headers, footnotes and exact page breaks are not shown."));
    }

    private Block Build(DocBlock block)
    {
        switch (block)
        {
            case DocParagraph p:
                var paragraph = new Paragraph { Margin = new Thickness(0, 0, 0, 8) };
                if (p.Heading > 0) { paragraph.FontSize = p.Heading switch { 1 => 24, 2 => 20, 3 => 17, _ => 15 }; paragraph.FontWeight = FontWeights.SemiBold; }
                if (p.Bullet != null) { paragraph.Margin = new Thickness(28, 0, 0, 4); paragraph.TextIndent = -16; paragraph.Inlines.Add(new Run(p.Bullet + "  ")); }
                paragraph.TextAlignment = p.Align switch { "center" => TextAlignment.Center, "right" or "end" => TextAlignment.Right, "both" => TextAlignment.Justify, _ => TextAlignment.Left };
                foreach (var r in p.Runs)
                {
                    var run = new Run(r.Text);
                    if (r.Bold) run.FontWeight = FontWeights.Bold;
                    if (r.Italic) run.FontStyle = FontStyles.Italic;
                    if (r.Underline) run.TextDecorations = TextDecorations.Underline;
                    if (r.Points is { } pt) run.FontSize = Math.Clamp(pt * 96 / 72, 6, 96);
                    if (r.Color != null) { try { run.Foreground = (Brush)new BrushConverter().ConvertFromString(r.Color)!; } catch (FormatException) { } }
                    paragraph.Inlines.Add(run);
                }
                return paragraph;
            case DocTable t:
                var table = new Table { CellSpacing = 0, Margin = new Thickness(0, 4, 0, 12) };
                for (int i = 0; i < t.Rows.Max(r => (int?)r.Count).GetValueOrDefault(); i++) table.Columns.Add(new TableColumn());
                var rows = new TableRowGroup();
                foreach (var row in t.Rows)
                {
                    var tr = new TableRow();
                    foreach (var cell in row)
                    {
                        var td = new TableCell { BorderBrush = Brushes.Gray, BorderThickness = new Thickness(0.5), Padding = new Thickness(6, 3, 6, 3) };
                        foreach (var inner in cell) td.Blocks.Add(Build(inner));
                        tr.Cells.Add(td);
                    }
                    rows.Rows.Add(tr);
                }
                table.RowGroups.Add(rows);
                return table;
            case DocImage i:
                try
                {
                    var bitmap = _pictures.Decode(i.Data, 1240);
                    var w = i.Width > 0 ? Math.Min(i.Width, 620) : Math.Min(bitmap.PixelWidth, 620);
                    return new BlockUIContainer(new Image { Source = bitmap, Width = w, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Left });
                }
                catch (PictureLimitException) { return new Paragraph(new Run("[picture left out: this document has too many or too large pictures for the preview]") { Foreground = Brushes.Gray }); }
                catch (Exception) { return new Paragraph(new Run("[picture in a format that cannot be shown]") { Foreground = Brushes.Gray }); }
            default: return new Paragraph();
        }
    }

    public override bool Command(string command)
    {
        if (command is "ZoomIn" or "ZoomOut") { _viewer.Zoom = Math.Clamp(_viewer.Zoom * (command == "ZoomIn" ? 1.2 : 1 / 1.2), 40, 300); return true; }
        if (command == "Fit") { _viewer.Zoom = 100; return true; }
        return false;
    }
}

// ================= Excel =================
internal sealed class SheetPreview : PreviewView
{
    private readonly IReadOnlyList<SheetData> _sheets;
    private readonly DataGrid _grid = new()
    {
        AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false, CanUserDeleteRows = false, CanUserSortColumns = false, CanUserReorderColumns = false,
        HeadersVisibility = DataGridHeadersVisibility.All, GridLinesVisibility = DataGridGridLinesVisibility.All, EnableColumnVirtualization = true, EnableRowVirtualization = true,
        MaxColumnWidth = 360, MinColumnWidth = 48,
    };
    private readonly ComboBox _pick = new() { MinWidth = 160, Margin = new Thickness(0, 0, 8, 0) };
    private readonly TextBlock _note = Note("");

    public SheetPreview(IReadOnlyList<SheetData> sheets)
    {
        _sheets = sheets;
        AutomationProperties.SetName(_grid, "Worksheet cells");
        AutomationProperties.SetName(_pick, "Worksheet");
        foreach (var s in sheets) _pick.Items.Add(s.Name);
        _grid.LoadingRow += (_, e) => e.Row.Header = (e.Row.GetIndex() + 1).ToString();
        _pick.SelectionChanged += (_, _) => ShowSheet(_pick.SelectedIndex);
        Element = WithBar(_grid, _pick, _note);
        _pick.SelectedIndex = 0;
        Fact("Worksheets", sheets.Count.ToString());
    }

    private void ShowSheet(int index)
    {
        if (index < 0) return;
        var sheet = _sheets[index];
        _grid.ItemsSource = null;
        _grid.Columns.Clear();
        for (int c = 0; c < sheet.Columns; c++)
            _grid.Columns.Add(new DataGridTextColumn { Header = ColumnName(c), Binding = new Binding($"[{c}]") { Mode = BindingMode.OneWay } });
        _grid.ItemsSource = sheet.Rows.Select(r =>
        {
            if (r.Length == sheet.Columns) return r;
            var full = new string[sheet.Columns]; Array.Fill(full, ""); r.CopyTo(full, 0); return full;
        }).ToList();
        _note.Text = sheet.Rows.Count == 0 ? "This sheet is empty." : sheet.Truncated ? "Only the first rows and columns are shown. Values only: formulas show their last result." : "Values only: formulas show their last result.";
    }

    private static string ColumnName(int i) => i < 26 ? ((char)('A' + i)).ToString() : ColumnName(i / 26 - 1) + (char)('A' + i % 26);

    public override bool Command(string command)
    {
        if (command is not ("PageNext" or "PagePrevious")) return false;
        _pick.SelectedIndex = Math.Clamp(_pick.SelectedIndex + (command == "PageNext" ? 1 : -1), 0, _sheets.Count - 1);
        return true;
    }
}

// ================= PowerPoint =================
internal sealed class SlidePreview : PreviewView
{
    private readonly DeckData _deck;
    private readonly Viewbox _box = new() { Stretch = Stretch.Uniform };
    private readonly TextBlock _pageText = Note("");
    private int _slide;

    public SlidePreview(DeckData deck)
    {
        _deck = deck;
        AutomationProperties.SetName(_box, "Slide");
        Element = WithBar(_box, Btn("◀ Slide", "Previous slide", () => Command("PagePrevious")), Btn("Slide ▶", "Next slide", () => Command("PageNext")), _pageText,
            Note("Approximate preview: charts, effects and theme styling are not drawn."));
        Fact("Slides", deck.Slides.Count.ToString() + (deck.Truncated ? "+" : ""));
        Draw();
    }

    private static Brush Parse(string? color, Brush fallback)
    {
        if (color == null) return fallback;
        try { return (Brush)new BrushConverter().ConvertFromString(color)!; } catch (FormatException) { return fallback; }
    }

    private void Draw()
    {
        if (_deck.Slides.Count == 0) { _pageText.Text = "This presentation has no slides."; return; }
        _pageText.Text = $"Slide {_slide + 1} of {_deck.Slides.Count}";
        var slide = _deck.Slides[_slide];
        var background = Parse(slide.Background, Brushes.White);
        var canvas = new Canvas { Width = _deck.Width, Height = _deck.Height, Background = background, ClipToBounds = true };
        bool dark = background is SolidColorBrush c && 0.299 * c.Color.R + 0.587 * c.Color.G + 0.114 * c.Color.B < 110;
        var ink = dark ? Brushes.White : Brushes.Black;
        var pictures = new EmbeddedPictures();
        foreach (var shape in slide.Shapes)
        {
            var host = new Grid { Width = Math.Max(1, shape.Width), Height = Math.Max(1, shape.Height) };
            if (shape.Fill != null) host.Background = Parse(shape.Fill, Brushes.Transparent);
            if (shape.Picture != null)
            {
                try { host.Children.Add(new Image { Source = pictures.Decode(shape.Picture, (int)Math.Clamp(Math.Max(shape.Width, shape.Height) * 2, 64, 1920)), Stretch = Stretch.Fill }); }
                catch (Exception) { host.Children.Add(new TextBlock { Text = "[picture]", Foreground = Brushes.Gray, FontSize = 12 }); }
            }
            if (shape.Text.Count > 0)
            {
                var stack = new StackPanel { Margin = new Thickness(7, 3, 7, 3), VerticalAlignment = shape.Title ? VerticalAlignment.Center : VerticalAlignment.Top };
                foreach (var p in shape.Text)
                {
                    var tb = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = ink, FontFamily = new FontFamily("Calibri, Segoe UI"),
                        TextAlignment = p.Align switch { "ctr" => TextAlignment.Center, "r" => TextAlignment.Right, _ => TextAlignment.Left } };
                    if (p.Bullet) tb.Inlines.Add(new Run("• ") { FontSize = p.Runs[0].Points ?? 18 });
                    foreach (var r in p.Runs)
                    {
                        var run = new Run(r.Text) { FontSize = Math.Clamp(r.Points ?? 18, 1, 200) };
                        if (r.Bold) run.FontWeight = FontWeights.Bold;
                        if (r.Italic) run.FontStyle = FontStyles.Italic;
                        if (r.Color != null) run.Foreground = Parse(r.Color, ink);
                        tb.Inlines.Add(run);
                    }
                    stack.Children.Add(tb);
                }
                host.Children.Add(stack);
            }
            Canvas.SetLeft(host, shape.X); Canvas.SetTop(host, shape.Y);
            canvas.Children.Add(host);
        }
        _box.Child = new Border { BorderBrush = Brushes.Gray, BorderThickness = new Thickness(1), Child = canvas };
    }

    public override bool Command(string command)
    {
        if (command is not ("PageNext" or "PagePrevious")) return false;
        var next = Math.Clamp(_slide + (command == "PageNext" ? 1 : -1), 0, Math.Max(0, _deck.Slides.Count - 1));
        if (next != _slide) { _slide = next; Draw(); }
        return true;
    }
}

// ================= text, archives, information card =================
internal sealed class TextPreviewView : PreviewView
{
    private readonly TextBox _box = new()
    {
        IsReadOnly = true, IsReadOnlyCaretVisible = false, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 13,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalContentAlignment = VerticalAlignment.Top, MinHeight = 0, IsUndoEnabled = false,
    };

    public TextPreviewView(TextData data, string? note)
    {
        _box.Text = data.Text.Length == 0 ? "" : data.Text;
        AutomationProperties.SetName(_box, "File text");
        var notes = new List<string>();
        if (note != null) notes.Add(note);
        if (data.Text.Length == 0) notes.Add("The file is empty.");
        if (data.Truncated) notes.Add("Only the beginning of the file is shown.");
        Element = WithBar(_box, Btn("+", "Larger text", () => Command("ZoomIn")), Btn("−", "Smaller text", () => Command("ZoomOut")), Note(string.Join(" ", notes)));
        if (data.Encoding != "extracted") Fact("Encoding", data.Encoding);
    }

    public override bool Command(string command)
    {
        if (command is "ZoomIn" or "ZoomOut") { _box.FontSize = Math.Clamp(_box.FontSize + (command == "ZoomIn" ? 2 : -2), 8, 40); return true; }
        return false;
    }
}

internal sealed class ArchivePreview : PreviewView
{
    private sealed record Row(string Name, string Size);

    public ArchivePreview(ArchiveData data)
    {
        var grid = new DataGrid { AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false, HeadersVisibility = DataGridHeadersVisibility.Column, GridLinesVisibility = DataGridGridLinesVisibility.None, EnableRowVirtualization = true };
        AutomationProperties.SetName(grid, "Files in the archive");
        grid.Columns.Add(new DataGridTextColumn { Header = "Name", Binding = new Binding("Name"), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        grid.Columns.Add(new DataGridTextColumn { Header = "Size", Binding = new Binding("Size"), Width = 110 });
        grid.ItemsSource = data.Entries.Select(e => new Row(e.Name, e.IsFolder ? "" : Services.Fmt.Bytes(e.Size))).ToList();
        Element = WithBar(grid, Note($"{data.Format}: {data.TotalEntries} entries{(data.TotalEntries > data.Entries.Count ? $" (first {data.Entries.Count} shown)" : "")}. Nothing is extracted."));
        Fact("Entries", data.TotalEntries.ToString());
    }
}

internal sealed class CardPreview : PreviewView
{
    public CardPreview(string path, string reason)
    {
        var panel = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, MaxWidth = 520, Margin = new Thickness(16) };
        var glyph = new TextBlock { Text = "\uE7C3", FontSize = 56, HorizontalAlignment = HorizontalAlignment.Center };
        glyph.SetResourceReference(TextBlock.FontFamilyProperty, "IconFont");
        glyph.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        var name = new TextBlock { Text = Path.GetFileName(path), FontSize = 18, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 12, 0, 4) };
        var ext = Path.GetExtension(path);
        string size = "";
        try { var info = new FileInfo(path); if (info.Exists) size = $" · {Services.Fmt.Bytes(info.Length)} · changed {info.LastWriteTime:g}"; } catch (Exception) { }
        var meta = Note((ext.Length > 1 ? ext[1..].ToUpperInvariant() + " file" : "File without an extension") + size);
        meta.TextAlignment = TextAlignment.Center;
        var why = new TextBlock { Text = reason, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 12, 0, 12) };
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center };
        var said = Note("");
        buttons.Children.Add(Btn("Open in another program", "Open in another program", () =>
        {
            if (!Results.ResultsActions.OpenExternally(path)) said.Text = "Not opened: DupScout opens only pictures, video, audio, ordinary documents and archives, and a program must be set up for the type. Use Show in Explorer.";
        }));
        buttons.Children.Add(Btn("Show in Explorer", "Show in Explorer", () => ShellActions.RevealInExplorer(path)));
        foreach (UIElement e in new UIElement[] { glyph, name, meta, why, buttons, said }) panel.Children.Add(e);
        Element = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }
}
