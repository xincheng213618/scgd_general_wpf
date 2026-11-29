using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Results;
using ColorVision.Engine.Templates.Jsons;
using Microsoft.VisualBasic.FileIO;
using SqlSugar;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Controls;

namespace ColorVision.UI.Tests;

public sealed class FindCrossHistoryCsvTests
{
    private const string Header = "WriteTime,id,name,x,y,w,h,center_x,center_y,rotationAngle,tilt_tilt_x,tilt_tilt_y";
    private const string Name = "左,\"中\"\n下";
    private static readonly string ResultJson = JsonSerializer.Serialize(new
    {
        result = new[] { new { name = Name, x = 1.25, y = 2.5, w = 40.75, h = 30.125, center = new { x = 15, y = 12 },
            rotationAngle = -0.625, tilt = new { tilt_x = 0.125, tilt_y = -0.25 } } }
    });

    [Theory]
    [InlineData(0, "缺少数据库明细")]
    [InlineData(2, "有 2 条数据库明细")]
    public void MissingOrDuplicateDetailDoesNotCreateCsvAndCanRetry(int initialCount, string message) => WpfTestHost.Invoke(() =>
    {
        using var history = new History();
        File.WriteAllText(history.JsonPath, ResultJson);
        for (int i = 0; i < initialCount; i++) history.InsertDetail();

        Assert.True(AlgorithmResultDataSaver.CanSave(history.Result));
        Assert.Contains(message, Assert.Throws<InvalidDataException>(history.Save).Message);
        Assert.Null(history.Result.ViewResults);
        Assert.False(Directory.Exists(history.OutputDirectory));
        int menuCount = history.Result.ContextMenu.Items.Count;

        history.Database.Deleteable<DetailCommonModel>().Where(row => row.PId == history.Result.Id).ExecuteCommand();
        history.InsertDetail();

        Assert.True(history.TrySave());
        Assert.Equal(menuCount + 2, history.Result.ContextMenu.Items.Count);
        Assert.True(history.TrySave());
        Assert.Equal(menuCount + 2, history.Result.ContextMenu.Items.Count);
        using var csv = ReadCsv(history.CsvPath);
        Assert.Equal(Header.Split(','), csv.ReadFields());
        AssertNewRow(csv.ReadFields());
        AssertNewRow(csv.ReadFields());
        Assert.True(csv.EndOfData);
    });

