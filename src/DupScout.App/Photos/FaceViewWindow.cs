using System.Windows.Automation;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using DupScout.Core.Ai;
using DupScout.Core.Analysis.Images;

namespace DupScout.App.Photos;

/// <summary>
/// Shows one photo with the boxes the detectors stored for it: faces, people and pets (each can be switched off), plus small crops of every face box.
/// Boxes only: there is no name, no identity and no comparison. The crops exist in memory while the window is open and are never saved.
/// </summary>
public sealed class FaceViewWindow : Window
{
    /// <summary>The picture as viewers show it (EXIF orientation applied): the stored boxes are positions in this upright picture.</summary>
    static System.Windows.Media.Imaging.BitmapSource ImageLoader_Upright(string path)
    {
        var raw = WicDecoder.Load(path, h => Math.Max(h.Width, h.Height) > 1600 ? (h.Width >= h.Height ? (1600, 0) : (0, 1600)) : (0, 0), out _) ?? throw new InvalidOperationException("The photo could not be read.");
        int o = DupScout.Core.Ai.Faces.ExifOrient.Read(path); if (o == 1) return raw;
        var px = WicDecoder.ToBgra(raw, out int w, out int h2); var (t, tw, th) = DupScout.Core.Ai.Faces.ExifOrient.Apply(px, w, h2, o);
        var r = System.Windows.Media.Imaging.BitmapSource.Create(tw, th, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, t, tw * 4); r.Freeze(); return r;
    }

    public FaceViewWindow(string path, IReadOnlyList<FaceBox> faces, IReadOnlyList<ObjectBox> objects)
    {
        Title = "Boxes in " + System.IO.Path.GetFileName(path); Width = 960; Height = 760; MinWidth = 560; MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "LayerFillColorDefaultBrush"); SetResourceReference(ForegroundProperty, "TextFillColorPrimaryBrush");
        var bmp = ImageLoader_Upright(path);
        var people = objects.Where(o => o.Class == 0).ToList();
        var pets = objects.Where(o => PhotoIntelligence.PetClasses.Contains(o.Class)).ToList();

        Brush Res(string key, Brush fallback) => TryFindResource(key) as Brush ?? fallback;
        var faceBrush = Res("AccentFillColorDefaultBrush", Brushes.DeepSkyBlue); var personBrush = Res("SystemFillColorSuccessBrush", Brushes.SeaGreen); var petBrush = Res("SystemFillColorCautionBrush", Brushes.Orange);

        var root = new DockPanel();
        var head = new StackPanel { Margin = new Thickness(20, 16, 20, 8) };
        string Plural(int n, string one, string many) => n == 1 ? $"1 {one}" : $"{n} {many}";
        var title = new TextBlock { Text = $"{Plural(faces.Count, "face box", "face boxes")}, {Plural(people.Count, "person", "people")}, {Plural(pets.Count, "pet or animal", "pets or animals")}", FontSize = 18, FontWeight = FontWeights.SemiBold };
        var note = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0), FontSize = 13,
            Text = "DupScout shows where it found things. Boxes are best guesses and can be wrong or missing. Who a face belongs to is decided on the People page, and names exist only because you typed them." };
        note.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        head.Children.Add(title); head.Children.Add(note);
        DockPanel.SetDock(head, Dock.Top); root.Children.Add(head);

        var layers = new Canvas { Width = bmp.PixelWidth, Height = bmp.PixelHeight };
        layers.Children.Add(new Image { Source = bmp, Width = bmp.PixelWidth, Height = bmp.PixelHeight });
        double stroke = Math.Max(2, bmp.PixelWidth / 260.0);
        var faceLayer = new Canvas(); var personLayer = new Canvas(); var petLayer = new Canvas();
        void Box(Canvas layer, Brush b, double x, double y, double w, double h)
        {
            var r = new Rectangle { Width = Math.Max(2, w * bmp.PixelWidth), Height = Math.Max(2, h * bmp.PixelHeight), Stroke = b, StrokeThickness = stroke, RadiusX = stroke, RadiusY = stroke };
            Canvas.SetLeft(r, x * bmp.PixelWidth); Canvas.SetTop(r, y * bmp.PixelHeight); layer.Children.Add(r);
        }
        foreach (var f in faces) Box(faceLayer, faceBrush, f.X, f.Y, f.W, f.H);
        foreach (var o in people) Box(personLayer, personBrush, o.X, o.Y, o.W, o.H);
        foreach (var o in pets) Box(petLayer, petBrush, o.X, o.Y, o.W, o.H);
        layers.Children.Add(personLayer); layers.Children.Add(petLayer); layers.Children.Add(faceLayer);

        // legend with switches
        var legend = new WrapPanel { Margin = new Thickness(20, 0, 20, 8) };
        CheckBox Toggle(string text, Brush swatch, UIElement layer, int n)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            sp.Children.Add(new Border { Width = 12, Height = 12, CornerRadius = new CornerRadius(3), Background = swatch, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center });
            sp.Children.Add(new TextBlock { Text = $"{text} ({n})", VerticalAlignment = VerticalAlignment.Center });
            var cb = new CheckBox { Content = sp, IsChecked = true, Margin = new Thickness(0, 0, 18, 0), IsEnabled = n > 0, MinHeight = 28 };
            AutomationProperties.SetName(cb, "Show " + text.ToLowerInvariant() + " boxes");
            cb.Checked += (_, _) => layer.Visibility = Visibility.Visible; cb.Unchecked += (_, _) => layer.Visibility = Visibility.Collapsed;
            return cb;
        }
        legend.Children.Add(Toggle("Face boxes", faceBrush, faceLayer, faces.Count));
        legend.Children.Add(Toggle("People", personBrush, personLayer, people.Count));
        legend.Children.Add(Toggle("Pets and animals", petBrush, petLayer, pets.Count));
        DockPanel.SetDock(legend, Dock.Top); root.Children.Add(legend);

        // crops of the face boxes (in memory only)
        if (faces.Count > 0)
        {
            var strip = new WrapPanel { Margin = new Thickness(20, 4, 20, 14) };
            DockPanel.SetDock(strip, Dock.Bottom);
            foreach (var f in faces)
            {
                try
                {
                    int x = Math.Clamp((int)(f.X * bmp.PixelWidth), 0, bmp.PixelWidth - 1), y = Math.Clamp((int)(f.Y * bmp.PixelHeight), 0, bmp.PixelHeight - 1);
                    int w = Math.Clamp((int)(f.W * bmp.PixelWidth), 1, bmp.PixelWidth - x), h = Math.Clamp((int)(f.H * bmp.PixelHeight), 1, bmp.PixelHeight - y);
                    var img = new Image { Source = new CroppedBitmap(bmp, new Int32Rect(x, y, w, h)), Height = 72, Stretch = Stretch.Uniform, ToolTip = $"Detector confidence {f.Score:P0}" };
                    var frame = new Border { CornerRadius = new CornerRadius(6), ClipToBounds = true, Margin = new Thickness(0, 0, 8, 0), BorderThickness = new Thickness(1), Child = img };
                    frame.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
                    strip.Children.Add(frame);
                }
                catch { }
            }
            root.Children.Add(strip);
        }

        var host = new Border { Margin = new Thickness(20, 0, 20, 12), CornerRadius = new CornerRadius(8), ClipToBounds = true, Child = new Viewbox { Stretch = Stretch.Uniform, Child = layers } };
        host.SetResourceReference(Border.BackgroundProperty, "SolidBackgroundFillColorBaseBrush");
        root.Children.Add(host);
        Content = root;
    }
}
