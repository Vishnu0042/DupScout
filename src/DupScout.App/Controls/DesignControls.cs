using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace DupScout.App.Controls;

/// <summary>Semantic colour of a badge or info bar. Colours come from the Fluent theme, so Light, Dark and high contrast all work.</summary>
public enum Severity { Neutral, Info, Success, Caution, Danger, Accent }

/// <summary>Small status pill: optional glyph (Segoe Fluent Icons) plus text. Use Kind for the meaning, never for decoration.</summary>
public class Badge : ContentControl
{
    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(nameof(Kind), typeof(Severity), typeof(Badge), new PropertyMetadata(Severity.Neutral));
    public static readonly DependencyProperty GlyphProperty = DependencyProperty.Register(nameof(Glyph), typeof(string), typeof(Badge), new PropertyMetadata(""));
    static Badge() => FocusableProperty.OverrideMetadata(typeof(Badge), new FrameworkPropertyMetadata(false));
    public Severity Kind { get => (Severity)GetValue(KindProperty); set => SetValue(KindProperty, value); }
    public string Glyph { get => (string)GetValue(GlyphProperty); set => SetValue(GlyphProperty, value); }
}

/// <summary>Inline message bar (info / success / warning / error) with an optional action and a close button.</summary>
public class InfoBarControl : Control
{
    public static readonly DependencyProperty SeverityProperty = DependencyProperty.Register(nameof(Severity), typeof(Severity), typeof(InfoBarControl), new PropertyMetadata(Severity.Info, (d, _) => ((InfoBarControl)d).UpdateGlyph()));
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(nameof(Title), typeof(string), typeof(InfoBarControl), new PropertyMetadata(""));
    public static readonly DependencyProperty MessageProperty = DependencyProperty.Register(nameof(Message), typeof(string), typeof(InfoBarControl), new PropertyMetadata(""));
    public static readonly DependencyProperty GlyphProperty = DependencyProperty.Register(nameof(Glyph), typeof(string), typeof(InfoBarControl), new PropertyMetadata(""));
    public static readonly DependencyProperty IsClosableProperty = DependencyProperty.Register(nameof(IsClosable), typeof(bool), typeof(InfoBarControl), new PropertyMetadata(false));
    public static readonly DependencyProperty IsOpenProperty = DependencyProperty.Register(nameof(IsOpen), typeof(bool), typeof(InfoBarControl), new PropertyMetadata(true));
    public static readonly DependencyProperty ActionContentProperty = DependencyProperty.Register(nameof(ActionContent), typeof(object), typeof(InfoBarControl));

    static InfoBarControl() => FocusableProperty.OverrideMetadata(typeof(InfoBarControl), new FrameworkPropertyMetadata(false));
    public InfoBarControl() => UpdateGlyph();

    public Severity Severity { get => (Severity)GetValue(SeverityProperty); set => SetValue(SeverityProperty, value); }
    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string Message { get => (string)GetValue(MessageProperty); set => SetValue(MessageProperty, value); }
    public string Glyph { get => (string)GetValue(GlyphProperty); set => SetValue(GlyphProperty, value); }
    public bool IsClosable { get => (bool)GetValue(IsClosableProperty); set => SetValue(IsClosableProperty, value); }
    public bool IsOpen { get => (bool)GetValue(IsOpenProperty); set => SetValue(IsOpenProperty, value); }
    public object? ActionContent { get => GetValue(ActionContentProperty); set => SetValue(ActionContentProperty, value); }
    public event EventHandler? Closed;

    private void UpdateGlyph() => Glyph = GlyphFor(Severity);
    public static string GlyphFor(Severity s) => s switch
    {
        Severity.Success => "", Severity.Caution => "", Severity.Danger => "", Severity.Accent => "", _ => "",
    };

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_Close") is ButtonBase b) b.Click += (_, _) => { IsOpen = false; Closed?.Invoke(this, EventArgs.Empty); };
    }
}

/// <summary>Centred "nothing here yet" block: round glyph, title, hint and an optional action.</summary>
public class EmptyState : Control
{
    public static readonly DependencyProperty GlyphProperty = DependencyProperty.Register(nameof(Glyph), typeof(string), typeof(EmptyState), new PropertyMetadata(""));
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(nameof(Title), typeof(string), typeof(EmptyState), new PropertyMetadata(""));
    public static readonly DependencyProperty HintProperty = DependencyProperty.Register(nameof(Hint), typeof(string), typeof(EmptyState), new PropertyMetadata(""));
    public static readonly DependencyProperty ActionContentProperty = DependencyProperty.Register(nameof(ActionContent), typeof(object), typeof(EmptyState));
    static EmptyState() => FocusableProperty.OverrideMetadata(typeof(EmptyState), new FrameworkPropertyMetadata(false));
    public string Glyph { get => (string)GetValue(GlyphProperty); set => SetValue(GlyphProperty, value); }
    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string Hint { get => (string)GetValue(HintProperty); set => SetValue(HintProperty, value); }
    public object? ActionContent { get => GetValue(ActionContentProperty); set => SetValue(ActionContentProperty, value); }

