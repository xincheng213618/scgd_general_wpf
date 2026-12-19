using ColorVision.ImageEditor.Cie;
using System.Globalization;

namespace ColorVision.UI.Tests;

public sealed class CieAnalysisCsvTests
{
    [Fact]
    public void ExportQuotesAndProtectsTextWhileKeepingInvariantCoordinates()
    {
        var settings = new CieAnalysisSettings();
        var sample = new CieAnalysisSample(Guid.NewGuid(), "=sample, \"A\"\r\nsecond", "+group", "@source",
            new CieXyz(0.1, 2, 3), CieSampleBasis.Absolute);
        var row = new CieAnalysisRow(sample, null, settings);
        CultureInfo previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            string csv = CieAnalysisIO.ExportSamples([row]);
            string record = csv[(csv.IndexOf('\n') + 1)..];
            Assert.StartsWith("\"'=sample, \"\"A\"\"\r\nsecond\",\"XYZ\",\"0.10000000000000001\",\"2\",\"3\",\"'+group\",\"'@source\",\"Absolute\",", record);

            CieAnalysisSample imported = Assert.Single(CieAnalysisIO.ImportSamples(csv, settings));
            Assert.Equal(sample with { Id = imported.Id }, imported);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData("\r\n")]
    [InlineData("\r")]
    [InlineData("\n")]
    public void PastedTsvHandlesTrimmedHeaderAndMultilineName(string newline)
    {
        string text = $"\uFEFF Name \tx\ty\tY{newline}\"first\r\nsecond\"\t0.31\t0.33\t75{newline}\t \t\t{newline}";
        CieAnalysisSample sample = Assert.Single(CieAnalysisIO.ImportSamples(text, new CieAnalysisSettings()));

        Assert.Equal("first\r\nsecond", sample.Name);
        Assert.Equal(CieAnalysisMath.XyYToXyz(0.31, 0.33, 75), sample.Xyz);
    }

    [Fact]
    public void LargeBatchPreservesAllSamplesAndReferenceAcrossSessionRoundTrip()
    {
        string csv = "Name,X,Y,Z\n" + string.Concat(Enumerable.Range(1, 5_001).Select(i => $"S{i},1,2,3\n"));
        var settings = new CieAnalysisSettings();
        var samples = CieAnalysisIO.ImportSamples(csv, settings);
        Assert.Equal(5_001, samples.Count);
        Assert.Equal("S5001", samples[^1].Name);
        var session = new CieAnalysisSession { Settings = settings, Samples = [.. samples], ReferenceId = samples[^1].Id };

        var loaded = CieAnalysisIO.LoadSession(CieAnalysisIO.SaveSession(session));
        Assert.Equal(session.ReferenceId, loaded.ReferenceId);
        Assert.Equal(session.Samples, loaded.Samples);
        var error = Assert.Throws<ArgumentException>(() => CieAnalysisIO.ImportSamples(csv + "bad,invalid,2,3", settings));
        Assert.Contains("第 5003 行", error.Message);
    }

    [Fact]
    public void DuplicateHeaderAfterTrimmingIsStillRejected()
    {
        const string csv = "Name,X, X ,Y,Z\r\nsample,1,2,3,4";
        Assert.Equal("表头包含重复列名。", Assert.Throws<ArgumentException>(
            () => CieAnalysisIO.ImportSamples(csv, new CieAnalysisSettings())).Message);
    }
}
