using System;
using System.Globalization;

namespace ThreeAxisControl
{
    internal static class AxisDistance
    {
        private const NumberStyles InputStyle = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;
        private const string DecimalFormat = "0.############################";

        public static decimal? ParseScale(string text)
        {
            if (!TryParsePositive(text, out decimal scale))
                return null;

            try
            {
                // The negative endpoint has the greatest magnitude of any signed pulse position.
                decimal.Multiply(scale, int.MinValue);
                return scale;
            }
            catch (OverflowException)
            {
                return null;
            }
        }

        public static string FormatMicrometers(int pulses, decimal scale) => FormatScale(pulses * scale);

        public static bool TryConvertStep(string text, decimal scale, out int pulses)
        {
            pulses = 0;
            if (scale <= 0 || !TryParsePositive(text, out decimal distance) || distance < scale)
                return false;

            decimal maximumDistance;
            try
            {
                maximumDistance = scale * int.MaxValue;
            }
            catch (OverflowException)
            {
                return false;
            }

            // Compare in distance units before dividing so very small scales cannot overflow the ratio.
            if (distance > maximumDistance)
                return false;

            decimal ratio = distance / scale;
            decimal rounded = decimal.Round(ratio, 0, MidpointRounding.AwayFromZero);
            if (rounded - ratio == 0.5m)
            {
                // Division can round a value just below a midpoint up to the tie.
                decimal remainder = distance % scale;
                if (remainder < scale - remainder)
                    rounded--;
            }

            pulses = (int)rounded;
            return true;
        }

        public static string FormatScale(decimal scale) => scale.ToString(DecimalFormat, CultureInfo.InvariantCulture);

        private static bool TryParsePositive(string text, out decimal value)
        {
            value = 0;
            if (string.IsNullOrWhiteSpace(text) || text.IndexOf('\0') >= 0)
                return false;

            string trimmed = text.Trim();
            return (decimal.TryParse(trimmed, InputStyle, CultureInfo.InvariantCulture, out value)
                || decimal.TryParse(trimmed, InputStyle, CultureInfo.CurrentCulture, out value)) && value > 0;
        }
    }
}
