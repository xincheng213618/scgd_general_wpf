using Spectrum.Data;
using Spectrum.Models;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace Spectrum;

internal sealed class SpectrumExposureConverter : IMultiValueConverter
{
    private sealed record Indicator(string Text, string Symbol, string Color);
    private static readonly Indicator Unknown = new("—", "", "Transparent");

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values is not [ViewResultSpectrum { IpPercent: double ip }, double lower, double upper, _] ||
            !ViewResultManagerConfig.AreExposureThresholdsValid(lower, upper))
            return Unknown;

        // Match the main spectrometer view even when the user customizes the accent or background.
        bool dark = values[3] is Color bg && bg.R * .2126 + bg.G * .7152 + bg.B * .0722 < 128;
        if (ip > upper) return new Indicator(DisplayText.Get("过曝"), "▲", dark ? "#FF7981" : "#C52638");
        if (ip < lower) return new Indicator(DisplayText.Get("欠曝"), "▼", dark ? "#74BCFF" : "#125FC5");
        return new Indicator(DisplayText.Get("正常"), "●", dark ? "#4AD596" : "#087647");
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
