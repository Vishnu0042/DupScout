using System.Globalization;
using System.Windows.Data;
using DupScout.App.Controls;
using DupScout.App.Results.Logic;

namespace DupScout.App.Results;

/// <summary>BadgeKind (pure logic) to the design system's Severity (Badge.Kind).</summary>
public sealed class BadgeKindConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is BadgeKind k ? (Severity)(int)k : Severity.Neutral;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
