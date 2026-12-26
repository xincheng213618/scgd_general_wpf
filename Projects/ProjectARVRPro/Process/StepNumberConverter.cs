using System.Globalization;
using System.Windows.Data;

namespace ProjectARVRPro.Process
{
    public sealed class StepNumberConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is not int number || number < 0) return string.Empty;
            return parameter is "Count" ? FormatCount(number) : (number + 1).ToString("D2", culture);
        }

        internal static string FormatCount(int count) => count == 1 ? DisplayText.Get("1 步")
            : string.Format(CultureInfo.CurrentCulture, DisplayText.Get("流程组步骤数"), count);

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }
}
