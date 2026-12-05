using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Results;
using ColorVision.Engine.Templates.Jsons.BinocularFusion;
using Microsoft.VisualBasic.FileIO;
using SqlSugar;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Controls;
using EngineResources = ColorVision.Engine.Properties.Resources;

namespace ColorVision.UI.Tests;

public sealed class BinocularFusionHistoryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EmptyOrUnavailableOriginalDatabaseDoesNotExportAndSameResultCanRetry(bool startsUnavailable) => WpfTestHost.Invoke(() =>
    {
        using var files = new FusionFixture();
        string outputDirectory = Path.Combine(files.Directory, "export");
        string output = Path.Combine(outputDirectory, "ARVR_BinocularFusion.csv");
        const string existingCsv = "prior data\r\n";
        if (startsUnavailable)
        {
            Directory.CreateDirectory(outputDirectory);
            File.WriteAllText(output, existingCsv, Encoding.UTF8);
        }
        byte[]? previous = File.Exists(output) ? File.ReadAllBytes(output) : null;

        var config = new ConnectionConfig
        {
            DbType = DbType.Sqlite,
            InitKeyType = InitKeyType.Attribute,
            IsAutoCloseConnection = true,
            ConnectionString = $"Data Source={Path.Combine(files.Directory, "binocular.db")};Pooling=False",
        };
        using var database = new SqlSugarClient(config);
        database.CodeFirst.InitTables<BinocularFusionModel>();
        bool available = !startsUnavailable;
        var endpoint = new MySqlConnectedEndpoint(_ => false, () => available
            ? new SqlSugarClient(config)
            : throw new IOException("Original measurement database is temporarily unavailable."));
        var result = new ViewResultAlg
        {
            Id = 51,
            ResultType = ViewResultAlgType.ARVR_BinocularFusion,
            AlgResultMasterModel = new AlgResultMasterModel { DatabaseEndpoint = endpoint },
        };
        var context = new ViewResultContext();

        Assert.False(AlgorithmResultDataSaver.TrySave(context, result, outputDirectory));
        Assert.False(AlgorithmResultDataSaver.TrySave(context, result, outputDirectory));
        Assert.Null(result.ViewResults);
        if (previous == null)
            Assert.False(Directory.Exists(outputDirectory));
        else
            Assert.Equal(previous, File.ReadAllBytes(output));

        int zeroId = database.Insertable(new BinocularFusionModel { PId = result.Id }).ExecuteReturnIdentity();
        int otherId = database.Insertable(new BinocularFusionModel
        {
            PId = result.Id,
            CrossMarkCenterX = 1.25f,
            CrossMarkCenterY = 2,
            XDegree = -0.5f,
            YDegree = 0,
            ZDegree = 3,
        }).ExecuteReturnIdentity();
        available = true;
        CultureInfo originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            Assert.True(AlgorithmResultDataSaver.TrySave(context, result, outputDirectory));
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }

        Assert.Equal(2, result.ViewResults.Count);
        Assert.Single(result.ContextMenu.Items.OfType<MenuItem>(), item => Equals(item.Header, EngineResources.Debug));
        if (previous != null) Assert.True(File.ReadAllBytes(output).AsSpan().StartsWith(previous));
        Assert.EndsWith(Environment.NewLine + Environment.NewLine + Environment.NewLine, File.ReadAllText(output));
        using var csv = new TextFieldParser(output, Encoding.UTF8) { HasFieldsEnclosedInQuotes = true };
        csv.SetDelimiters(",");
        if (previous != null) Assert.Equal(["prior data"], csv.ReadFields());
        Assert.Equal(["id", EngineResources.CenterPointX, EngineResources.CenterPointY, EngineResources.AxisX, EngineResources.AxisY, EngineResources.AxisZ], csv.ReadFields());
        var rows = new[] { Assert.IsType<string[]>(csv.ReadFields()), Assert.IsType<string[]>(csv.ReadFields()) }.ToDictionary(row => row[0]);
        Assert.Equal(["0", "0", "0", "0", "0"], rows[zeroId.ToString(CultureInfo.InvariantCulture)][1..]);
        Assert.Equal(["1,25", "2", "-0,5", "0", "3"], rows[otherId.ToString(CultureInfo.InvariantCulture)][1..]);
        Assert.True(csv.EndOfData);
    });

    [Fact]
    public void ExportRejectsNonfiniteMeasurementBeforeCreatingCsv()
    {
        using var files = new FusionFixture();
        string outputDirectory = Path.Combine(files.Directory, "export");
        var result = new ViewResultAlg
        {
            Id = 52,
            ResultType = ViewResultAlgType.ARVR_BinocularFusion,
            ViewResults = [new BinocularFusionModel(), new BinocularFusionModel { ZDegree = float.NaN }],
        };

        Assert.False(AlgorithmResultDataSaver.TrySave(new ViewResultContext(), result, outputDirectory));
        Assert.False(Directory.Exists(outputDirectory));
    }
}
