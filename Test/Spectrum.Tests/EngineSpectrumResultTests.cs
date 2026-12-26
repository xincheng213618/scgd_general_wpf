using ColorVision.Engine.Messages;
using ColorVision.Engine.Services.Devices.Spectrum;
using ColorVision.Engine.Services.Devices.Spectrum.Dao;
using ColorVision.Engine.Services.Devices.Spectrum.Views;
using ColorVision.Engine.Services.Devices.Spectrum.Local;
using ColorVision.UI;
using cvColorVision;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SqlSugar;
using System.Globalization;
using System.IO;

namespace Spectrum.Tests;

[Collection("LocalSpectrumDriver")]
public sealed class EngineSpectrumResultTests
{
    [Theory]
    [InlineData("GetDataAuto", false)]
    [InlineData("EQE.GetDataAuto", true)]
    public void ContinuousServiceResultFollowsTheNotificationWhenAnotherMeasurementHasArrived(string eventName, bool eqe)
    {
        using var db = CreateSpectrumDatabase();
        int notifiedId = db.Insertable(new SpectumResultEntity { DeviceCode = "SPECTRUM.A", IntTime = 12, DataType = eqe }).ExecuteReturnIdentity();
        db.Insertable(new SpectumResultEntity { DeviceCode = "SPECTRUM.A", IntTime = 24, DataType = eqe }).ExecuteReturnIdentity();
        db.Insertable(new SpectumResultEntity { DeviceCode = "SPECTRUM.B", IntTime = 85, DataType = !eqe }).ExecuteReturnIdentity();
        var notification = JsonConvert.DeserializeObject<MsgReturn>($$$"""
            {"EventName":"{{{eventName}}}","Code":102,"DeviceCode":"SPECTRUM.A","data":{"MasterId":{{{notifiedId}}} }}
            """)!;

        int id = Assert.IsType<int>(MQTTSpectrum.ReadServiceResultId((JObject)notification.Data));
        Assert.Equal(notifiedId, id);
        var result = MQTTSpectrum.ReadServiceResult(db, id);

        Assert.NotNull(result);
        Assert.Equal(notifiedId, result.Id);
        Assert.Equal("SPECTRUM.A", result.DeviceCode);
        Assert.Equal(12f, result.IntTime);
        Assert.Equal(eqe, result.DataType);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{}")]
    [InlineData("{\"MasterId\":0}")]
    [InlineData("{\"MasterId\":-1}")]
    [InlineData("{\"MasterId\":123456}")]
    public void ContinuousServiceNotificationWithoutAMatchingResultDoesNotSubstituteHistory(string? data)
    {
        using var db = CreateSpectrumDatabase();
        db.Insertable(new SpectumResultEntity { DeviceCode = "SPECTRUM.A", IntTime = 40 }).ExecuteReturnIdentity();

        int? id = MQTTSpectrum.ReadServiceResultId(data == null ? null : JObject.Parse(data));
        Assert.Null(id is { } resultId ? MQTTSpectrum.ReadServiceResult(db, resultId) : null);
    }

    private static SqlSugarClient CreateSpectrumDatabase()
    {
        var db = new SqlSugarClient(new ConnectionConfig
        {
            ConnectionString = "Data Source=:memory:", DbType = DbType.Sqlite,
            IsAutoCloseConnection = false, InitKeyType = InitKeyType.Attribute
        });
        db.CodeFirst.InitTables<SpectumResultEntity>();
        return db;
    }

    // Undefined SDK metrics must not become bare NaN/Infinity literals in an ORM INSERT.
    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(float.NegativeInfinity)]
    public void NonFiniteMetricsPersistAsNullWithoutChangingRawSamples(float invalid)
    {
        using var db = new SqlSugarClient(new ConnectionConfig
        {
            ConnectionString = "Data Source=:memory:", DbType = DbType.Sqlite,
            IsAutoCloseConnection = false, InitKeyType = InitKeyType.Attribute
        });
        db.CodeFirst.InitTables<SpectumResultEntity>();
        object native = new COLOR_PARA { fPL = [1, invalid, -.25f], fRi = [invalid] };
        var mappedFields = typeof(COLOR_PARA).GetFields().Where(field => field.FieldType == typeof(float)
            && typeof(SpectumResultEntity).GetProperty(field.Name)?.PropertyType == typeof(float?)).ToArray();
        foreach (var field in mappedFields) field.SetValue(native, invalid);
        var data = (COLOR_PARA)native;
        data.fy = .25f;
        var capture = new LocalSpectrumCapture
        {
            DeviceCode = "NONFINITE.SPECTRUM", IntegralTime = 100, Data = data,
            EqeData = new COLOR_PARA_EQE { dEqe = invalid, dIm = invalid, dW = invalid }
        };
        var model = LocalSpectrumResultService.CreateModel(capture, new() { Eqe = true, Voltage = 5, Current = 1 });
        int id = db.Insertable(model).ExecuteReturnIdentity();
        var stored = db.Queryable<SpectumResultEntity>().Single(row => row.Id == id);

        foreach (var field in mappedFields.Where(field => field.Name != nameof(COLOR_PARA.fy)))
            Assert.Null(typeof(SpectumResultEntity).GetProperty(field.Name)!.GetValue(stored));
        Assert.Null(stored.Eqe);
        Assert.Null(stored.LuminousFlux);
        Assert.Null(stored.RadiantFlux);
        Assert.Null(stored.fRi);
        Assert.Equal(.25f, stored.fy);
        Assert.Equal(100f, stored.IntTime);
        Assert.Equal(5f, stored.VResult);
        Assert.Equal(1000f, stored.IResult);
        Assert.Equal(invalid, JsonConvert.DeserializeObject<float[]>(stored.fPL!)![1]);
        Assert.Equal(invalid, new ViewResultSpectrum(stored, minimumLuminance: null).CreateRawExportRecord(false).Samples[1]);
        Assert.Equal(invalid, JObject.Parse(stored.CieDataEx!)[nameof(COLOR_PARA.fx)]!.Value<float>());
        Assert.Equal(invalid, capture.Data.fx);
        Assert.Equal(invalid, capture.Data.fPL[1]);
    }

