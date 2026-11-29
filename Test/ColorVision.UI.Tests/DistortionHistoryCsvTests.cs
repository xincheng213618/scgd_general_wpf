using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Results;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.Distortion2;
using Microsoft.VisualBasic.FileIO;
using SqlSugar;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Controls;
using EngineResources = ColorVision.Engine.Properties.Resources;

namespace ColorVision.UI.Tests;

public sealed class DistortionHistoryCsvTests
{
    private const string Header = "WriteTime,OpticDistortion_OpticRatio,OpticDistortion_T,OpticDistortion_Message,OpticDistortion_MaxErrPoint_X,OpticDistortion_MaxErrPoint_Y,Point9Distortion_TopRatio,Point9Distortion_BottomRatio,Point9Distortion_LeftRatio,Point9Distortion_RightRatio,Point9Distortion_KeyStoneHoriRatio,Point9Distortion_KeyStoneVercRatio,Point9Distortion_Message,TVDistortion_HorizontalRatio,TVDistortion_VerticalRatio,TVDistortion_Message";
    private const string ValidResult = """
        {"Optic_Distortion":{"opticRatio":"0","maxErrPoint":{"x":0},"message":"relative, \"uncalibrated\""},
         "Point9_distortion":{"leftRatio":0,"keyStoneVercRatio":-0.5},"TV_distortion":{"horizontalRatio":0,"verticalRatio":0.125}}
        """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedMasterHasNoCsvEvenWithStaleDetailAndRetainsDiagnostics(bool staleDetail) => WpfTestHost.Invoke(() =>
    {
        using var history = new History(resultCode: -1);
        if (staleDetail)
        {
            history.InsertDetail();
            File.WriteAllText(history.ResultPath, ValidResult);
        }

        Assert.True(AlgorithmResultDataSaver.CanSave(history.Result));
        Assert.False(history.TrySave());
        Assert.Empty(history.Result.ViewResults);
        Assert.False(Directory.Exists(history.OutputDirectory));
        string text = ViewHandleDistortion2.BuildResultText(history.Result);
        Assert.Contains("IncompleteGrid", text);
        Assert.Contains("MissingCount", text);
        Assert.DoesNotContain("水平 TV", text);
    });

