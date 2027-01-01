using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using DupScout.App.Controls;
using DupScout.App.Services;
using DupScout.Core.Triage;

namespace DupScout.App.Triage;

/// <summary>"A file with this name is already there": both files side by side, whether their contents are identical, and the choice. Never offers to replace.</summary>
internal static class ConflictDialog
{
    /// <summary>Returns Rename (keep both), Skip, or null (cancel), and whether to use the answer for the rest of the session.</summary>
    public static (ConflictPolicy? Answer, bool Always) Ask(Window? owner, string incoming, string existing, string destination)
    {
        var window = new Window
        {
            Title = "Name already used", Owner = owner, Width = 640, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
        };
        window.SetResourceReference(Control.BackgroundProperty, "SolidBackgroundFillColorBaseBrush");
        window.SetResourceReference(Control.ForegroundProperty, "TextFillColorPrimaryBrush");
        var cts = new CancellationTokenSource();

        FrameworkElement Side(string heading, string path)
        {
            var panel = new StackPanel { Margin = new Thickness(0, 0, 8, 0) };
            panel.Children.Add(new TextBlock { Text = heading, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) });
            var picture = new Image { Height = 150, Stretch = Stretch.Uniform, Margin = new Thickness(0, 0, 0, 6) };
            panel.Children.Add(picture);
            if (Previews.IsImage(path))
                _ = Task.Run(() => { try { return ImageLoader.Decode(path, 400); } catch (Exception) { return null; } })
                    .ContinueWith(t => picture.Source = t.Result, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.FromCurrentSynchronizationContext());
            else picture.Visibility = Visibility.Collapsed;
            panel.Children.Add(new TextBlock { Text = Path.GetFileName(path), TextWrapping = TextWrapping.Wrap });
            try { var info = new FileInfo(path); panel.Children.Add(new TextBlock { Text = $"{Fmt.Bytes(info.Length)} · changed {info.LastWriteTime:g}" }); } catch (Exception) { }
            panel.Children.Add(new TextBlock { Text = Path.GetDirectoryName(path), TextWrapping = TextWrapping.Wrap, FontSize = 12 });
            return panel;
        }

        var sides = new Grid();
        sides.ColumnDefinitions.Add(new ColumnDefinition()); sides.ColumnDefinitions.Add(new ColumnDefinition());
        var left = Side("File being sorted", incoming); var right = Side("Already in " + destination, existing);
        Grid.SetColumn(right, 1);
        sides.Children.Add(left); sides.Children.Add(right);

        var verdict = new TextBlock { Text = "Comparing the contents...", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 12, 0, 8), TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetLiveSetting(verdict, AutomationLiveSetting.Polite);
        var always = new CheckBox { Content = "Do this for the rest of this session", Margin = new Thickness(0, 0, 0, 12) };

        ConflictPolicy? answer = null;
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        Button Add(string text, string style, ConflictPolicy? value)
        {
            var b = new Button { Content = text, Style = (Style)Application.Current.FindResource(style), Margin = new Thickness(8, 0, 0, 0), MinWidth = 110 };
            b.Click += (_, _) => { answer = value; window.Close(); };
            buttons.Children.Add(b);
            return b;
        }
        Add("Keep both", "PrimaryButton", ConflictPolicy.Rename).IsDefault = true;
        Add("Skip this file", "SecondaryButton", ConflictPolicy.Skip);
        Add("Cancel", "SecondaryButton", null).IsCancel = true;

        var root = new StackPanel { Margin = new Thickness(20) };
        root.Children.Add(new TextBlock { Text = "A file with this name is already in the destination. Nothing will be replaced.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) });
        root.Children.Add(sides); root.Children.Add(verdict); root.Children.Add(always); root.Children.Add(buttons);
        window.Content = root;
        window.Loaded += async (_, _) =>
        {
            try
            {
                var same = await Task.Run(() => SameContent(incoming, existing, cts.Token), cts.Token);
                verdict.Text = same ? "The two files are identical." : "The two files are different.";
            }
            catch (OperationCanceledException) { }
            catch (Exception) { verdict.Text = "The contents could not be compared."; }
        };
        window.ShowDialog();
        cts.Cancel();
        return (answer, answer != null && always.IsChecked == true);
    }

    private static bool SameContent(string a, string b, CancellationToken ct)
    {
        static FileStream Open(string p) => new(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
        using var x = Open(a); using var y = Open(b);
        if (x.Length != y.Length) return false;
        var p = new byte[1 << 20]; var q = new byte[1 << 20];
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int n = x.ReadAtLeast(p, p.Length, false), m = y.ReadAtLeast(q, q.Length, false);
            if (n != m || !p.AsSpan(0, n).SequenceEqual(q.AsSpan(0, m))) return false;
            if (n == 0) return true;
        }
    }
}