    [Theory]
    [InlineData(false, 25, .025)]
    [InlineData(true, 25, .025)]
    [InlineData(false, .025, .000025)]
    [InlineData(true, .025, .000025)]
    public void EqeHistoryStoresMilliampsAndTheActualSourceAssociation(bool upstream, double milliamps, double amperes)
    {
        var parameters = new LocalSpectrumParameters { Eqe = true, Voltage = 5 };
        if (upstream) parameters.ApplySmuData(new FlowEngineLib.SMUResultData(FlowEngineLib.SMUChannelType.A, 4.5, milliamps, 123, 200));
        else parameters.Current = LocalSpectrumParameters.ToAmperes(milliamps);
        var capture = new LocalSpectrumCapture
        {
            DeviceCode = "EQE.TEST", IntegralTime = 100,
            Data = new COLOR_PARA { fPL = [], fRi = [] },
            EqeData = new COLOR_PARA_EQE { dVoltage = parameters.Voltage, dCurrent = parameters.Current, dEqe = .2 }
        };
        var model = LocalSpectrumResultService.CreateModel(capture, parameters);
        Assert.Equal(upstream ? 4.5f : 5f, model.VResult);
        Assert.Equal((float)milliamps, model.IResult);
        var view = ColorVision.Engine.Services.Devices.Spectrum.DeviceSpectrum.CreateLocalSpectrumView(capture);
        Assert.Equal(model.VResult, view.V);
        Assert.Equal(model.IResult, view.I);
        Assert.Equal(upstream ? 123 : (int?)null, model.SmuDataId);
        Assert.Equal(amperes, JObject.Parse(model.Params!)["Current"]!.Value<double>());
        if (upstream) Assert.Equal(milliamps, JObject.Parse(model.Params!)["SMUData"]!["I"]!.Value<double>());
    }

