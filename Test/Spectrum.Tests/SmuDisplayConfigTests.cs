using Spectrum.Configs;

namespace Spectrum.Tests;

public sealed class SmuDisplayConfigTests
{
    [Fact]
    public void ReadingBelongsToTheCapturedChannelAndDoesNotReplaceEditedInputs()
    {
        var display = new SmuDisplayConfig { IsChannelA = true, MeasureVal = 2.5, LimitVal = 30 };
        var point = display.GetMeasurementPoint();
        display.IsChannelA = false;
        Assert.NotEqual(point, display.GetMeasurementPoint());
        display.ApplyReading(point.IsChannelA, new(3.4f, 12));
        Assert.Equal(12, display.AI);
        Assert.Null(display.BV);
        Assert.Null(display.I);

        var config = new MainWindowConfig { EqeEnabled = true };
        config.ApplySmuReading(config.Electrical, new(3.4f, 12));
        Assert.Equal(12, config.EqeCurrentMA);
        var requested = config.Electrical;
        config.EqeCurrentMA = 28;
        config.ApplySmuReading(requested, new(6, 20));
        Assert.Equal(28, config.EqeCurrentMA);
        Assert.Equal(3.4f, config.EqeVoltage);
    }


    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SourceModesKeepSeparateSettingsForEachChannel(bool channelA)
    {
        var config = new SmuDisplayConfig { IsChannelA = channelA };
        Assert.Equal(5, config.MeasureVal);
        Assert.Equal(100, config.LimitVal);
        config.MeasureVal = 2.5;
        config.LimitVal = 40;

        config.IsSourceV = false;
        Assert.Equal(100, config.MeasureVal);
        Assert.Equal(5, config.LimitVal);
        config.MeasureVal = 30;
        config.LimitVal = 3.5;

        config.IsChannelA = !channelA;
        Assert.Equal(100, config.MeasureVal);
        Assert.Equal(5, config.LimitVal);
        config.IsSourceV = true;
        Assert.Equal(5, config.MeasureVal);
        Assert.Equal(100, config.LimitVal);

        config.IsChannelA = channelA;
        Assert.Equal(2.5, config.MeasureVal);
        Assert.Equal(40, config.LimitVal);
        config.IsSourceV = false;
        Assert.Equal(30, config.MeasureVal);
        Assert.Equal(3.5, config.LimitVal);
    }

    [Fact]
    public void ClearReadingsKeepsSourceSettingsAndClearsBothChannels()
    {
        var config = new SmuDisplayConfig
        {
            AMeasureVal = 2.5, ALimitVal = 40, AV = 2.4, AI = 12,
            BMeasureVal = 3.5, BLimitVal = 50, BV = 3.4, BI = 20
        };

        config.ClearOutput();
        Assert.Null(config.V);
        Assert.Null(config.I);
        config.IsChannelA = false;
        Assert.Equal(3.4, config.V);
        Assert.Equal(20, config.I);

        config.AV = 2.4;
        config.AI = 12;
        config.ClearReadings();

        Assert.Null(config.V);
        Assert.Null(config.I);
        Assert.Equal(3.5, config.MeasureVal);
        Assert.Equal(50, config.LimitVal);
        config.IsChannelA = true;
        Assert.Null(config.V);
        Assert.Null(config.I);
        Assert.Equal(2.5, config.MeasureVal);
        Assert.Equal(40, config.LimitVal);
    }

    [Fact]
    public void SwitchingSourceModeUpdatesDisplayedValuesWithoutClearingReadings()
    {
        var config = new SmuDisplayConfig { V = 2.4, I = 12 };
        var notified = new List<string?>();
        config.PropertyChanged += (_, args) => notified.Add(args.PropertyName);

        config.IsSourceV = false;

        Assert.Contains(nameof(SmuDisplayConfig.MeasureVal), notified);
        Assert.Contains(nameof(SmuDisplayConfig.LimitVal), notified);
        Assert.Equal(2.4, config.V);
        Assert.Equal(12, config.I);
    }
}
