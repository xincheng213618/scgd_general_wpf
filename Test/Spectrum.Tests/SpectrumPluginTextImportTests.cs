using Spectrum.Calibration.Correction;
using System.Globalization;
using System.Reflection;

namespace Spectrum.Tests;

public sealed class SpectrumPluginTextImportTests
{
    private static readonly Func<string, List<(double Wavelength, double Value)>> Parse =
        typeof(SpectrumResultCorrectionWindow)
            .GetMethod("ParseSpectrumText", BindingFlags.NonPublic | BindingFlags.Static)!
            .CreateDelegate<Func<string, List<(double Wavelength, double Value)>>>();

    [Theory]
    [InlineData("en-US", " \uFEFF380\t\t1.5\r 381; 2.5 \r\n382,3.5\n383 4.5 ")]
    [InlineData("de-DE", " \uFEFF380\t\t1,5\r 381; 2,5 \r\n382,3.5\n383 4.5 ")]
    public void ParsesMixedLineEndingsAndTheExistingDelimiterPrecedence(string cultureName, string text)
    {
        CultureInfo original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(cultureName);

            Assert.Equal([(380d, 1.5d), (381d, 2.5d), (382d, 3.5d), (383d, 4.5d)], Parse(text));
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Theory]
    [InlineData("\r\n380;1\r \r\n381;NaN\n", "第 4 行必须包含有效的波长和值两列。")]
    [InlineData("380;1;  ; 2\r381;2", "第 1 行必须包含有效的波长和值两列。")]
    [InlineData("380;1\u2028381;2", "第 1 行必须包含有效的波长和值两列。")]
    [InlineData("380;1\n381;-2", "第 2 行的光谱值不能为负数。")]
    [InlineData("380;1\r\n380;2", "标准光谱波长必须严格递增。")]
    public void PreservesValidationAndPhysicalLineNumbers(string text, string expected)
    {
        FormatException failure = Assert.Throws<FormatException>(() => Parse(text));

        Assert.Equal(expected, failure.Message);
    }
}
