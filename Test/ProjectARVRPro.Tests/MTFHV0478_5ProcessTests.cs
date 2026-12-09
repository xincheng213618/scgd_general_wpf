using ColorVision.Engine;
using ColorVision.Engine.Templates.Jsons;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ProjectARVRPro.Exports;
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.MTF.MTFHV0478_5;
using SqlSugar;
using System.IO;

namespace ProjectARVRPro.Tests;

public sealed class MTFHV0478_5ProcessTests
{
    private const string DefaultScreen = "MTFHV0478_5";
    private static readonly (string Point, double Minimum)[] Points =
    [
        ("Center_0F", 0.6),
        ("Left_0.4F", 0.5), ("Up_0.4F", 0.5), ("Right_0.4F", 0.5), ("Down_0.4F", 0.5),
        ("Left_0.7F", 0.4), ("Right_0.7F", 0.4),
        ("LeftUp_0.85F", 0.3), ("RightUp_0.85F", 0.3), ("RightDown_0.85F", 0.3), ("LeftDown_0.85F", 0.3),
    ];

    [Fact]
    public async Task CompleteMeasurementPublishesBothAxesAtAllElevenPoints()
    {
        using var files = new MtfResults();
        files.Add(CompleteGroups());
        var context = files.CreateContext();
        var process = new MTFHV0478_5Process();

        Assert.True(await process.Execute(context));
        Assert.True(context.Result.Result);
        Assert.True(context.ObjectiveTestResult.TotalResult);

        var items = GetItems(context);
        Assert.Equal(22, items.Count);
        foreach ((string point, double minimum) in Points)
        {
            AssertItem(items[$"{point}_H"], minimum + 0.05, minimum);
            AssertItem(items[$"{point}_V"], minimum + 0.10, minimum);
        }

        var historyRows = process.GetObjectiveCsvRows(context.Result);
        Assert.Equal(22, historyRows.Count);
        Assert.All(historyRows, row =>
        {
            Assert.Equal(DefaultScreen, row.TestScreen);
            Assert.True(items.ContainsKey(row.TestItem));
            Assert.Equal("pass", row.TestResult);
        });
        Assert.Equal(22, historyRows.Select(row => row.TestItem).Distinct().Count());
        Assert.Equal(historyRows.Select(row => row.ToCsvLine()).Order(), files.ExportSzRows(context, DefaultScreen).Order());

        static void AssertItem(ObjectiveTestItem item, double value, double minimum)
        {
            Assert.Equal(value, item.Value, 12);
            Assert.Equal(minimum, item.LowLimit);
            Assert.Equal(1.0, item.UpLimit);
            Assert.Equal(string.Empty, item.Unit);
            Assert.True(item.TestResult);
        }
    }

    [Theory]
    [InlineData("Center_0F", 0.6)]
    [InlineData("Up_0.4F", 0.5)]
    [InlineData("Right_0.7F", 0.4)]
    [InlineData("LeftDown_0.85F", 0.3)]
    [InlineData("LeftDown_0.85F", 1.0)]
    [InlineData("LeftDown_0.85F", 1.01)]
    public async Task MeasuredValueOnEitherLimitOrAboveUpperLimitFailsWithoutLosingTheValue(string point, double value)
    {
        using var files = new MtfResults();
        var groups = CompleteGroups();
        Group(groups, point)["verticalAverage"] = value;
        files.Add(groups);
        var context = files.CreateContext();
        var process = new MTFHV0478_5Process();

        Assert.True(await process.Execute(context));
        Assert.False(context.Result.Result);
        Assert.False(context.ObjectiveTestResult.TotalResult);

        var items = GetItems(context);
        var failedItem = Assert.Single(items.Values, item => !item.TestResult);
        Assert.Equal($"{point}_V", failedItem.Name);
        Assert.Equal(value, failedItem.Value);
        Assert.False(failedItem.MeasurementUnavailable);
        var row = Assert.Single(process.GetObjectiveCsvRows(context.Result), item => item.TestResult == "fail");
        Assert.Equal(failedItem.Name, row.TestItem);
        Assert.NotEmpty(row.TestValue);
    }

