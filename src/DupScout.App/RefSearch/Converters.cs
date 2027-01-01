using System.Globalization;
using System.Windows.Data;
using DupScout.App.RefSearch.Logic;
using DupScout.Core.Search;

namespace DupScout.App.RefSearch;

/// <summary>MatchClass (a group name in the results list) to the group header title.</summary>
public sealed class ClassTitleConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is MatchClass c ? RefSearchText.ClassTitle(c) : "";
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>MatchClass to the one-line plain explanation under the group header.</summary>
public sealed class ClassExplainConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is MatchClass c ? RefSearchText.ClassExplain(c) : "";
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>MatchClass to the friendly group header of the redesigned page.</summary>
public sealed class GroupTitleConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is MatchClass c ? RefSearchText.GroupTitle(c) : "";
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>MatchClass to the one-line honest description (measured vs estimate) under the group header.</summary>
public sealed class GroupBlurbConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is MatchClass c ? RefSearchText.GroupBlurb(c) : "";
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