    [Theory]
    [InlineData(null)]
    [InlineData("{bad")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"TV_distortion":{"horizontalRatio":0},"Point9_distortion":{"leftRatio":0}}""")]
    [InlineData("""{"Point9_distortion":{"topRatio":"Infinity"}}""")]
    public void InvalidResultPreservesExistingCsvAndCanRetry(string? initialFile) => WpfTestHost.Invoke(() =>
    {
        using var history = new History();
        history.InsertDetail();
        if (initialFile != null) File.WriteAllText(history.ResultPath, initialFile);
        Directory.CreateDirectory(history.OutputDirectory);
        const string oldRow = "2025-01-02 03:04:05,1,,,,,,,,,,,,,,";
        File.WriteAllText(history.CsvPath, Header + "\r\n" + oldRow, Encoding.UTF8);
        byte[] prior = File.ReadAllBytes(history.CsvPath);

        Assert.False(history.TrySave());
        Assert.Null(history.Result.ViewResults);
        Assert.Equal(prior, File.ReadAllBytes(history.CsvPath));
        MenuItem menu = Assert.Single(history.Result.ContextMenu.Items.OfType<MenuItem>(), item =>
            Equals(item.Header, string.Format(EngineResources.OpenResultSetFormat, "2.0")));
        Assert.Equal(initialFile != null, menu.Command.CanExecute(menu.CommandParameter));

        File.WriteAllText(history.ResultPath, ValidResult);
        CultureInfo previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            Assert.True(history.TrySave());
            Assert.True(history.TrySave());
        }
        finally { CultureInfo.CurrentCulture = previous; }

        Assert.True(menu.Command.CanExecute(menu.CommandParameter));
        var row = Assert.IsType<Distortion2View>(Assert.Single(history.Result.ViewResults));
        Assert.DoesNotContain("bottomRatio", row.Point9DisplayText);
        string text = ViewHandleDistortion2.BuildResultText(history.Result);
        Assert.Contains("左畸变", text);
        Assert.DoesNotContain("下畸变", text);
        using var csv = history.ReadCsv();
        Assert.Equal(Header.Split(','), csv.ReadFields());
        Assert.Equal(oldRow.Split(','), csv.ReadFields());
        AssertMeasuredRow(csv.ReadFields());
        AssertMeasuredRow(csv.ReadFields());
        Assert.True(csv.EndOfData);
    });

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void MissingOrDuplicateDetailCanRetry(int count) => WpfTestHost.Invoke(() =>
    {
        using var history = new History(resultCode: 0);
        File.WriteAllText(history.ResultPath, ValidResult);
        for (int index = 0; index < count; index++) history.InsertDetail();

        Assert.False(history.TrySave());
        Assert.Null(history.Result.ViewResults);
        Assert.False(Directory.Exists(history.OutputDirectory));

        history.Database.Deleteable<DetailCommonModel>().Where(row => row.PId == history.Result.Id).ExecuteCommand();
        history.InsertDetail();
        Assert.True(history.TrySave());
        using var csv = history.ReadCsv();
        Assert.Equal(Header.Split(','), csv.ReadFields());
        AssertMeasuredRow(csv.ReadFields());
        Assert.True(csv.EndOfData);
    });

    [Fact]
    public void GeometryOnlyCanBeInspectedAndRetriedWithoutCreatingATimestampOnlyCsv() => WpfTestHost.Invoke(() =>
    {
        using var history = new History();
        history.InsertDetail();
        File.WriteAllText(history.ResultPath, """{"Analysis":{"Geometry":{"MaximumTiltDegrees":0}}}""");

        Assert.False(history.TrySave());
        Assert.False(Directory.Exists(history.OutputDirectory));
        Assert.Contains("最大倾角", ViewHandleDistortion2.BuildResultText(history.Result));

        File.WriteAllText(history.ResultPath, ValidResult);
        Assert.True(history.TrySave());
    });

    private static void AssertMeasuredRow(string[]? row)
    {
        Assert.NotNull(row);
        Assert.True(DateTime.TryParseExact(row[0], "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out _));
        Assert.Equal(["0", "", "relative, \"uncalibrated\"", "0", "", "", "", "0", "", "", "-0.5", "", "0", "0.125", ""], row[1..]);
    }

    private sealed class History : IDisposable
    {
        private readonly FusionFixture files = new();
        private readonly ViewResultContext context = new();

        internal History(int? resultCode = null)
        {
            ConnectionConfig config = new()
            {
                DbType = DbType.Sqlite, IsAutoCloseConnection = true, InitKeyType = InitKeyType.Attribute,
                ConnectionString = $"Data Source={Path.Combine(files.Directory, "distortion.db")};Pooling=False",
            };
            Database = new SqlSugarClient(config);
            Database.CodeFirst.InitTables<DetailCommonModel>();
            Result = new ViewResultAlg
            {
                Id = 73, ResultType = ViewResultAlgType.Distortion, Version = "2.0", ResultCode = resultCode,
                ResultDesc = "IncompleteGrid",
                AlgResultMasterModel = new AlgResultMasterModel
                {
                    Params = "{\"MissingCount\":1}", DatabaseEndpoint = new MySqlConnectedEndpoint(_ => false, () => new SqlSugarClient(config)),
                },
            };
        }

        internal SqlSugarClient Database { get; }
        internal ViewResultAlg Result { get; }
        internal string ResultPath => Path.Combine(files.Directory, "distortion.json");
        internal string OutputDirectory => Path.Combine(files.Directory, "output");
        internal string CsvPath => Path.Combine(OutputDirectory, "Distortion_" + DateTime.Today.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".csv");

        internal void InsertDetail() => Database.Insertable(new DetailCommonModel
        {
            PId = Result.Id, ResultJson = JsonSerializer.Serialize(new ResultFile { ResultFileName = ResultPath }),
        }).ExecuteCommand();

        internal bool TrySave() => AlgorithmResultDataSaver.TrySave(context, Result, OutputDirectory);

        internal TextFieldParser ReadCsv()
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