    [Fact]
    public void ManagedEqeKeepsTheLegacyWavelengthGridAndCalibratedResult()
    {
        float[] samples = new float[10000];
        samples[0] = 1;
        samples[4000] = .25f;
        samples[4001] = 100;
        var data = new COLOR_PARA
        {
            fSpect1 = 380, fSpect2 = 780, fInterval = .1f, fPL = samples, fPlambda = .5f,
            fCIEx = 3, fCIEy = 6, fCIEz = 2, fCIEy_2015 = 7, fx_2015 = .25f, fPh = 5
        };
        var parameters = new LocalSpectrumParameters { Eqe = true, AFactor = 2.5, Voltage = 4, Current = .025 };

        var capture = LocalSpectrumNative.CreateEqeCapture(data, parameters);
        var eqe = Assert.IsType<COLOR_PARA_EQE>(capture.EqeData);
        var stored = LocalSpectrumResultService.CreateModel(capture, parameters);
        const double expectedPhotons = (.125 * 380e-9 + .03125 * 780e-9) / (6.62607015e-34 * 299792458.0);

        Assert.Equal(expectedPhotons * 1.602176634e-19 / parameters.Current, eqe.dEqe, precision: 12);
        Assert.Equal(15f, eqe.dIm);
        Assert.Equal(.15625, eqe.dW, precision: 12);
        Assert.Equal(150.0, eqe.dP, precision: 5);
        Assert.Equal(parameters.Current, eqe.dCurrent);
        Assert.Equal(25f, stored.IResult);
        Assert.Equal(1.25f, capture.Data.fPlambda);
        Assert.Equal(5f, capture.Data.fPh);
        Assert.Equal(0f, capture.Data.fCIEy);
        Assert.Equal(0f, capture.Data.fCIEy_2015);
        Assert.Equal(0f, capture.Data.fx_2015);
        Assert.Equal(4001, eqe.fPL.Length);
        Assert.Equal(1f, eqe.fPL[0]);
        Assert.Equal(.25f, eqe.fPL[^1]);
        Assert.Equal(eqe.fPL, capture.Data.fPL);
        Assert.NotSame(eqe.fPL, capture.Data.fPL);
        Assert.Equal(eqe.fPL, JsonConvert.DeserializeObject<float[]>(stored.fPL!));
    }