    [Fact]
    public async Task RecipeLimitsAreIndependentlyConfigurableAndRemainStrict()
    {
        using var files = new MtfResults();
        var groups = CompleteGroups((_, _) => 0.92);
        Group(groups, "Center_0F")["horizontalAverage"] = 0.80;
        Group(groups, "Left_0.4F")["horizontalAverage"] = 0.82;
        Group(groups, "Left_0.7F")["horizontalAverage"] = 0.84;
        Group(groups, "LeftUp_0.85F")["horizontalAverage"] = 0.86;
        Group(groups, "RightUp_0.85F")["horizontalAverage"] = 0.95;
        files.Add(groups);
        var context = files.CreateContext();
        var process = new MTFHV0478_5Process();
        var recipe = process.Config.RecipeConfig;
        recipe.CenterMin = 0.80;
        recipe.Field04Min = 0.82;
        recipe.Field07Min = 0.84;
        recipe.Field085Min = 0.86;
        recipe.UpperLimit = 0.95;

        Assert.True(await process.Execute(context));
        Assert.False(context.Result.Result);
        var items = GetItems(context);
        Assert.Equal(0.80, items["Center_0F_V"].LowLimit);
        Assert.Equal(0.82, items["Down_0.4F_V"].LowLimit);
        Assert.Equal(0.84, items["Right_0.7F_V"].LowLimit);
        Assert.Equal(0.86, items["LeftDown_0.85F_V"].LowLimit);
        Assert.All(items.Values, item => Assert.Equal(0.95, item.UpLimit));
        Assert.Equal(new[] { "Center_0F_H", "LeftUp_0.85F_H", "Left_0.4F_H", "Left_0.7F_H", "RightUp_0.85F_H" }.Order(),
            items.Values.Where(item => !item.TestResult).Select(item => item.Name).Order());
    }

    [Theory]
    [InlineData("point")]
    [InlineData("missing horizontal")]
    [InlineData("non-finite vertical")]
    public async Task MissingMeasurementsKeepTwentyTwoRowsAndMakeUnavailableAxesBlankFailures(string missing)
    {
        const string point = "LeftDown_0.85F";
        using var files = new MtfResults();
        var groups = CompleteGroups();
        var group = Group(groups, point);
        if (missing == "point")
            group.Remove();
        else if (missing == "missing horizontal")
            group.Remove("horizontalAverage");
        else
            group["verticalAverage"] = "NaN";
        files.Add(groups);
        var context = files.CreateContext();
        var process = new MTFHV0478_5Process();

        Assert.False(await process.Execute(context));
        Assert.False(context.Result.Result);
        Assert.False(context.ObjectiveTestResult.TotalResult);

        var items = GetItems(context);
        Assert.Equal(22, items.Count);
        var history = process.GetObjectiveCsvRows(context.Result);
        Assert.Equal(22, history.Count);
        var sz = files.ExportSzRows(context, DefaultScreen);
        Assert.Equal(22, sz.Length);

        string[] missingItems = missing switch
        {
            "point" => [$"{point}_H", $"{point}_V"],
            "missing horizontal" => [$"{point}_H"],
            _ => [$"{point}_V"],
        };
        Assert.Equal(missingItems.Order(), items.Values.Where(item => item.MeasurementUnavailable).Select(item => item.Name).Order());
        Assert.Equal(missingItems.Order(), history.Where(row => row.TestResult == "fail").Select(row => row.TestItem).Order());
        foreach (string name in missingItems)
        {
            var row = Assert.Single(history, item => item.TestItem == name);
            Assert.Empty(row.TestValue);
            Assert.Empty(row.MetricValue);
            Assert.Contains(row.ToCsvLine(), sz);
        }
    }

