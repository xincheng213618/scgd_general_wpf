using cvColorVision;
using Spectrum.Data;
using Spectrum.Models;
using System.IO;
using EngineResult = ColorVision.Engine.Services.Devices.Spectrum.Views.ViewResultSpectrum;

namespace Spectrum.Tests;

[Collection("LocalSpectrumDriver")]
public sealed class SpectrumBlueLightTests
{
    [Theory]
    [InlineData(380f, .1f)]
    [InlineData(400f, .1f)]
    [InlineData(380f, 1f)]
    [InlineData(400f, 1f)]
    public void NewResultsUseFixedWavelengthsOnBothClients(float start, float interval)
    {
        var data = Peak470(start, interval);
        var plugin = new ViewResultSpectrum(new SprectrumModel { ColorParam = data });
        var engine = new EngineResult(data);
        Assert.Equal(0.78d.ToString(), plugin.Blue);
        Assert.Equal(plugin.Blue, engine.Blue);
        Assert.False(plugin.UsesLegacyBlueRatio);
        Assert.DoesNotContain("%", plugin.Blue);
    }

    [Fact]
    public void FixedBandsIncludeEndpointsAndExcludeNegativeAndUnavailableSamples()
    {
        float[] values = new float[103];
        foreach (int nm in new[] { 399, 400, 415, 455, 500, 501 }) values[nm - 399] = 1;
        values[445 - 399] = -10;
        values[430 - 399] = float.NaN;
        values[490 - 399] = float.PositiveInfinity;
        Assert.Equal(50, SpectrumBlueLight.CalculatePercent(values, 399, 1));
        Assert.Equal(0, SpectrumBlueLight.CalculatePercent([1, 2], 501, 1));
        Assert.Equal(0, SpectrumBlueLight.CalculatePercent([0, 0], 420, 1));
        Assert.Equal(100, SpectrumBlueLight.CalculatePercent([1, 2], 420, 1));
        Assert.Equal(0, SpectrumBlueLight.CalculatePercent(values, 399, 0));
    }

    [Fact]
    public void OldDatabaseKeepsItsHistoricalBandAndOriginalJsonAfterUpgrade()
    {
        using var fixture = new SpectrumHistoryFixture();
        var manager = fixture.Manager;
        var original = new SprectrumModel { ColorParam = Peak470(400, 0.1f) };
        string payload = original.ColorParamJson;
        int oldId;
        using (var db = fixture.OpenDatabase())
        {
            oldId = db.Insertable(original).ExecuteReturnIdentity();
            db.Ado.ExecuteCommand("ALTER TABLE Sprectrum DROP COLUMN BlueRatioVersion");
        }

        // Force the normal first-open schema check against the older table in this temporary database.
        string path = ViewResultManager.SqliteDbPath;
        ViewResultManager.SqliteDbPath = Path.ChangeExtension(path, ".alternate");
        ViewResultManager.SqliteDbPath = path;
        manager.Query();
        var legacy = Assert.Single(manager.ViewResluts);
        Assert.True(legacy.UsesLegacyBlueRatio);
        Assert.Equal(82.06d.ToString(), legacy.Blue);
        var measured = manager.SaveMeasurement(new() { ColorParam = original.ColorParam }, null, null, new());
        Assert.Equal(0.78d.ToString(), measured.Blue);
        manager.Query();
        Assert.True(manager.ViewResluts.Single(row => row.Id == oldId).UsesLegacyBlueRatio);
        Assert.Equal(legacy.Blue, manager.ViewResluts.Single(row => row.Id == oldId).Blue);
        Assert.False(manager.ViewResluts.Single(row => row.Id == measured.Id).UsesLegacyBlueRatio);
        Assert.Equal(measured.Blue, manager.ViewResluts.Single(row => row.Id == measured.Id).Blue);
        using var reopened = fixture.OpenDatabase();
        var stored = reopened.Queryable<SprectrumModel>().OrderBy(row => row.Id).ToList();
        Assert.Null(stored[0].BlueRatioVersion);
        Assert.Equal(payload, stored[0].ColorParamJson);
        Assert.Equal(SpectrumBlueLight.FixedBandVersion, stored[1].BlueRatioVersion);
    }

    private static COLOR_PARA Peak470(float start, float interval) => new()
    {
        fSpect1 = start,
        fSpect2 = 780,
        fInterval = interval,
        fRi = new float[15],
        fPL = Enumerable.Range(0, (int)Math.Round((780 - start) / interval) + 1)
            .Select(i => (float)Math.Exp(-.5 * Math.Pow((start + i * interval - 470) / 6d, 2))).ToArray()
    };
}
