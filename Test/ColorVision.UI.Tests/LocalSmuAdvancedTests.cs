using ColorVision.Engine.Services.Devices.SMU.Local;
using cvColorVision;
using SqlSugar;

namespace ColorVision.UI.Tests;

public sealed class LocalSmuAdvancedTests
{
    [Theory]
    [InlineData(true, 3.2, 100, 6, 0.1)]
    [InlineData(false, 350, 3.2, 1, 6)]
    public void Keithley2604BPulseSuggestionChangesRangesWithoutChangingTheRequestedOutput(bool voltageSource, double peak,
        double limit, double sourceRange, double measureRange)
    {
        var settings = new LocalSmuSettings { Waveform = SmuWaveform.Pulse, IsSourceV = voltageSource,
            SourceValue = peak, Limit = limit, FilterCount = 0, PulseWidth = 0.76, PulsePeriod = 16.67,
            PulseMeasureDelay = 0.3, Nplc = 0.01 };

        settings.ApplyKeithley2604BPulseSettings();

        Assert.Equal(sourceRange, settings.SourceRange);
        Assert.Equal(measureRange, settings.MeasureRange);
        Assert.Equal(peak, settings.SourceValue);
        Assert.Equal(limit, settings.Limit);
        Assert.Equal(0.76, settings.PulseWidth);
        Assert.Equal(16.67, settings.PulsePeriod);
        Assert.Equal(0.3, settings.PulseMeasureDelay);
        Assert.Equal(SmuAutoZero.Off, settings.AutoZero);
        Assert.Equal(1, settings.FilterCount);
        settings.Validate(Pss_Type.Keithley_2600, true);
    }

    [Fact]
    public void LegacyDatabaseQueriesDoNotRequireNewColumns()
    {
        using var db=new SqlSugarClient(new ConnectionConfig { ConnectionString="Server=127.0.0.1;Database=offline;User ID=offline;Password=offline;",DbType=DbType.MySql,IsAutoCloseConnection=true });
        Assert.DoesNotContain("local_details",db.Queryable<ColorVision.Engine.Services.Devices.SMU.Dao.SMUResultModel>().ToSql().Key,StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("local_details",db.Queryable<ColorVision.Engine.Services.Devices.SMU.Dao.SmuScanModel>().ToSql().Key,StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("local_details",db.Insertable(new ColorVision.Engine.Services.Devices.SMU.Dao.SMUResultModel { LocalDetails="{}" }).ToSql().Key,StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("local_details",db.Insertable(new ColorVision.Engine.Services.Devices.SMU.Dao.SmuScanModel { LocalDetails="{}" }).ToSql().Key,StringComparison.OrdinalIgnoreCase);
    }
}