    [Fact]
    public async Task SzOutputsAllConfiguredMtfGroupsAndIdentifiesDuplicateKeysBeforeRun()
    {
        using var files = new MtfResults();
        var context = files.CreateContext();
        var group = new ProcessGroup();
        foreach (var (key, value) in new[] { ("MTF_R", 0.75), ("MTF_G", 0.8), ("MTF_B", 0.85) })
        {
            files.Add(CompleteGroups((_, _) => value), name: key);
            var process = new MTFHV0478_5Process { Config = new() { ResultName = key, OutputKey = key } };
            group.ProcessMetas.Add(new ProcessMeta { Name = key, Process = process });
            Assert.True(await process.Execute(context));
            Assert.Equal(22, GetItems(context, key).Count);
        }

        Assert.Null(group.GetDuplicateMtfOutputKeyError());
        Assert.Equal(3, context.ObjectiveTestResult.MTFHV0478_5TestResults!.Count);
        foreach (ProcessMeta step in group.ProcessMetas)
            Assert.Equal(22, files.ExportSzRows(context, step.Name).Length);

        var last = (MTFHV0478_5Process)group.ProcessMetas[2].Process!;
        last.Config.OutputKey = " mtf_r ";
        string error = Assert.IsType<string>(group.GetDuplicateMtfOutputKeyError());
        Assert.Contains("MTF_R", error, StringComparison.Ordinal);
        Assert.Contains("MTF_B", error, StringComparison.Ordinal);
        group.ProcessMetas[2].IsEnabled = false;
        Assert.Null(group.GetDuplicateMtfOutputKeyError());
    }

    [Fact]
    public async Task ScopedMasterSuppliesValuesAndMissingFileCannotReuseOtherMasterOrStaleData()
    {
        using var files = new MtfResults();
        string selectedPath = files.Add(CompleteGroups((_, _) => 0.78), name: "LionMtf");
        files.Add(CompleteGroups((_, _) => 0.25), name: "OtherMtf", resultCode: 7);
        var context = files.CreateContext();
        var process = new MTFHV0478_5Process();
        process.Config.ResultName = "LionMtf";
        process.Config.OutputKey = "SZ Lion";

        Assert.True(await process.Execute(context));
        Assert.True(context.Result.Result);
        Assert.All(GetItems(context, "SZ Lion").Values, item => Assert.Equal(0.78, item.Value));
        Assert.False(context.ObjectiveTestResult.MTFHV0478_5TestResults!.ContainsKey(DefaultScreen));
        Assert.All(process.GetObjectiveCsvRows(context.Result), row => Assert.Equal("SZ Lion", row.TestScreen));

        File.Delete(selectedPath);

        Assert.False(await process.Execute(context));
        Assert.False(context.Result.Result);
        Assert.False(context.ObjectiveTestResult.TotalResult);
        var items = GetItems(context, "SZ Lion");
        Assert.Equal(22, items.Count);
        Assert.All(items.Values, item => Assert.True(item.MeasurementUnavailable));
        var history = process.GetObjectiveCsvRows(context.Result);
        Assert.Equal(22, history.Count);
        Assert.All(history, row => Assert.Empty(row.TestValue));
    }

    [Fact]
    public async Task AutoSelectionDoesNotReuseAnOlderSameNamedResultWhenTheNewerFileIsMissing()
    {
        using var files = new MtfResults();
        files.Add(CompleteGroups(), name: "LionMtf");
        string unavailablePath = files.Add(CompleteGroups(), name: "LionMtf");
        File.Delete(unavailablePath);
        var process = new MTFHV0478_5Process();
        var context = files.CreateContext();

        Assert.False(await process.Execute(context));
        Assert.Contains("同名", context.Result.Msg, StringComparison.Ordinal);
        Assert.All(GetItems(context).Values, item => Assert.True(item.MeasurementUnavailable));
    }

