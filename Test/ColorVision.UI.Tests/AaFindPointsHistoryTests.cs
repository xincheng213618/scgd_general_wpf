using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Services;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.AAFindPoints;
using Newtonsoft.Json;
using SqlSugar;
using System.IO;
using System.Windows.Controls;

namespace ColorVision.UI.Tests;

public sealed class AaFindPointsHistoryTests
{
    [Theory]
    [InlineData(0, null)]
    [InlineData(2, null)]
    [InlineData(1, null)]
    [InlineData(1, "{broken")]
    [InlineData(1, "null")]
    [InlineData(1, "{}", true)]
    [InlineData(1, """{"corner":null}""", true)]
    [InlineData(1, """{"corner":[{"x":1,"y":2}]}""", true)]
    [InlineData(1, """{"corner":[null,{"x":2,"y":1},{"x":2,"y":2},{"x":1,"y":2}]}""", true)]
    [InlineData(1, """{"corner":[{"y":1},{"x":2,"y":1},{"x":2,"y":2},{"x":1,"y":2}]}""", true)]
    [InlineData(1, """{"corner":[{"x":1},{"x":2,"y":1},{"x":2,"y":2},{"x":1,"y":2}]}""", true)]
    public void RepairingTheOriginalDetailRestoresTheSameHistoryPreview(int initialCount, string? initialJson, bool repairInPlace = false) => StaTest.Run(() =>
    {
        DirectoryInfo files = Directory.CreateTempSubdirectory("cv-aa-history-");
        try
        {
            const int resultId = 37;
            string oldPath = Path.Combine(files.FullName, "old.json");
            if (initialJson != null) File.WriteAllText(oldPath, initialJson);
            var config = new ConnectionConfig
            {
                DbType = DbType.Sqlite, InitKeyType = InitKeyType.Attribute, IsAutoCloseConnection = true,
                ConnectionString = $"Data Source={Path.Combine(files.FullName, "history.db")};Pooling=False",
            };
            using var database = new SqlSugarClient(config);
            database.CodeFirst.InitTables<DetailCommonModel>();
            for (int i = 0; i < initialCount; i++) AddDetail(oldPath);

            int databaseReads = 0;
            var endpoint = new MySqlConnectedEndpoint(_ => false, () =>
            {
                databaseReads++;
                return new SqlSugarClient(config);
            });
            var result = new ViewResultAlg(new AlgResultMasterModel
            {
                Id = resultId, ImgFileType = ViewResultAlgType.ARVR_AAFindPoints, version = "AA", DatabaseEndpoint = endpoint,
            }, "Batch-A");
            var grid = new GridView();
            var context = new ViewResultContext
            {
                ListView = new ListView { View = grid, ItemsSource = new[] { "stale result" } },
                LeftGridViewColumnVisibilitys = new(),
            };
            grid.Columns.Add(new GridViewColumn { Header = "stale result" });
            var handler = new ViewHandleAAFindPoints();

            handler.Load(context, result);
            Assert.Null(result.ViewResults);
            handler.Handle(context, result);
            Assert.Null(context.ListView.ItemsSource);
            Assert.Empty(grid.Columns);
            var oldCommands = CommandsFor(oldPath);
            Assert.Equal(initialCount == 1 ? 2 : 0, oldCommands.Length);
            Assert.All(oldCommands, item => Assert.Equal(initialJson != null, item.Command.CanExecute(item.CommandParameter)));

            string repairedPath = repairInPlace ? oldPath : Path.Combine(files.FullName, "recovered.json");
            File.WriteAllText(repairedPath, """
                {
                  "Points": {"location":[{"id":99,"x":999,"y":888}],"nummber_x":1,"nummber_y":1},
                  "corner": [{"id":3,"x":0,"y":0},{"id":2,"x":210,"y":0},
                             {"id":1,"x":210,"y":120},{"id":0,"x":0,"y":120}]
                }
                """);
            if (!repairInPlace)
            {
                database.Deleteable<DetailCommonModel>().Where(row => row.PId == resultId).ExecuteCommand();
                AddDetail(repairedPath);
            }

            handler.Load(context, result);
            var loaded = Assert.IsType<AAFindPointsViewReslut>(Assert.Single(result.ViewResults));
            Assert.Equal(repairedPath, loaded.ResultFileName);
            Assert.Equal(999, Assert.Single(loaded.AAFindPoint!.Points!.Location).X);
            Assert.Equal(new[] { 3, 2, 1, 0 }, loaded.LightAreaModels.Select(corner => corner.Id));
            Assert.Equal(new[] { 0f, 210f, 210f, 0f }, loaded.LightAreaModels.Select(corner => corner.PosX));
            Assert.Equal(new[] { 0f, 0f, 120f, 120f }, loaded.LightAreaModels.Select(corner => corner.PosY));
            Assert.All(loaded.LightAreaModels, corner => Assert.Equal(resultId, corner.Pid));
            if (!repairInPlace) Assert.Empty(CommandsFor(oldPath));
            var repairedCommands = CommandsFor(repairedPath);
            Assert.Equal(2, repairedCommands.Length);
            Assert.All(repairedCommands, item => Assert.True(item.Command.CanExecute(item.CommandParameter)));
            if (initialCount == 1) Assert.Equal(oldCommands, repairedCommands);

            handler.Load(context, result);
            Assert.Same(loaded, Assert.Single(result.ViewResults));
            Assert.Equal(2, databaseReads);

            void AddDetail(string path) => database.Insertable(new DetailCommonModel
            {
                PId = resultId, ResultJson = JsonConvert.SerializeObject(new ResultFile { ResultFileName = path }),
            }).ExecuteCommand();

            MenuItem[] CommandsFor(string path) => result.ContextMenu.Items.OfType<MenuItem>()
                .Where(item => Equals(item.CommandParameter, path)).ToArray();
        }
        finally
        {
            foreach (FileInfo file in files.EnumerateFiles()) file.Delete();
            files.Delete();
        }
    });
}
