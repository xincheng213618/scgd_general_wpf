using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Results;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.DetectScreenDefects;
using Newtonsoft.Json;
using SqlSugar;
using System.IO;
using System.Windows.Controls;
using EngineResources = ColorVision.Engine.Properties.Resources;

namespace ColorVision.UI.Tests;

public sealed class ScreenDefectsHistoryTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("{broken")]
    [InlineData("{}")]
    public void UnavailablePointerDoesNotExportZeroAndCanBeRetried(string? initialFile) => StaTest.Run(() =>
    {
        using var files = new HistoryFiles();
        string source = Path.Combine(files.Root, "inspection.json");
        if (initialFile != null) File.WriteAllText(source, initialFile);
        // A path in the detail is authoritative even if the same row includes a zero count.
        var result = files.SeedResult(JsonConvert.SerializeObject(new { ResultFileName = source, DefectCount = 0 }));
        Directory.CreateDirectory(files.OutputDirectory);
        File.WriteAllText(files.CsvPath, "GradeLevel,B\r\nDefectCount,2\r\n");
        byte[] priorCsv = File.ReadAllBytes(files.CsvPath);
        var context = new ViewResultContext();

        Assert.False(AlgorithmResultDataSaver.TrySave(context, result, files.OutputDirectory));
        Assert.Null(result.ViewResults);
        Assert.Equal(priorCsv, File.ReadAllBytes(files.CsvPath));
        MenuItem OpenResultMenuItem() => Assert.Single(result.ContextMenu.Items.OfType<MenuItem>(), item => Equals(item.Header, EngineResources.ScreenDefect_OpenResultFile));
        MenuItem openResult = OpenResultMenuItem();
        Assert.Equal(initialFile != null, openResult.Command.CanExecute(openResult.CommandParameter));

        File.WriteAllText(source, """{"DefectCount":3,"GradeLevel":"C"}""");
        Assert.True(AlgorithmResultDataSaver.TrySave(context, result, files.OutputDirectory));
        openResult = OpenResultMenuItem();
        Assert.True(openResult.Command.CanExecute(openResult.CommandParameter));
        Assert.Single(result.ContextMenu.Items.OfType<MenuItem>(), item => Equals(item.Header, EngineResources.Debug));
        var loaded = Assert.IsType<DetectScreenDefectsDetailViewResult>(Assert.Single(result.ViewResults));
        Assert.Equal(source, loaded.ResultFileName);
        Assert.Equal(3, loaded.DetectResult!.DefectCount);
        string[] rows = File.ReadAllLines(files.CsvPath);
        Assert.Equal(["DefectCount,2", "DefectCount,3"], rows.Where(row => row.StartsWith("DefectCount,", StringComparison.Ordinal)));
    });

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"DefectCount":null}""")]
    [InlineData("""{"DefectCount":-1}""")]
    [InlineData("""{"DefectCount":false}""")]
    [InlineData("""{"DefectCount":0.5}""")]
    [InlineData("""{"DefectCount":2147483648}""")]
    [InlineData("""{"DefectCount":0,"Defects":[{"type":"line"}]}""")]
    [InlineData("""{"DefectCount":0,"DefectCount":2}""")]
    [InlineData("""{"DefectCount":0}{}""")]
    public void InvalidInlineCountDoesNotCreateACsv(string json) => StaTest.Run(() =>
    {
        using var files = new HistoryFiles();
        var result = files.SeedResult(json);

        Assert.False(AlgorithmResultDataSaver.TrySave(new ViewResultContext(), result, files.OutputDirectory));
        Assert.Null(result.ViewResults);
        Assert.False(Directory.Exists(files.OutputDirectory));
    });

    [Theory]
    [InlineData("""{"DefectCount":0,"Defects":[]}""", 0, 0)]
    [InlineData("""{"defectcount":"0","Defects":null}""", 0, 0)]
    [InlineData("""{"DefectCount":2}""", 2, 0)]
    [InlineData("""{"DefectCount":2,"Defects":[{"type":"line","id":47}]}""", 2, 1)]
    public void ExplicitZeroAndPositiveSummariesKeepTheLegacyCsvShape(string json, int count, int rectangleCount) => StaTest.Run(() =>
    {
        using var files = new HistoryFiles();
        var result = files.SeedResult(json);

        Assert.True(AlgorithmResultDataSaver.TrySave(new ViewResultContext(), result, files.OutputDirectory));

        string[] rows = File.ReadAllLines(files.CsvPath);
        Assert.Equal($"DefectCount,{count}", rows[1]);
        Assert.Equal("id,type,x,y,width,height,area,contrast,mean_value,local_mean", rows[4]);
        Assert.Equal(rectangleCount + 5, rows.Length);
        if (rectangleCount > 0) Assert.StartsWith("1,line,", rows[5]);
    });

    [Fact]
    public void InspectionTimestampKeepsTheReportedText() => StaTest.Run(() =>
    {
        using var files = new HistoryFiles();
        var result = files.SeedResult("""{"DefectCount":0,"TimeStamp":"2026-08-01T13:15:47.123+08:00"}""");

        Assert.True(AlgorithmResultDataSaver.TrySave(new ViewResultContext(), result, files.OutputDirectory));
        Assert.Equal("TimeStamp,2026-08-01T13:15:47.123+08:00", File.ReadAllLines(files.CsvPath)[3]);
    });

    private sealed class HistoryFiles : IDisposable
    {
        private static readonly string TestRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), nameof(ScreenDefectsHistoryTests)));
        public string Root { get; } = Path.Combine(TestRoot, Guid.NewGuid().ToString("N"));
        public string OutputDirectory => Path.Combine(Root, "output");
        public string CsvPath => Path.Combine(OutputDirectory, $"Batch-A{ViewResultAlgType.ARVR_DetectScreenDefects}.csv");

        public HistoryFiles() => Directory.CreateDirectory(Root);

        public ViewResultAlg SeedResult(string json)
        {
            const int resultId = 17;
            ConnectionConfig config = new()
            {
                DbType = DbType.Sqlite, IsAutoCloseConnection = true, InitKeyType = InitKeyType.Attribute,
                ConnectionString = $"Data Source={Path.Combine(Root, "inspection.db")};Pooling=False",
            };
            using (var database = new SqlSugarClient(config))
            {
                database.CodeFirst.InitTables<DetailCommonModel>();
                database.Insertable(new DetailCommonModel { PId = resultId, ResultJson = json }).ExecuteCommand();
            }
            var endpoint = new MySqlConnectedEndpoint(_ => false, () => new SqlSugarClient(config));
            return new ViewResultAlg(new AlgResultMasterModel
            {
                Id = resultId, ImgFileType = ViewResultAlgType.ARVR_DetectScreenDefects, DatabaseEndpoint = endpoint,
            }, "Batch-A");
        }

        public void Dispose()
        {
            if (Path.GetFullPath(Root).StartsWith(TestRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                && Directory.Exists(Root))
                Directory.Delete(Root, recursive: true);
        }
    }
}
