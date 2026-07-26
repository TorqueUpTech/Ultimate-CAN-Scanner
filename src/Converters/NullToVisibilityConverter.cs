using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace IxxatCanTool.Converters;

/// <summary>Visible when the bound value is non-null, Collapsed when null (one-way). Used to hide a
/// scope readout until its field is chosen.</summary>
public sealed class NullToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is null ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
