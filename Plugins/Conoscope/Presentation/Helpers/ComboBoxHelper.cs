using System;
using System.Windows.Controls;

namespace Conoscope.Presentation.Helpers
{
    internal static class ComboBoxHelper
    {
        public static TEnum GetSelectedEnumByTag<TEnum>(ComboBox? comboBox, TEnum fallback)
            where TEnum : struct, Enum
        {
            if (comboBox?.SelectedItem is ComboBoxItem item
                && item.Tag?.ToString() is string enumTag
                && Enum.TryParse(enumTag, out TEnum value))
            {
                return value;
            }

            return fallback;
        }
    }
}
