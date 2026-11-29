using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Results;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.PoiAnalysis;
using Microsoft.VisualBasic.FileIO;
using SqlSugar;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Controls;

namespace ColorVision.UI.Tests;

public sealed class PoiAnalysisHistoryTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("{broken")]
    [InlineData("""{"result":{"Content":"measured?"}}""")]
    [InlineData("""{"result":{"Value":null}}""")]
    [InlineData("""{"result":{"Value":true}}""")]
    [InlineData("""{"result":{"Value":"NaN"}}""")]
    [InlineData("""{"result":{"Value":0,"value":2}}""")]
    public void InvalidMeasurementDoesNotAppendAndCorrectedDatabasePathCanBeRetried(string? originalJson) => WpfTestHost.Invoke(() =>
    {
        using var history = new History();
        string originalPath = Path.Combine(history.Root, "old.json");
        if (originalJson != null) File.WriteAllText(originalPath, originalJson);
        history.AddDetail(originalPath);

        Directory.CreateDirectory(history.OutputDirectory);
        File.WriteAllText(history.CsvPath, "Content,Value\r\nExisting,4", Encoding.UTF8);
        byte[] previous = File.ReadAllBytes(history.CsvPath);

        Assert.False(history.TrySave());
        Assert.Null(history.Result.ViewResults);
        Assert.Equal(previous, File.ReadAllBytes(history.CsvPath));
        var rawCommands = history.RawCommands(originalPath);
        Assert.Equal(2, rawCommands.Length);
        Assert.All(rawCommands, item => Assert.Equal(originalJson != null, item.Command.CanExecute(item.CommandParameter)));

        string repairedPath = Path.Combine(history.Root, "recovered.json");
        const string dateText = "2026-03-19T01:02:03.123+08:00";
        File.WriteAllText(repairedPath, """{"Result":{"content":"2026-03-19T01:02:03.123+08:00","vAlUe":"0"}}""");
        history.ResetDetails();
        history.AddDetail(repairedPath);

        Assert.True(history.TrySave());
        var record = Assert.IsType<PoiAnalysisDetailViewReslut>(Assert.Single(history.Result.ViewResults));
        Assert.Equal(repairedPath, record.ResultFileName);
        Assert.Empty(history.RawCommands(originalPath));
        Assert.Equal(rawCommands, history.RawCommands(repairedPath));
        Assert.True(File.ReadAllBytes(history.CsvPath).AsSpan().StartsWith(previous));

        using var csv = history.OpenCsv();
        Assert.Equal(["Content", "Value"], csv.ReadFields());
        Assert.Equal(["Existing", "4"], csv.ReadFields());
        Assert.Equal([dateText, "0"], csv.ReadFields());
        Assert.True(csv.EndOfData);
    });

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void MissingOrDuplicateDetailsDoNotPoisonSameResultRetry(int initialCount) => WpfTestHost.Invoke(() =>
    {
        using var history = new History();
        string path = Path.Combine(history.Root, "analysis.json");
        File.WriteAllText(path, """{"result":{"Value":0}}""");
        for (int i = 0; i < initialCount; i++) history.AddDetail(path);

        Assert.False(history.TrySave());
        Assert.Null(history.Result.ViewResults);
        Assert.False(Directory.Exists(history.OutputDirectory));

        history.ResetDetails();
        history.AddDetail(path);
        Assert.True(history.TrySave());
        using var csv = history.OpenCsv();
        Assert.Equal(["Content", "Value"], csv.ReadFields());
        Assert.Equal(["", "0"], csv.ReadFields());
        Assert.True(csv.EndOfData);
    });

    private sealed class History : IDisposable
    {
        private readonly FusionFixture _files = new();
        private readonly SqlSugarClient _database;
        private readonly ViewResultContext _context = new();

        public History()
        {
            var config = new ConnectionConfig
            {
                ConnectionString = $"Data Source={Path.Combine(Root, "poi-analysis.db")};Pooling=False",
                DbType = DbType.Sqlite,
                InitKeyType = InitKeyType.Attribute,
                IsAutoCloseConnection = true,
            };
            _database = new SqlSugarClient(config);
            _database.CodeFirst.InitTables<DetailCommonModel>();
            Result = new ViewResultAlg
            {
                Id = 46, ResultType = ViewResultAlgType.PoiAnalysis, Version = "1.0", Batch = "lot",
                AlgResultMasterModel = new AlgResultMasterModel { DatabaseEndpoint = new MySqlConnectedEndpoint(_ => false, () => new SqlSugarClient(config)) },
            };
        }

        public ViewResultAlg Result { get; }
        public string Root => _files.Directory;
        public string OutputDirectory => Path.Combine(Root, "export");
        public string CsvPath => Path.Combine(OutputDirectory, "PoiAnalysis_lot.csv");

        public bool TrySave() => AlgorithmResultDataSaver.TrySave(_context, Result, OutputDirectory);

        public void AddDetail(string path) => _database.Insertable(new DetailCommonModel
        {
            PId = Result.Id, ResultJson = JsonSerializer.Serialize(new ResultFile { ResultFileName = path }),
        }).ExecuteCommand();

        public void ResetDetails() => _database.Deleteable<DetailCommonModel>().Where(row => row.PId == Result.Id).ExecuteCommand();

        public MenuItem[] RawCommands(string path) => Result.ContextMenu.Items.OfType<MenuItem>()
            .Where(item => Equals(item.CommandParameter, path)).ToArray();

        public TextFieldParser OpenCsv()
        {
            var reader = new TextFieldParser(CsvPath, Encoding.UTF8) { HasFieldsEnclosedInQuotes = true };
            reader.SetDelimiters(",");
            return reader;
        }

        public void Dispose()
        {
            _database.Dispose();
            _files.Dispose();
        }
    }
}