    /// <summary>The template scrolls when the window is too short; when there is nothing to scroll the wheel goes on to the page around it.</summary>
    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_Scroll") is ScrollViewer sv)
            sv.PreviewMouseWheel += (_, e) =>
            {
                if (sv.ScrollableHeight > 0 || e.Handled) return;
                e.Handled = true;
                (System.Windows.Media.VisualTreeHelper.GetParent(sv) as UIElement)?.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = UIElement.MouseWheelEvent, Source = sv });
            };
    }
}

/// <summary>Big number with a label: the building block of dashboards and result summaries.</summary>
public class StatTile : Control
{
    public static readonly DependencyProperty LabelProperty = DependencyProperty.Register(nameof(Label), typeof(string), typeof(StatTile), new PropertyMetadata(""));
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(nameof(Value), typeof(string), typeof(StatTile), new PropertyMetadata("-"));
    public static readonly DependencyProperty CaptionProperty = DependencyProperty.Register(nameof(Caption), typeof(string), typeof(StatTile), new PropertyMetadata(""));
    public static readonly DependencyProperty GlyphProperty = DependencyProperty.Register(nameof(Glyph), typeof(string), typeof(StatTile), new PropertyMetadata(""));
    public static readonly DependencyProperty IsAccentProperty = DependencyProperty.Register(nameof(IsAccent), typeof(bool), typeof(StatTile), new PropertyMetadata(false));
    static StatTile() => FocusableProperty.OverrideMetadata(typeof(StatTile), new FrameworkPropertyMetadata(false));
    public string Label { get => (string)GetValue(LabelProperty); set => SetValue(LabelProperty, value); }
    public string Value { get => (string)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public string Caption { get => (string)GetValue(CaptionProperty); set => SetValue(CaptionProperty, value); }
    public string Glyph { get => (string)GetValue(GlyphProperty); set => SetValue(GlyphProperty, value); }
    public bool IsAccent { get => (bool)GetValue(IsAccentProperty); set => SetValue(IsAccentProperty, value); }
}

/// <summary>Page header: title + one-line description on the left, page actions on the right.</summary>
public class PageHeader : Control
{
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(nameof(Title), typeof(string), typeof(PageHeader), new PropertyMetadata(""));
    public static readonly DependencyProperty DescriptionProperty = DependencyProperty.Register(nameof(Description), typeof(string), typeof(PageHeader), new PropertyMetadata(""));
    public static readonly DependencyProperty ActionsProperty = DependencyProperty.Register(nameof(Actions), typeof(object), typeof(PageHeader));
    static PageHeader() => FocusableProperty.OverrideMetadata(typeof(PageHeader), new FrameworkPropertyMetadata(false));
    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string Description { get => (string)GetValue(DescriptionProperty); set => SetValue(DescriptionProperty, value); }
    public object? Actions { get => GetValue(ActionsProperty); set => SetValue(ActionsProperty, value); }
}

/// <summary>Section header inside a page (smaller than a page header, same shape).</summary>
public class SectionHeader : Control
{
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(nameof(Title), typeof(string), typeof(SectionHeader), new PropertyMetadata(""));
    public static readonly DependencyProperty DescriptionProperty = DependencyProperty.Register(nameof(Description), typeof(string), typeof(SectionHeader), new PropertyMetadata(""));
    public static readonly DependencyProperty ActionsProperty = DependencyProperty.Register(nameof(Actions), typeof(object), typeof(SectionHeader));
    static SectionHeader() => FocusableProperty.OverrideMetadata(typeof(SectionHeader), new FrameworkPropertyMetadata(false));
    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string Description { get => (string)GetValue(DescriptionProperty); set => SetValue(DescriptionProperty, value); }
    public object? Actions { get => GetValue(ActionsProperty); set => SetValue(ActionsProperty, value); }
}

/// <summary>Windows 11 Settings style row: icon, title, description and a trailing control (the Content). Put rows inside a SettingGroup.</summary>
public class SettingRow : ContentControl
{
    public static readonly DependencyProperty GlyphProperty = DependencyProperty.Register(nameof(Glyph), typeof(string), typeof(SettingRow), new PropertyMetadata(""));
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(nameof(Title), typeof(string), typeof(SettingRow), new PropertyMetadata(""));
    public static readonly DependencyProperty DescriptionProperty = DependencyProperty.Register(nameof(Description), typeof(string), typeof(SettingRow), new PropertyMetadata(""));
    public static readonly DependencyProperty ShowDividerProperty = DependencyProperty.Register(nameof(ShowDivider), typeof(bool), typeof(SettingRow), new PropertyMetadata(true));
    static SettingRow() => FocusableProperty.OverrideMetadata(typeof(SettingRow), new FrameworkPropertyMetadata(false));
    /// <summary>False for the last row of a group (no line under it).</summary>
    public bool ShowDivider { get => (bool)GetValue(ShowDividerProperty); set => SetValue(ShowDividerProperty, value); }
    public string Glyph { get => (string)GetValue(GlyphProperty); set => SetValue(GlyphProperty, value); }
    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string Description { get => (string)GetValue(DescriptionProperty); set => SetValue(DescriptionProperty, value); }
}

/// <summary>Search field with a magnifier glyph, placeholder text and a clear button. Escape also clears it.</summary>
public class SearchBox : TextBox
{
    public static readonly DependencyProperty PlaceholderProperty = DependencyProperty.Register(nameof(Placeholder), typeof(string), typeof(SearchBox), new PropertyMetadata("Search"));
    public string Placeholder { get => (string)GetValue(PlaceholderProperty); set => SetValue(PlaceholderProperty, value); }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_Clear") is ButtonBase b) b.Click += (_, _) => { Clear(); Focus(); };
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && Text.Length > 0) { Clear(); e.Handled = true; return; }
        base.OnKeyDown(e);
    }
}