    [Theory]
    [InlineData(4f, 15f, 150d, "150")]
    [InlineData(-4f, 15f, -150d, "-150")]
    [InlineData(4f, 0f, 0d, "0")]
    [InlineData(0f, 15f, null, "")]
    public void EqeEfficacyPreservesValueAndAvailabilityThroughFlowDisplayHistoryAndCsv(
        float voltage, float luminousFlux, double? expected, string csvValue)
    {
        using var db = CreateSpectrumDatabase();
        var parameters = new LocalSpectrumParameters { Eqe = true, Voltage = voltage, Current = LocalSpectrumParameters.ToAmperes(25) };
        parameters.Validate();
        var data = new COLOR_PARA
        {
            fPL = new float[4001], fRi = [], fCIEy = luminousFlux, fPlambda = .5f,
            fSpect1 = 380, fSpect2 = 780, fInterval = .1f
        };
        data.fPL[0] = 1;
        var capture = LocalSpectrumNative.CreateEqeCapture(data, parameters);
        var live = DeviceSpectrum.CreateLocalSpectrumView(capture);
        JObject payload = JObject.Parse(JsonConvert.SerializeObject(new { EqeData = capture.CreateFlowEqeData() }));
        var eqe = Assert.IsType<JObject>(payload["EqeData"]);
        Assert.Equal(expected.HasValue ? JTokenType.Float : JTokenType.Null, eqe["dP"]!.Type);
        Assert.True(eqe.Value<double>("dEqe") > 0);
        Assert.Equal(luminousFlux, eqe.Value<float>("dIm"));
        Assert.Equal(.05, eqe.Value<double>("dW"), 12);
        var stored = LocalSpectrumResultService.CreateModel(capture, parameters);
        int id = db.Insertable(stored).ExecuteReturnIdentity();
        var row = db.Queryable<SpectumResultEntity>().Single(result => result.Id == id);
        var history = new ViewResultSpectrum(row, minimumLuminance: null);

        Assert.Equal(live.LuminousEfficacy, history.LuminousEfficacy);
        Assert.Equal(stored.LuminousEfficacy, row.LuminousEfficacy);
        Assert.Equal(live.Eqe, history.Eqe);
        Assert.Equal(expected.HasValue, history.LuminousEfficacy.HasValue);
        if (expected is double efficacy) Assert.Equal(efficacy, history.LuminousEfficacy!.Value, 5);

        row.LuminousEfficacy = null;
        var legacy = new ViewResultSpectrum(row, minimumLuminance: null);
        Assert.Equal(expected, legacy.LuminousEfficacy);
        row.Params = null;
        Assert.Null(new ViewResultSpectrum(row, minimumLuminance: null).LuminousEfficacy);

        string path = Path.GetTempFileName();
        try
        {
            SpectrumCsvExportHelper.ExportLuminousFluxMode(path, [legacy]);
            string[] lines = File.ReadAllLines(path);
            int column = Array.IndexOf(lines[0].Split(','), "LuminousEfficacy(lm/W)");
            Assert.Equal(csvValue, lines[1].Split(',')[column]);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DatabaseRoundTripPreservesSpectraAndReadsLegacyQuotedJson(bool legacyQuoted)
    {
        var previous = ConfigService.Instance;
        ConfigService.SetInstance(new ConfigHandler { IsAutoSave = false });
        try
        {
            using var db = new SqlSugarClient(new ConnectionConfig
            {
                ConnectionString = "Data Source=:memory:", DbType = DbType.Sqlite,
                IsAutoCloseConnection = false, InitKeyType = InitKeyType.Attribute
            });
            db.CodeFirst.InitTables<SpectumResultEntity>();
            float[] samples = [1, -.25f, .5f];
            var capture = new LocalSpectrumCapture
            {
                DeviceCode = "LOCAL.SPECTRUM", IntegralTime = 100,
                Data = new COLOR_PARA
                {
                    fPL = samples, fRi = new float[15], fSpect1 = 500, fSpect2 = 502,
                    fInterval = 1, fPlambda = 2, fCIEx = 1.25f, fCIEy = 2.5f, fCIEz = 3.75f
                }
            };
            var model = LocalSpectrumResultService.CreateModel(capture, new());
            if (legacyQuoted)
            {
                model.fPL = JsonConvert.SerializeObject(model.fPL);
                model.fRi = JsonConvert.SerializeObject(model.fRi);
                model.CieDataEx = JsonConvert.SerializeObject(model.CieDataEx);
            }
            int id = db.Insertable(model).ExecuteReturnIdentity();
            Assert.True(id > 0);
            var stored = db.Queryable<SpectumResultEntity>().Single(row => row.Id == id);
            Assert.Equal(legacyQuoted ? JTokenType.String : JTokenType.Array, JToken.Parse(stored.fPL!).Type);
            Assert.Equal(legacyQuoted ? JTokenType.String : JTokenType.Object, JToken.Parse(stored.CieDataEx!).Type);
            var result = new ViewResultSpectrum(stored);
            Assert.Equal(id, result.Id);
            Assert.Equal(samples, result.fPL);
            Assert.Equal(1.25, result.fCIEx);
            Assert.Equal(samples, result.CreateRawExportRecord(false).Samples);
        }
        finally { ConfigService.SetInstance(previous); }
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    public void StoredNumericSamplesMatchTheLegacyReaderBitForBit(bool fileBacked, int quoteDepth)
    {
        const string json = " [ /* measured */ -0.0, -16777217, 1.2345678901e-30, 9007199791611905, 1.0000000596046448 ] /* end */";
        int[] expected = JToken.Parse(json).ToObject<float[]>()!.Select(BitConverter.SingleToInt32Bits).ToArray();
        var stored = json;
        for (int layer = 0; layer < quoteDepth; layer++) stored = JsonConvert.SerializeObject(stored);
        var source = new SpectumResultEntity { fPL = stored, fSpect1 = 500, fSpect2 = 504, fInterval = 1 };
        string? file = null;
        try
        {
            if (fileBacked)
            {
                file = Path.GetTempFileName();
                File.WriteAllText(file, stored);
                source.fPL_file_name = file;
                source.fPL = "[0]";
            }

            var result = new ViewResultSpectrum(source, minimumLuminance: null);
            Assert.Equal(expected, result.fPL.Select(BitConverter.SingleToInt32Bits));
            Assert.Equal(expected, result.CreateRawExportRecord(false).Samples.Select(BitConverter.SingleToInt32Bits));
        }
        finally
        {
            if (file != null) File.Delete(file);
        }
    }

    [Theory]
    [InlineData("[1,2")]
    [InlineData("[1] [2]")]
    public void StoredNumericSamplesKeepTheLegacyReadError(string json)
    {
        JsonReaderException expected = Assert.Throws<JsonReaderException>(() => JToken.Parse(json));
        var source = new SpectumResultEntity { fPL = json };
        JsonReaderException actual = Assert.Throws<JsonReaderException>(() => new ViewResultSpectrum(source, minimumLuminance: null));
        Assert.Equal(expected.Message, actual.Message);
        source.fPL = JsonConvert.SerializeObject(json);
        var wrapped = Assert.Throws<JsonReaderException>(() => new ViewResultSpectrum(source, minimumLuminance: null));
        Assert.Equal(expected.Message, wrapped.Message);
    }

    [Theory]
    [InlineData(1f)]
    [InlineData(10f)]
    public void FluxResultPreservesMeasuredValuesInDisplayAndExport(float aFactor)
    {
        var previousConfig = ConfigService.Instance;
        ConfigService.SetInstance(new ConfigHandler { IsAutoSave = false });
        string path = Path.Combine(Path.GetTempPath(), $"engine-spectrum-flux-{Guid.NewGuid():N}.csv");
        try
        {
            SpectumResultEntity source = CreateResult(35f * aFactor);
            source.AFactor = aFactor;
            source.RadiantFlux = 0.5d * aFactor;

            ViewResultSpectrum result = new(source);
            Assert.Equal(35f, float.Parse(result.Lv, CultureInfo.CurrentCulture));
            Assert.Equal(source.LuminousFlux, result.LuminousFlux);
            Assert.Equal(source.RadiantFlux, result.RadiantFlux);

            SpectrumCsvExportHelper.ExportLuminousFluxMode(path, [result]);
            string[] lines = File.ReadAllLines(path);
            string[] headers = lines[0].Split(',');
            string[] values = lines[1].Split(',');
            Assert.Equal(source.LuminousFlux?.ToString(), values[Array.IndexOf(headers, "LuminousFlux(lm)")]);
            Assert.Equal(source.RadiantFlux?.ToString(), values[Array.IndexOf(headers, "RadiantFlux(W)")]);
        }
        finally
        {
            ConfigService.SetInstance(previousConfig);
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(false, 2f)]
    [InlineData(true, 2f)]
    [InlineData(false, 0.1f)]
    [InlineData(true, 0.1f)]
    public void StandardCsvKeepsSpectralSamplesAtTheirMeasuredWavelength(bool fluxMode, float interval)
    {
        var previousConfig = ConfigService.Instance;
        ConfigService.SetInstance(new ConfigHandler { IsAutoSave = false });
        string path = Path.Combine(Path.GetTempPath(), $"engine-spectrum-grid-{Guid.NewGuid():N}.csv");
        try
        {
            var result = new ViewResultSpectrum(new COLOR_PARA
            {
                fSpect1 = 500f, fSpect2 = 504f, fInterval = interval, fPlambda = 2f,
                fPL = Enumerable.Range(0, (int)Math.Round(4d / interval) + 1)
                    .Select(index => index == 0 ? -0.5f : index * interval).ToArray()
            });
            if (fluxMode) SpectrumCsvExportHelper.ExportLuminousFluxMode(path, [result]);
            else SpectrumCsvExportHelper.ExportLuminanceMode(path, [result]);

            string[] lines = File.ReadAllLines(path);
            string[] headers = lines[0].Split(',');
            string[] values = lines[1].Split(',');
            Assert.Equal(headers.Length, values.Length);
            string Read(string header) => values[Array.IndexOf(headers, header)];

            Assert.Equal(string.Empty, Read("380"));
            Assert.Equal(string.Empty, Read("sp499"));
            Assert.Equal("-1", Read("500"));
            Assert.Equal("0", Read("sp500"));
            Assert.Equal(interval == 2f ? string.Empty : "2", Read("501"));
            Assert.Equal(interval == 2f ? string.Empty : "1", Read("sp501"));
            Assert.Equal("4", Read("502"));
            Assert.Equal("2", Read("sp502"));
            Assert.Equal("8", Read("504"));
            Assert.Equal("4", Read("sp504"));
            Assert.Equal(string.Empty, Read("505"));
        }
        finally
        {
            ConfigService.SetInstance(previousConfig);
            File.Delete(path);
        }
    }

    [Fact]
    public void StandardCsvIgnoresSamplesPastTheDeclaredEndWavelength()
    {
        var previousConfig = ConfigService.Instance;
        ConfigService.SetInstance(new ConfigHandler { IsAutoSave = false });
        string path = Path.Combine(Path.GetTempPath(), $"engine-spectrum-end-{Guid.NewGuid():N}.csv");
        try
        {
            var result = new ViewResultSpectrum(new COLOR_PARA
            {
                fSpect1 = 500f, fSpect2 = 502.75f, fInterval = 1f, fPlambda = 2f,
                fPL = [1f, 2f, 3f, 100f, 200f]
            });
            SpectrumCsvExportHelper.ExportLuminousFluxMode(path, [result]);

            string[] lines = File.ReadAllLines(path);
            string[] headers = lines[0].Split(',');
            string[] values = lines[1].Split(',');
            Assert.Equal("6", values[Array.IndexOf(headers, "502")]);
            Assert.Equal("3", values[Array.IndexOf(headers, "sp502")]);
            Assert.Equal(string.Empty, values[Array.IndexOf(headers, "503")]);
            Assert.Equal(string.Empty, values[Array.IndexOf(headers, "sp503")]);
        }
        finally
        {
            ConfigService.SetInstance(previousConfig);
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0f)]
    public void MissingOrZeroFluxIsNotReplacedWithLuminance(float? flux)
    {
        var previousConfig = ConfigService.Instance;
        ConfigService.SetInstance(new ConfigHandler { IsAutoSave = false });
        try
        {
            ViewResultSpectrum result = new(CreateResult(flux));
            Assert.Equal(flux, result.LuminousFlux);
            Assert.Equal(35f, float.Parse(result.Lv, CultureInfo.CurrentCulture));
        }
        finally { ConfigService.SetInstance(previousConfig); }
    }

    [Fact]
    public void LuminanceGuardDoesNotClampMeasuredFlux()
    {
        var previousConfig = ConfigService.Instance;
        ConfigService.SetInstance(new ConfigHandler { IsAutoSave = false });
        try
        {
            ViewSpectrumConfig.Instance.EnableNegativeLuminanceGuard = true;
            ViewSpectrumConfig.Instance.MinLuminanceValue = 0.01;
            SpectumResultEntity source = CreateResult(-0.5f);
            source.fPh = -1f;

            ViewResultSpectrum result = new(source);
            Assert.Equal(0.01f, float.Parse(result.Lv, CultureInfo.CurrentCulture));
            Assert.Equal(-0.5f, result.LuminousFlux);
            Assert.Equal(-1f, result.fPh);
        }
        finally { ConfigService.SetInstance(previousConfig); }
    }

    private static SpectumResultEntity CreateResult(float? flux) => new()
    {
        DataType = true,
        fPh = 35f,
        LuminousFlux = flux,
        fPL = "[1,1]",
        fSpect1 = 380f,
        fSpect2 = 381f,
        fInterval = 1f,
        fPlambda = 0.001f,
    };
}