    [Theory]
    [InlineData(null, "JSON 文件")]
    [InlineData("{bad", "JSON 文件")]
    [InlineData("{\"result\":[]}", "没有结果项")]
    [InlineData("{\"result\":[{\"name\":\"incomplete\"}]}", "缺少中心或倾角")]
    public void UnusableJsonLeavesLegacyCsvUntouchedAndCanRetry(string? initialJson, string message) => WpfTestHost.Invoke(() =>
    {
        using var history = new History();
        history.InsertDetail();
        if (initialJson != null) File.WriteAllText(history.JsonPath, initialJson);
        Directory.CreateDirectory(history.OutputDirectory);
        const string legacy = Header + "\r\n2025-01-02 03:04:05,9,Existing,1,2,30,40,12,13,0,0,0";
        File.WriteAllText(history.CsvPath, legacy, Encoding.UTF8);
        byte[] original = File.ReadAllBytes(history.CsvPath);

        Assert.Contains(message, Assert.Throws<InvalidDataException>(history.Save).Message);
        Assert.Null(history.Result.ViewResults);
        Assert.Equal(original, File.ReadAllBytes(history.CsvPath));
        Assert.False(history.TrySave());
        int menuCount = history.Result.ContextMenu.Items.Count;
        string header = string.Format(ColorVision.Engine.Properties.Resources.SelectResultSetFormat, "1.0");
        MenuItem rawFile = Assert.Single(history.Result.ContextMenu.Items.OfType<MenuItem>(), item => Equals(item.Header, header));
        Assert.Equal(history.JsonPath, rawFile.CommandParameter);
        Assert.Equal(initialJson != null, rawFile.Command.CanExecute(rawFile.CommandParameter));
        if (initialJson != null)
        {
            File.Delete(history.JsonPath);
            Assert.False(rawFile.Command.CanExecute(rawFile.CommandParameter));
        }

        File.WriteAllText(history.JsonPath, ResultJson);
        CultureInfo oldCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            Assert.True(history.TrySave());
        }
        finally { CultureInfo.CurrentCulture = oldCulture; }
        Assert.Equal(menuCount, history.Result.ContextMenu.Items.Count);
        Assert.True(rawFile.Command.CanExecute(rawFile.CommandParameter));

        using var csv = ReadCsv(history.CsvPath);
        Assert.Equal(Header.Split(','), csv.ReadFields());
        Assert.Equal(["2025-01-02 03:04:05", "9", "Existing", "1", "2", "30", "40", "12", "13", "0", "0", "0"], csv.ReadFields());
        AssertNewRow(csv.ReadFields());
        Assert.True(csv.EndOfData);
    });

    [Fact]
    public void ExportPreservesUnrelatedFileWithTheSameName() => WpfTestHost.Invoke(() =>
    {
        using var history = new History();
        history.InsertDetail();
        File.WriteAllText(history.JsonPath, ResultJson);
        Directory.CreateDirectory(history.OutputDirectory);
        File.WriteAllText(history.CsvPath, "another export\r\n");

        Assert.False(history.TrySave());
        Assert.Equal("another export\r\n", File.ReadAllText(history.CsvPath));
    });

    private static TextFieldParser ReadCsv(string path)
    {
        TextFieldParser parser = new(path, Encoding.UTF8) { HasFieldsEnclosedInQuotes = true, TrimWhiteSpace = false };
        parser.SetDelimiters(",");
        return parser;
    }

    private static void AssertNewRow(string[]? row)
    {
        Assert.NotNull(row);
        Assert.True(DateTime.TryParseExact(row[0], "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out _));
        Assert.Equal(["1", Name, "1.25", "2.5", "40.75", "30.125", "15", "12", "-0.625", "0.125", "-0.25"], row[1..]);
    }

    private sealed class History : IDisposable
    {
        private readonly FusionFixture files = new();
        private readonly ViewResultContext context = new();

        public History()
        {
            ConnectionConfig config = new()
            {
                DbType = DbType.Sqlite, IsAutoCloseConnection = true, InitKeyType = InitKeyType.Attribute,
                ConnectionString = $"Data Source={Path.Combine(files.Directory, "cross.db")};Pooling=False",
            };
            Database = new SqlSugarClient(config);
            Database.CodeFirst.InitTables<DetailCommonModel>();
            Result = new ViewResultAlg
            {
                Id = 73, Batch = "Batch-A", Version = "1.0", ResultType = ViewResultAlgType.FindCross,
                AlgResultMasterModel = new AlgResultMasterModel { DatabaseEndpoint = new MySqlConnectedEndpoint(_ => false, () => new SqlSugarClient(config)) },
            };
        }

        public SqlSugarClient Database { get; }
        public ViewResultAlg Result { get; }
        public string JsonPath => Path.Combine(files.Directory, "find-cross.json");
        public string OutputDirectory => Path.Combine(files.Directory, "output");
        public string CsvPath => Path.Combine(OutputDirectory, "Batch-AFindCross.csv");

        public void InsertDetail() => Database.Insertable(new DetailCommonModel
        {
            PId = Result.Id, ResultJson = JsonSerializer.Serialize(new ResultFile { ResultFileName = JsonPath }),
        }).ExecuteCommand();

        public void Save() => AlgorithmResultDataSaver.Save(context, Result, OutputDirectory);
        public bool TrySave() => AlgorithmResultDataSaver.TrySave(context, Result, OutputDirectory);

        public void Dispose()
        {
            Database.Dispose();
            files.Dispose();
        }
    }
}
