#pragma warning disable CA1707

using System.Windows.Media;
using EngineWavelengthToColor = global::ColorVision.Engine.Services.Devices.Spectrum.Views.WavelengthToColor;
using PluginWavelengthToColor = global::Spectrum.WavelengthToColor;

namespace Spectrum.Tests;

public class SpectrumAlgorithmParityTests
{
    [Theory]
    [InlineData(420)]
    [InlineData(490)]
    [InlineData(510)]
    [InlineData(580)]
    [InlineData(700)]
    [InlineData(double.NaN)]
    public void WavelengthToColor_PublicContractIsEquivalent(double wavelength)
    {
        Color engineColor = EngineWavelengthToColor.Convert(wavelength);
        Color pluginColor = PluginWavelengthToColor.Convert(wavelength);
        SolidColorBrush engineBrush = EngineWavelengthToColor.ToBrush(wavelength);
        SolidColorBrush pluginBrush = PluginWavelengthToColor.ToBrush(wavelength);

        Assert.Equal(engineColor, pluginColor);
        Assert.Equal(EngineWavelengthToColor.ToHex(wavelength), PluginWavelengthToColor.ToHex(wavelength));
        Assert.Equal(engineColor, engineBrush.Color);
        Assert.Equal(pluginColor, pluginBrush.Color);
        Assert.Equal(engineBrush.Color, pluginBrush.Color);
        Assert.True(engineBrush.IsFrozen);
        Assert.True(pluginBrush.IsFrozen);
    }

    // Captured from both implementations at local develop 0a52af3c1. These lock current
    // behavior for future deduplication; they are not claims of normative CIE accuracy.
    [Theory]
    [InlineData(379, 0x00FFFFFFu, "#FFFFFF")]
    [InlineData(380, 0xFF610061u, "#610061")]
    [InlineData(440, 0xFF0000FFu, "#0000FF")]
    [InlineData(555, 0xFFB3FF00u, "#B3FF00")]
    [InlineData(645, 0xFFFF0000u, "#FF0000")]
    [InlineData(780, 0xFF610000u, "#610000")]
    [InlineData(781, 0x00FFFFFFu, "#FFFFFF")]
    [InlineData(double.NaN, 0x00FFFFFFu, "#FFFFFF")]
    public void WavelengthToColor_CurrentGoldenValuesRemainStable(double wavelength, uint expectedArgb, string expectedHex)
    {
        Color engineColor = EngineWavelengthToColor.Convert(wavelength);
        Color pluginColor = PluginWavelengthToColor.Convert(wavelength);

        Assert.Equal(expectedArgb, PackArgb(engineColor));
        Assert.Equal(expectedArgb, PackArgb(pluginColor));
        Assert.Equal(expectedHex, EngineWavelengthToColor.ToHex(wavelength));
        Assert.Equal(expectedHex, PluginWavelengthToColor.ToHex(wavelength));
    }

    private static uint PackArgb(Color color) =>
        ((uint)color.A << 24) | ((uint)color.R << 16) | ((uint)color.G << 8) | color.B;
}
