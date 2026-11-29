using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Results;
using ColorVision.Engine.Templates.Jsons.BlackMura;
using Microsoft.VisualBasic.FileIO;
using SqlSugar;
using System.IO;
using System.Text;
using System.Windows.Controls;
using EngineResources = ColorVision.Engine.Properties.Resources;

namespace ColorVision.UI.Tests;

public sealed class BlackMuraHistoryTests
{
    private const string Header = "Id,PId,Name,Nle,LvAvg,LvMax,LvMin,MaxPtX,MaxPtY,MinPtX,MinPtY,Uniformity,ZaRelMax,AvgLv,MaxLv,MinLv,BlockNumX,BlockNumY,LvUniformity,LocalLvUniformity,AAPath,RstPath,MaskPath,AreaJsonVal";
    private const string ValidMeasurement = """{"Nle":4,"lv_avg":70,"lv_max":100,"lv_min":50,"za_rel_max":2,"max_pt_x":9,"min_pt_x":3}""";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingOrUnreadableDetailsDoNotCreateCsvAndCanRetry(bool failQuery) => WpfTestHost.Invoke(() =>
    {
        using var history = new History { FailQuery = failQuery };
        if (failQuery) history.InsertDetail("first", ValidMeasurement);

        Assert.True(AlgorithmResultDataSaver.CanSave(history.Result));
        Assert.False(history.TrySave());
        Assert.Null(history.Result.ViewResults);
        Assert.False(Directory.Exists(history.OutputDirectory));

        history.FailQuery = false;
        if (!failQuery) history.InsertDetail("first", ValidMeasurement);
        Assert.True(history.TrySave());

        using var csv = history.ReadCsv();
        Assert.Equal(Header.Split(','), csv.ReadFields());
        Assert.Equal("first", csv.ReadFields()![2]);
        Assert.True(csv.EndOfData);
    });

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{bad")]
    [InlineData("""{"unknown":1}""")]
    [InlineData("""{"lv_min":4}""")]
    [InlineData("""{"lv_max":4}""")]
    [InlineData("""{"lv_max":null,"lv_min":0}""")]
    [InlineData("""{"lv_max":true,"lv_min":0}""")]
    [InlineData("""{"lv_max":"NaN","lv_min":0}""")]
    [InlineData("""{"lv_max":100,"lv_min":50,"lv_avg":false}""")]
    [InlineData("""{"lv_max":100,"lv_min":50,"za_rel_max":"Infinity"}""")]
    public void BadMeasurementNeverCachesOrExportsAPartialResult(string invalidMeasurement) => WpfTestHost.Invoke(() =>
    {
        using var history = new History();
        history.InsertDetail("first", ValidMeasurement);
        history.InsertDetail("second", invalidMeasurement);
        Directory.CreateDirectory(history.OutputDirectory);
        File.WriteAllText(history.CsvPath, "earlier export\n", Encoding.UTF8);
        byte[] oldCsv = File.ReadAllBytes(history.CsvPath);

        Assert.False(history.TrySave());
        Assert.False(history.TrySave());
        Assert.Null(history.Result.ViewResults);
        Assert.Equal(oldCsv, File.ReadAllBytes(history.CsvPath));

        history.Database.Deleteable<BlackMuraModel>().Where(row => row.Name == "second").ExecuteCommand();
        history.InsertDetail("second", ValidMeasurement);
        Assert.True(history.TrySave());

        Assert.Equal("earlier export", File.ReadLines(history.CsvPath).First());
        using var csv = history.ReadCsv();
        Assert.Equal(["earlier export"], csv.ReadFields());
        Assert.Equal(Header.Split(','), csv.ReadFields());
        Assert.Equal(["first", "second"], new[] { csv.ReadFields()![2], csv.ReadFields()![2] }.Order(StringComparer.Ordinal));
        Assert.True(csv.EndOfData);
    });

    [Theory]
    [InlineData("{bad", "", "")]
    [InlineData("", "{bad", "")]
    [InlineData("", "", "[null]")]
    public void MalformedAncillaryPayloadDoesNotPublishTheDetail(string output, string blockSummary, string area) => WpfTestHost.Invoke(() =>
    {
        using var history = new History();
        history.InsertDetail("first", ValidMeasurement, output, blockSummary, area);

        Assert.False(history.TrySave());
        Assert.Null(history.Result.ViewResults);
        Assert.False(File.Exists(history.CsvPath));
    });

    [Theory]
    [InlineData("""{"LV_MAX":"0","lv_min":0,"lv_avg":0,"za_rel_max":0}""", "0")]
    [InlineData("""{"lv_max":0,"lv_min":0,"lv_avg":null}""", "")]
    public void ExplicitZeroIsMeasurableWithUndefinedUniformity(string measurement, string optionalValue) => WpfTestHost.Invoke(() =>
    {
        using var history = new History();
        history.InsertDetail("dark", measurement, output: "null", blockSummary: "", area: "null");

        Assert.True(history.TrySave());
        var view = Assert.IsType<BlackMuraView>(Assert.Single(history.Result.ViewResults));
        Assert.Null(view.DisplayUniformity);
        Assert.Equal(optionalValue == "0" ? 0d : (double?)null, view.DisplayLvAvg);

        using var csv = history.ReadCsv();
        Assert.Equal(Header.Split(','), csv.ReadFields());
        string[] row = csv.ReadFields()!;
        Assert.Equal([optionalValue, "0", "0"], row[4..7]);
        Assert.Equal(string.Empty, row[11]);
        Assert.Equal(optionalValue, row[12]);
        Assert.True(csv.EndOfData);
    });

    [Fact]
    public void ValidDetailsKeepScalingMenusAndLegacyAppend() => WpfTestHost.Invoke(() =>
    {
        using var history = new History();
        const string area = """[{"X":1,"Y":2},{"X":4,"Y":5},{"X":4,"Y":2}]""";
        history.InsertDetail("area,a", ValidMeasurement, """{"aa_path":"local,aa.png"}""", """{"avgLv":5,"BlockNumX":2}""", area);
        var config = BlackMuraConfig.Instance;
        var previous = (config.WLvMaxScale, config.WLvMinScale, config.WZaRelMaxScale);
        try
        {
            config.WLvMaxScale = 2;
            config.WLvMinScale = 2;
            config.WZaRelMaxScale = 3;
            Assert.True(history.TrySave());
            Assert.True(history.TrySave());
        }
        finally
        {
            (config.WLvMaxScale, config.WLvMinScale, config.WZaRelMaxScale) = previous;
        }

        var view = Assert.IsType<BlackMuraView>(Assert.Single(history.Result.ViewResults));
        Assert.Equal(3, view.AreaPoints!.Count);
        Assert.Equal("local,aa.png", view.Outputfile.AAPath);
        var resultMenus = history.Result.ContextMenu.Items.OfType<MenuItem>().ToArray();
        Assert.Single(resultMenus, item => Equals(item.Header, EngineResources.SplitDiagram));
        Assert.Single(resultMenus, item => Equals(item.Header, EngineResources.AARegion));
        Assert.DoesNotContain(resultMenus, item => Equals(item.Header, EngineResources.Debug));

        using var csv = history.ReadCsv();
        Assert.Equal(Header.Split(','), csv.ReadFields());
        string[] row = csv.ReadFields()!;
        Assert.Equal(["area,a", "4", "70", "200", "100", "9", "0", "3", "0", "50", "6"], row[2..13]);
        Assert.Equal("5", row[13]);
        Assert.Equal("2", row[16]);
        Assert.Equal("local,aa.png", row[20]);
        Assert.Equal(area, row[23]);
        Assert.Equal(row, csv.ReadFields());
        Assert.True(csv.EndOfData);
    });

    private sealed class History : IDisposable
    {
        private readonly FusionFixture files = new();
        private readonly ViewResultContext context = new();

        public History()
        {
            ConnectionConfig config = new()
            {
                DbType = DbType.Sqlite, IsAutoCloseConnection = true, InitKeyType = InitKeyType.Attribute,
                ConnectionString = $"Data Source={Path.Combine(files.Directory, "black-mura.db")};Pooling=False",
            };
            Database = new SqlSugarClient(config);
            Database.CodeFirst.InitTables<BlackMuraModel>();
            Result = new ViewResultAlg
            {
                Id = 73, Batch = "Batch-A", ResultType = ViewResultAlgType.BlackMura_Calc,
                AlgResultMasterModel = new AlgResultMasterModel
                {
                    DatabaseEndpoint = new MySqlConnectedEndpoint(_ => false,
                        () => FailQuery ? throw new InvalidOperationException("Synthetic database failure") : new SqlSugarClient(config)),
                },
            };
        }

        public bool FailQuery { get; set; }
        public SqlSugarClient Database { get; }
        public ViewResultAlg Result { get; }
        public string OutputDirectory => Path.Combine(files.Directory, "output");
        public string CsvPath => Path.Combine(OutputDirectory, "BlackMura_Calc.csv");

        public void InsertDetail(string name, string measurement, string output = "", string blockSummary = "", string area = "") =>
            Database.Insertable(new BlackMuraModel
            {
                PId = Result.Id, Name = name, ResultJson = measurement, UniformityJson = blockSummary, OutputFile = output, AreaJsonVal = area,
            }).ExecuteCommand();

        public bool TrySave() => AlgorithmResultDataSaver.TrySave(context, Result, OutputDirectory);

        public TextFieldParser ReadCsv()
        {
            TextFieldParser csv = new(CsvPath, Encoding.UTF8) { HasFieldsEnclosedInQuotes = true, TrimWhiteSpace = false };
            csv.SetDelimiters(",");
            return csv;
        }

        public void Dispose()
        {
            Database.Dispose();
            files.Dispose();
        }
    }
}
