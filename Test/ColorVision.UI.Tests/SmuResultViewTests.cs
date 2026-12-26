using ColorVision.Engine.Services.Devices.SMU.Dao;
using ColorVision.Engine.Services.Devices.SMU.Local;
using ColorVision.Engine.Services.Devices.SMU.Views;
using Newtonsoft.Json;
using System.Globalization;
using System.IO;

namespace ColorVision.UI.Tests;

public sealed class SmuResultViewTests
{
    [Fact]
    public void CsvKeepsMilliampsAndNativeResistanceAcrossPointAndScanResults()
    {
        ViewResultSMU scan = new(MeasurementType.Voltage, 5, [1.9, 2], [0.012, 0.02]);
        ViewResultSMU point = new(new SMUResultModel
        {
            IsSourceV = true, VResult = 1.9f, IResult = 12,
            LocalDetails = JsonConvert.SerializeObject(new LocalSmuDetails(new LocalSmuSettings { Measurement = SmuMeasurement.Resistance }, [1.9], [123.456], [0], "test"))
        });
        string path = Path.GetTempFileName();
        CultureInfo previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            ViewSMU.ExportToCsv([point, scan], path);
            string[] lines = File.ReadAllLines(path);
            Assert.Contains("电流(mA)", lines[0]);
            Assert.Equal(4, lines.Length);
            Assert.Equal("12", lines[1].Split(',')[12]);
            Assert.Equal("12", lines[2].Split(',')[12]);
            Assert.Equal("123.456", lines[1].Split(',')[13]);
            Assert.All(lines, line => Assert.Equal(15, line.Split(',').Length));
        }
        finally { CultureInfo.CurrentCulture = previous; File.Delete(path); }
    }
}
