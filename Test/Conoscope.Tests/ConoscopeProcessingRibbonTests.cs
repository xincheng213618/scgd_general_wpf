using Conoscope.Core;
using Conoscope.Presentation.Ribbon;
using System.Globalization;

namespace Conoscope.Tests;

public sealed class ConoscopeProcessingRibbonTests
{
    [Fact]
    public void CompactDisplayDoesNotRoundTheConfigurationOnBlurOrWhenEditingAnotherField()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            var config = new ConoscopeConfig
            {
                FilterType = ImageFilterType.Gaussian, FilterSigma = 1.234567,
                FilterSigmaColor = 18.6789, FilterSigmaSpace = 19.23456
            };
            int saved = 0;
            using var ribbon = new ConoscopeProcessingRibbonState(config, () => saved++);
            Assert.Equal("1,2", ribbon.FilterSigma);
            ribbon.FilterSigma = ribbon.FilterSigma;
            ribbon.FilterSigma = "NaN";
            ribbon.FilterSigma = "Infinity";
            ribbon.FilterSigma = " ";
            Assert.Equal(1.234567, config.FilterSigma);
            Assert.Equal(0, saved);

            ribbon.FilterKernelSize = "10";
            Assert.Equal(11, config.FilterKernelSize);
            Assert.Equal(1.234567, config.FilterSigma);
            ribbon.FilterSigma = "2,3456";
            Assert.Equal(2.3456, config.FilterSigma);
            ribbon.FilterType = ImageFilterType.Bilateral;
            ribbon.FilterD = "9";
            ribbon.FilterD = "1e120";
            ribbon.FilterSigmaColor = ribbon.FilterSigmaColor;
            ribbon.FilterSigmaSpace = ribbon.FilterSigmaSpace;
            Assert.Equal(9, config.FilterD);
            Assert.Equal(18.6789, config.FilterSigmaColor);
            Assert.Equal(19.23456, config.FilterSigmaSpace);
            ribbon.FilterSigmaColor = "14.0234";
            Assert.Equal(14.0234, config.FilterSigmaColor);
            Assert.Equal(19.23456, config.FilterSigmaSpace);
            Assert.Equal(5, saved);
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    [Theory]
    [InlineData(ImageFilterType.LowPass, true, false, false)]
    [InlineData(ImageFilterType.MovingAverage, true, false, false)]
    [InlineData(ImageFilterType.Median, true, false, false)]
    [InlineData(ImageFilterType.Gaussian, true, true, false)]
    [InlineData(ImageFilterType.Bilateral, false, false, true)]
    public void EnabledFilterRemembersItsTypeAndIgnoresLateHiddenEdits(ImageFilterType filter, bool kernel, bool sigma, bool bilateral)
    {
        var config = new ConoscopeConfig { FilterType = filter, FilterKernelSize = 5, FilterD = 7, FilterSigma = 3 };
        int saved = 0;
        using var ribbon = new ConoscopeProcessingRibbonState(config, () => saved++);
        Assert.Equal((kernel, sigma, bilateral), (ribbon.ShowKernel, ribbon.ShowSigma, ribbon.ShowBilateral));
        ribbon.FilterEnabled = false;
        Assert.Equal(ImageFilterType.None, config.FilterType);
        Assert.False(ribbon.ShowKernel || ribbon.ShowSigma || ribbon.ShowBilateral);
        ribbon.FilterType = ImageFilterType.LowPass;
        ribbon.FilterKernelSize = "3";
        ribbon.FilterD = "4";
        ribbon.FilterSigma = "4";
        Assert.Equal((5, 7, 3d), (config.FilterKernelSize, config.FilterD, config.FilterSigma));
        ribbon.FilterEnabled = true;
        Assert.Equal(filter, config.FilterType);
        Assert.Equal(2, saved);
    }

    [Fact]
    public void AnotherSettingsEditorNotifiesBindingsWithoutResavingAndDetachedControlsCannotWrite()
    {
        var config = new ConoscopeConfig { FilterType = ImageFilterType.None };
        int saved = 0;
        using var ribbon = new ConoscopeProcessingRibbonState(config, () => saved++);
        List<string?> changed = [];
        ribbon.PropertyChanged += (_, args) => changed.Add(args.PropertyName);
        config.FilterType = ImageFilterType.Bilateral;
        config.UsePseudoColor = false;
        Assert.True(ribbon.ShowBilateral);
        Assert.Contains(nameof(ribbon.ShowBilateral), changed);
        Assert.Contains(nameof(ribbon.UsePseudoColor), changed);
        Assert.Equal(0, saved);
        ribbon.UsePseudoColor = true;
        ribbon.PseudoColorMap = ribbon.ColorMaps.First(m => m.Value != config.PseudoColorMap).Value;
        ribbon.DustRemovalEnabled = !ribbon.DustRemovalEnabled;
        ribbon.ApplyFilterOnOpen = !ribbon.ApplyFilterOnOpen;
        Assert.Equal(4, saved);

        ribbon.Dispose();
        changed.Clear();
        config.FilterType = ImageFilterType.Gaussian;
        ribbon.FilterEnabled = false;
        ribbon.UsePseudoColor = false;
        Assert.Equal(ImageFilterType.Gaussian, config.FilterType);
        Assert.True(config.UsePseudoColor);
        Assert.Empty(changed);
        Assert.Equal(4, saved);
    }
}