    [Theory]
    [InlineData("""{"Algorithm":"StripeMtf","Parameters":{"PercentageDisplay":true}}""")]
    [InlineData("""{"CalcMethod":0,"PercentageDisplay":true}""")]
    public async Task PercentageDisplaySourceIsComparedAsRatioWithoutClamping(string parameters)
    {
        using var files = new MtfResults();
        var groups = CompleteGroups((minimum, _) => 100 * (minimum + 0.10));
        Group(groups, "Center_0F")["verticalAverage"] = 101;
        files.Add(groups, parameters: parameters);
        var context = files.CreateContext();
        var process = new MTFHV0478_5Process();

        Assert.True(await process.Execute(context));
        Assert.False(context.Result.Result);
        Assert.False(context.ObjectiveTestResult.TotalResult);
        var items = GetItems(context);
        Assert.Equal(0.70, items["Center_0F_H"].Value, 12);
        Assert.Equal(0.60, items["Center_0F_H"].LowLimit);
        var failedItem = Assert.Single(items.Values, item => !item.TestResult);
        Assert.Equal("Center_0F_V", failedItem.Name);
        Assert.Equal(1.01, failedItem.Value);
    }

    private static Dictionary<string, ObjectiveTestItem> GetItems(IProcessExecutionContext context, string screen = DefaultScreen) =>
        context.ObjectiveTestResult.MTFHV0478_5TestResults![screen].Items.ToDictionary(item => item.Name, StringComparer.Ordinal);

    private static JArray CompleteGroups(Func<double, bool, double>? value = null)
    {
        value ??= (minimum, horizontal) => minimum + (horizontal ? 0.05 : 0.10);
        return new JArray(Points.Select(point => new JObject
        {
            ["name"] = point.Point,
            ["horizontalAverage"] = value(point.Minimum, true),
            ["verticalAverage"] = value(point.Minimum, false),
        }));
    }

    private static JObject Group(JArray groups, string point) =>
        groups.OfType<JObject>().Single(group => (string?)group["name"] == point);

    private sealed class MtfResults : IDisposable
    {
        private const int BatchId = 31;
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("cv-mtf-0478-5-");

        public MtfResults()
        {
            using var database = Open();
            database.CodeFirst.InitTables(typeof(AlgResultMasterModel), typeof(DetailCommonModel), typeof(MeasureResultImgModel));
        }

        public string Add(JArray groups, string? name = null, int resultCode = 0, string? parameters = null)
        {
            using var database = Open();
            int masterId = database.Insertable(new AlgResultMasterModel
            {
                BatchId = BatchId, ImgFileType = ViewResultAlgType.MTF, version = "2.0", TName = name,
                ResultCode = resultCode, Params = parameters, CreateDate = new DateTime(2026, 1, 1),
            }).ExecuteReturnIdentity();
            string path = Path.Combine(directory.FullName, $"{masterId}.json");
            File.WriteAllText(path, new JObject { ["resultChild"] = groups }.ToString(Formatting.None));
            database.Insertable(new DetailCommonModel
            {
                PId = masterId, ResultJson = JsonConvert.SerializeObject(new ResultFile { ResultFileName = path }),
            }).ExecuteCommand();
            return path;
        }

        public IProcessExecutionContext CreateContext() => new(Open)
        {
            Batch = new MeasureBatchModel { Id = BatchId },
            Result = new ProjectARVRReuslt(),
            ObjectiveTestResult = new ObjectiveTestResult(),
        };

        public string[] ExportSzRows(IProcessExecutionContext context, string screen)
        {
            string path = CustomTestResultExportService.Export(new ObjectiveTestResultExportContext
            {
                Result = context.ObjectiveTestResult, SerialNumber = "SZ-MTF", BaseFileName = "SZ-MTF", OutputDirectory = directory.FullName,
            }, CustomTestResultOutputProfile.SZ_CSV);
            return File.ReadLines(path).Where(line => line.StartsWith($"{screen},", StringComparison.Ordinal)).ToArray();
        }

        private SqlSugarClient Open() => new(new ConnectionConfig
        {
            ConnectionString = $"Data Source={Path.Combine(directory.FullName, "batch.db")};Pooling=False",
            DbType = DbType.Sqlite,
            IsAutoCloseConnection = true,
            InitKeyType = InitKeyType.Attribute,
        });

        public void Dispose()
        {
            foreach (FileInfo file in directory.EnumerateFiles()) file.Delete();
            directory.Delete();
        }
    }
}
