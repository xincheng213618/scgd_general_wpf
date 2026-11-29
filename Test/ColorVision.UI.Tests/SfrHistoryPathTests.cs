using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Results;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.SFR2;
using Newtonsoft.Json;
using SqlSugar;
using System.IO;
using System.Windows.Controls;
using EngineResources = ColorVision.Engine.Properties.Resources;

namespace ColorVision.UI.Tests;

public sealed class SfrHistoryPathTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("{broken")]
    [InlineData("""{"result":[{"name":"center","data":[{"id":2,"frequency":[0,0.5],"domainSamplingData":[0.75,"NaN"]}]}]}""")]
    [InlineData("""{"result":[{"name":"center","data":[{"id":2,"frequency":[0,1e999],"domainSamplingData":[0.75,0]}]}]}""")]
    public void RetryReadsCorrectedPathFromTheOriginalDatabase(string? originalJson) => StaTest.Run(() =>
    {
        const int resultId = 19;
        DirectoryInfo files = Directory.CreateTempSubdirectory("cv-sfr-history-");
        string outputDirectory = Path.Combine(files.FullName, "export");
        try
        {
            string oldFile = Path.Combine(files.FullName, "original.json");
            string correctedFile = Path.Combine(files.FullName, "recovered.json");
            string csv = Path.Combine(outputDirectory, "Batch-ASFR.csv");
            Directory.CreateDirectory(outputDirectory);
            File.WriteAllText(csv, "name,id,frequency,value\r\nprior,1,0,1\r\n");
            byte[] priorCsv = File.ReadAllBytes(csv);
            if (originalJson != null) File.WriteAllText(oldFile, originalJson);

            var config = new ConnectionConfig
            {
                DbType = DbType.Sqlite, InitKeyType = InitKeyType.Attribute, IsAutoCloseConnection = true,
                ConnectionString = $"Data Source={Path.Combine(files.FullName, "history.db")};Pooling=False",
            };
            using var database = new SqlSugarClient(config);
            database.CodeFirst.InitTables<DetailCommonModel>();
            int detailId = database.Insertable(new DetailCommonModel { PId = resultId, ResultJson = Pointer(oldFile) }).ExecuteReturnIdentity();
            int queryCount = 0;
            var endpoint = new MySqlConnectedEndpoint(_ => false, () =>
            {
                queryCount++;
                return new SqlSugarClient(config);
            });
            var result = new ViewResultAlg(new AlgResultMasterModel
            {
                Id = resultId, ImgFileType = ViewResultAlgType.SFR, version = "2.0", DatabaseEndpoint = endpoint,
            }, "Batch-A");
            var context = new ViewResultContext();

            Assert.False(AlgorithmResultDataSaver.TrySave(context, result, outputDirectory));
            Assert.Null(result.ViewResults);
            Assert.Equal(priorCsv, File.ReadAllBytes(csv));
            MenuItem select = Menu(string.Format(EngineResources.SelectResultSetFormat, "2.0"));
            MenuItem open = Menu(string.Format(EngineResources.OpenResultSetFormat, "2.0"));
            MenuItem preview = Menu(EngineResources.SfrWindowPreview);
            Assert.Equal(oldFile, Assert.IsType<string>(select.CommandParameter));
            Assert.Equal(oldFile, Assert.IsType<string>(open.CommandParameter));
            Assert.Equal(originalJson != null, open.Command.CanExecute(open.CommandParameter));
            Assert.False(preview.Command.CanExecute(preview.CommandParameter));

            File.WriteAllText(correctedFile, """
                {"result":[{"name":"recovered","data":[{"id":2,"frequency":[0.5],"domainSamplingData":[0.75]}]}]}
                """);
            string correctedMetadata = Pointer(correctedFile);
            Assert.Equal(1, database.Updateable<DetailCommonModel>().SetColumns(row => row.ResultJson == correctedMetadata)
                .Where(row => row.Id == detailId).ExecuteCommand());

            Assert.True(AlgorithmResultDataSaver.TrySave(context, result, outputDirectory));
            Assert.Equal(2, queryCount);
            var loaded = Assert.IsType<SFRDetailViewReslut>(Assert.Single(result.ViewResults));
            Assert.Equal(correctedFile, loaded.ResultFileName);
            Assert.Same(select, Menu(string.Format(EngineResources.SelectResultSetFormat, "2.0")));
            Assert.Same(open, Menu(string.Format(EngineResources.OpenResultSetFormat, "2.0")));
            Assert.Same(preview, Menu(EngineResources.SfrWindowPreview));
            Assert.Equal(correctedFile, Assert.IsType<string>(select.CommandParameter));
            Assert.Equal(correctedFile, Assert.IsType<string>(open.CommandParameter));
            Assert.Same(loaded, preview.CommandParameter);
            Assert.True(preview.Command.CanExecute(preview.CommandParameter));
            Assert.NotNull(Menu(EngineResources.Debug));
            string[] csvLines = File.ReadAllLines(csv);
            Assert.Equal(4, csvLines.Length);
            Assert.Equal("prior,1,0,1", csvLines[1]);
            Assert.StartsWith("recovered,2,", csvLines[3]);

            Assert.True(AlgorithmResultDataSaver.TrySave(context, result, outputDirectory));
            Assert.Equal(2, queryCount);
            Assert.Same(loaded, Assert.Single(result.ViewResults));

            MenuItem Menu(string header) => Assert.Single(result.ContextMenu.Items.OfType<MenuItem>(), item => Equals(item.Header, header));
        }
        finally
        {
            if (Directory.Exists(outputDirectory))
            {
                foreach (string file in Directory.EnumerateFiles(outputDirectory)) File.Delete(file);
                Directory.Delete(outputDirectory);
            }
            foreach (FileInfo file in files.EnumerateFiles()) file.Delete();
            files.Delete();
        }
    });

    [Fact]
    public void PlotInterpolatesOnlyPairedSamplesWhenArraysDifferInLength() => StaTest.Run(() =>
    {
        var plot = new Sfr2PlotControl();
        plot.SetData(new SFR2ResultFile
        {
            result =
            [
                new() { name = "empty", data = [] },
                new() { name = "center", data = [new() { id = 0, frequency = [0, 0.5, 1], domainSamplingData = [0, 1] }] },
            ],
        });

        Assert.Equal("center", Assert.Single(plot.GetPoiNames()));
        Assert.True(plot.TryEvaluateMtfAtFrequency("center-Left", 0.25, out double mtf));
        Assert.Equal(0.5, mtf);
        plot.SetShowType(Sfr2ShowType.Left);
        Assert.True(plot.TryEvaluateFrequencyAtMtf("center-Left", 0.5, out double frequency));
        Assert.Equal(0.25, frequency);
    });

    private static string Pointer(string path) => JsonConvert.SerializeObject(new ResultFile { ResultFileName = path });
}
