using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Results;
using ColorVision.Engine.Templates.POI.AlgorithmImp;
using Microsoft.VisualBasic.FileIO;
using SqlSugar;
using System.Globalization;
using System.IO;
using System.Text;

namespace ColorVision.UI.Tests;

public sealed class KeyboardCieHistoryTests
{
    private const string Header = "PoiName,KeyLv,HaloLv,KeyCIE_U,KeyCIE_V,KeyCIE_X,KeyCIE_Y,KeyCIE_CCT,KeyCIE_Wave,HaloCIE_U,HaloCIE_V,HaloCIE_X,HaloCIE_Y,HaloCIE_CCT,HaloCIE_Wave";
    private const string PartialMeasurement = """{"keyLv":"1.25","HALOLV":"0","keycie":{"u":"0","Y":0},"haloCIE":{"wave":"580"}}""";

    [Fact]
    public void PartialMeasurementKeepsExplicitZerosAndLeavesOmittedFieldsBlank()
    {
        using var history = new History();
        history.InsertPoint("Total", PartialMeasurement);
        CultureInfo previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            Assert.True(history.TrySave());
        }
        finally { CultureInfo.CurrentCulture = previous; }

        using var csv = history.ReadCsv(history.CsvPath);
        Assert.Equal(Header.Split(','), csv.ReadFields());
        Assert.Equal(["Total", "1,25", "0", "0", "", "", "0", "", "", "", "", "", "", "", "580"], csv.ReadFields());
        Assert.True(csv.EndOfData);
    }

    [Theory]
    [InlineData("""{"KeyCIE":{},"HaloCIE":{}}""")]
    [InlineData("""{"KeyLv":1,"KeyCIE":{}}""")]
    [InlineData("""{"KeyLv":1,"KeyCIE":{},"HaloCIE":null}""")]
    [InlineData("""{"KeyLv":1,"KeyCIE":{"U":null},"HaloCIE":{}}""")]
    [InlineData("""{"KeyLv":1,"KeyCIE":{"U":true},"HaloCIE":{}}""")]
    [InlineData("""{"KeyLv":1,"HaloLv":7.5,"KeyCIE":{},"HaloCIE":{}}""")]
    [InlineData("""{"KeyLv":1,"KeyCIE":{},"HaloCIE":{"CCT":"Infinity"}}""")]
    [InlineData("{bad")]
    public void InvalidRowDoesNotPublishPartialCsvAndRetryReadsOriginalDatabase(string value)
    {
        using var history = new History();
        history.InsertPoint("first", PartialMeasurement);
        history.InsertPoint("second", value);
        Directory.CreateDirectory(history.OutputDirectory);
        File.WriteAllText(history.CsvPath, "prior export", Encoding.UTF8);
        byte[] before = File.ReadAllBytes(history.CsvPath);

        Assert.False(history.TrySave());
        Assert.Null(history.Result.ViewResults);
        Assert.Equal(before, File.ReadAllBytes(history.CsvPath));
        Assert.Equal(history.CsvPath, Assert.Single(Directory.GetFiles(history.OutputDirectory)));

        history.Database.Deleteable<PoiPointResultModel>().Where(row => row.PoiName == "second").ExecuteCommand();
        history.InsertPoint("second", PartialMeasurement);
        Assert.True(history.TrySave());

        Assert.Equal(before, File.ReadAllBytes(history.CsvPath));
        Assert.Equal(2, Directory.GetFiles(history.OutputDirectory).Length);
        using var csv = history.ReadCsv(Path.Combine(history.OutputDirectory, "Batch-A_result-KB_Output_CIE-73.csv"));
        Assert.Equal(Header.Split(','), csv.ReadFields());
        Assert.Equal("first", csv.ReadFields()![0]);
        Assert.Equal("second", csv.ReadFields()![0]);
        Assert.True(csv.EndOfData);
    }

    [Fact]
    public void SuccessfulEmptyQueryCanStillExportTheHeader()
    {
        using var history = new History();

        Assert.True(history.TrySave());
        Assert.Empty(history.Result.ViewResults);
        Assert.Equal(Header, Assert.Single(File.ReadAllLines(history.CsvPath)));
    }

    [Fact]
    public void KeyboardLuminanceStillExportsRawPayloadAsTwoCells()
    {
        using var history = new History(ViewResultAlgType.KB_Output_Lv);
        const string raw = "[{},\r\nnull]";
        history.InsertPoint("key", raw);

        Assert.True(history.TrySave());
        using var csv = history.ReadCsv(history.CsvPath);
        Assert.Equal(["PoiName", "Value"], csv.ReadFields());
        Assert.Equal(["key", raw], csv.ReadFields());
        Assert.True(csv.EndOfData);
    }

    private sealed class History : IDisposable
    {
        private readonly FusionFixture files = new();

        internal History(ViewResultAlgType type = ViewResultAlgType.KB_Output_CIE)
        {
            ConnectionConfig config = new()
            {
                DbType = DbType.Sqlite, IsAutoCloseConnection = true, InitKeyType = InitKeyType.Attribute,
                ConnectionString = $"Data Source={Path.Combine(files.Directory, "cie-history.db")};Pooling=False",
            };
            Database = new SqlSugarClient(config);
            Database.CodeFirst.InitTables<PoiPointResultModel>();
            Result = new ViewResultAlg
            {
                Id = 73, ResultType = type, Batch = "Batch-A",
                AlgResultMasterModel = new AlgResultMasterModel { DatabaseEndpoint = new MySqlConnectedEndpoint(_ => false, () => new SqlSugarClient(config)) },
            };
        }

        internal SqlSugarClient Database { get; }
        internal ViewResultAlg Result { get; }
        internal string OutputDirectory => Path.Combine(files.Directory, "output");
        internal string CsvPath => Path.Combine(OutputDirectory, "Batch-A.csv");

        internal void InsertPoint(string name, string value) => Database.Insertable(new PoiPointResultModel
        {
            Pid = Result.Id, PoiName = name, Value = value, PoiId = 1, PoiX = 0, PoiY = 0, PoiWidth = 4, PoiHeight = 4,
        }).ExecuteCommand();

        internal bool TrySave() => AlgorithmResultDataSaver.TrySave(new ViewResultContext(), Result, OutputDirectory);

        internal TextFieldParser ReadCsv(string path)
        {
            TextFieldParser csv = new(path, Encoding.UTF8) { HasFieldsEnclosedInQuotes = true, TrimWhiteSpace = false };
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
