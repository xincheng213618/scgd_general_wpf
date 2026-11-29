using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Results;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.Ghost2;
using Newtonsoft.Json;
using SqlSugar;
using System.IO;
using System.Windows.Controls;
using EngineResources = ColorVision.Engine.Properties.Resources;

namespace ColorVision.UI.Tests;

public sealed class GhostHistoryTests
{
    private const string RawJson = "{\r\n  \"Analysis\": {\"message\": \"Recovered\"}\r\n}";

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void CorrectingDetailCountRestoresTheSameResultAndFileMenus(int initialCount) => StaTest.Run(() =>
    {
        using var history = new History();
        string sourcePath = Path.Combine(history.Root, "ghost.json");
        File.WriteAllText(sourcePath, RawJson);
        for (int i = 0; i < initialCount; i++) history.AddDetail(sourcePath);

        Assert.False(history.TrySave());
        Assert.Null(history.Result.ViewResults);
        Assert.False(Directory.Exists(history.OutputDirectory));
        Assert.Empty(history.FileCommands(sourcePath));
        var debug = history.DebugCommand;
        Assert.True(debug.Command.CanExecute(debug.CommandParameter));

        history.RemoveDetails();
        history.AddDetail(sourcePath);

        Assert.True(history.TrySave());
        Assert.Equal(RawJson, File.ReadAllText(history.OutputFile));
        Assert.Equal(sourcePath, Assert.IsType<GhostView>(Assert.Single(history.Result.ViewResults)).ResultFileName);
        Assert.Same(debug, history.DebugCommand);
        Assert.Equal(2, history.FileCommands(sourcePath).Length);
    });

    [Theory]
    [InlineData(null)]
    [InlineData("{broken")]
    [InlineData("[]")]
    public void CorrectedFilePointerRetargetsExistingRawCommands(string? originalJson) => StaTest.Run(() =>
    {
        using var history = new History();
        string oldPath = Path.Combine(history.Root, "old.json");
        if (originalJson != null) File.WriteAllText(oldPath, originalJson);
        history.AddDetail(oldPath);

        Assert.False(history.TrySave());
        Assert.Null(history.Result.ViewResults);
        Assert.False(Directory.Exists(history.OutputDirectory));
        var rawCommands = history.FileCommands(oldPath);
        Assert.Equal(2, rawCommands.Length);
        Assert.All(rawCommands, item => Assert.Equal(originalJson != null, item.Command.CanExecute(item.CommandParameter)));
        var debug = history.DebugCommand;
        Assert.False(history.TrySave());
        Assert.Equal(rawCommands, history.FileCommands(oldPath));
        Assert.Same(debug, history.DebugCommand);

        string correctedPath = Path.Combine(history.Root, "corrected.json");
        File.WriteAllText(correctedPath, RawJson);
        history.RemoveDetails();
        history.AddDetail(correctedPath);

        Assert.True(history.TrySave());
        Assert.Equal(RawJson, File.ReadAllText(history.OutputFile));
        var detail = Assert.IsType<GhostView>(Assert.Single(history.Result.ViewResults));
        Assert.Equal(correctedPath, detail.ResultFileName);
        Assert.Equal("Recovered", detail.GhostReslut.Analysis.Message);
        Assert.Empty(history.FileCommands(oldPath));
        Assert.Equal(rawCommands, history.FileCommands(correctedPath));
        Assert.All(rawCommands, item => Assert.True(item.Command.CanExecute(item.CommandParameter)));
        Assert.Same(debug, history.DebugCommand);
    });

    private sealed class History : IDisposable
    {
        private const int ResultId = 19;
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("cv-ghost-history-");
        private readonly SqlSugarClient database;
        private readonly ViewResultContext context = new();

        internal History()
        {
            var config = new ConnectionConfig
            {
                DbType = DbType.Sqlite, InitKeyType = InitKeyType.Attribute, IsAutoCloseConnection = true,
                ConnectionString = $"Data Source={Path.Combine(Root, "history.db")};Pooling=False",
            };
            database = new SqlSugarClient(config);
            database.CodeFirst.InitTables<DetailCommonModel>();
            Result = new ViewResultAlg(new AlgResultMasterModel
            {
                Id = ResultId, ImgFileType = ViewResultAlgType.Ghost, version = "2.0",
                DatabaseEndpoint = new MySqlConnectedEndpoint(_ => false, () => new SqlSugarClient(config)),
            }, "Batch-A");
        }

        internal string Root => directory.FullName;
        internal string OutputDirectory => Path.Combine(Root, "export");
        internal string OutputFile => Path.Combine(OutputDirectory, "Batch-AGhost.json");
        internal ViewResultAlg Result { get; }
        internal MenuItem DebugCommand => Assert.Single(MenuItems, item => Equals(item.Header, EngineResources.Debug));
        private IEnumerable<MenuItem> MenuItems => Result.ContextMenu.Items.OfType<MenuItem>();

        internal bool TrySave() => AlgorithmResultDataSaver.TrySave(context, Result, OutputDirectory);

        internal void AddDetail(string path) => database.Insertable(new DetailCommonModel
        {
            PId = ResultId, ResultJson = JsonConvert.SerializeObject(new ResultFile { ResultFileName = path }),
        }).ExecuteCommand();

        internal void RemoveDetails() => database.Deleteable<DetailCommonModel>().Where(row => row.PId == ResultId).ExecuteCommand();

        internal MenuItem[] FileCommands(string path) => MenuItems.Where(item => Equals(item.CommandParameter, path)).ToArray();

        public void Dispose()
        {
            database.Dispose();
            if (Directory.Exists(OutputDirectory))
            {
                foreach (string file in Directory.EnumerateFiles(OutputDirectory)) File.Delete(file);
                Directory.Delete(OutputDirectory);
            }
            foreach (FileInfo file in directory.EnumerateFiles()) file.Delete();
            directory.Delete();
        }
    }
}