/// <summary>Placeholder block that pulses while content loads.</summary>
public class Skeleton : Control
{
    static Skeleton() => FocusableProperty.OverrideMetadata(typeof(Skeleton), new FrameworkPropertyMetadata(false));

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("B") is not UIElement block) return;
        if (DupScout.App.Services.Motion.Enabled)
            block.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0.45, 1, TimeSpan.FromMilliseconds(900)) { AutoReverse = true, RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever });
        else
        {
            block.BeginAnimation(OpacityProperty, null);
            block.Opacity = 0.7;      // reduced motion: a still placeholder
        }
    }
}

/// <summary>Indeterminate spinning arc (progress ring) in the accent colour.</summary>
public class Spinner : Control
{
    static Spinner() => FocusableProperty.OverrideMetadata(typeof(Spinner), new FrameworkPropertyMetadata(false));
}

/// <summary>
/// Lays children out in equal-width columns: as many as fit with at least <see cref="MinItemWidth"/> each (never more than <see cref="MaxColumns"/>), so cards fill the row
/// instead of leaving a gap on the right like a WrapPanel of fixed-width cards does. Rows are as high as their tallest child.
/// </summary>
public class ResponsiveGrid : Panel
{
    public static readonly DependencyProperty MinItemWidthProperty = DependencyProperty.Register(nameof(MinItemWidth), typeof(double), typeof(ResponsiveGrid),
        new FrameworkPropertyMetadata(260.0, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange));
    public static readonly DependencyProperty MaxColumnsProperty = DependencyProperty.Register(nameof(MaxColumns), typeof(int), typeof(ResponsiveGrid),
        new FrameworkPropertyMetadata(4, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange));
    public double MinItemWidth { get => (double)GetValue(MinItemWidthProperty); set => SetValue(MinItemWidthProperty, value); }
    public int MaxColumns { get => (int)GetValue(MaxColumnsProperty); set => SetValue(MaxColumnsProperty, value); }

    private int ColumnsFor(double width)
    {
        if (double.IsInfinity(width) || width <= 0) return Math.Max(1, MaxColumns);
        return Math.Clamp((int)(width / Math.Max(1, MinItemWidth)), 1, Math.Max(1, MaxColumns));
    }

    protected override Size MeasureOverride(Size available)
    {
        int cols = ColumnsFor(available.Width);
        double cellW = double.IsInfinity(available.Width) ? MinItemWidth : available.Width / cols;
        double total = 0, rowH = 0; int i = 0;
        foreach (UIElement child in InternalChildren)
        {
            child.Measure(new Size(cellW, double.PositiveInfinity));
            rowH = Math.Max(rowH, child.DesiredSize.Height);
            if (++i % cols == 0) { total += rowH; rowH = 0; }
        }
        total += rowH;
        return new Size(double.IsInfinity(available.Width) ? cellW * Math.Min(cols, Math.Max(1, InternalChildren.Count)) : available.Width, total);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        int cols = ColumnsFor(finalSize.Width);
        double cellW = finalSize.Width / cols;
        double y = 0;
        var children = InternalChildren.Cast<UIElement>().ToList();
        for (int start = 0; start < children.Count; start += cols)
        {
            double rowH = 0;
            for (int k = start; k < Math.Min(children.Count, start + cols); k++) rowH = Math.Max(rowH, children[k].DesiredSize.Height);
            for (int k = start; k < Math.Min(children.Count, start + cols); k++)
                children[k].Arrange(new Rect((k - start) * cellW, y, cellW, rowH));
            y += rowH;
        }
        return finalSize;
    }
}
