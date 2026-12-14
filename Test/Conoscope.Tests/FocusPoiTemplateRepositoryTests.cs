using ColorVision.Database;
using ColorVision.Engine.Templates.POI;
using Conoscope.ApplicationServices.FocusPoints;
using Conoscope.Core;
using Conoscope.Presentation;
using SqlSugar;
using System.IO;

namespace Conoscope.Tests;

[Collection("Conoscope view export")]
public sealed class FocusPoiTemplateRepositoryTests : IDisposable
{
    private readonly string localPath = Path.Combine(Path.GetTempPath(), $"Conoscope-{Guid.NewGuid():N}.db");
    private readonly string serverPath = Path.Combine(Path.GetTempPath(), $"Conoscope-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        File.Delete(localPath);
        File.Delete(serverPath);
    }

    private PoiTemplateStorage Offline() => new(new LocalTemplateStore(localPath), () => false,
        () => throw new InvalidOperationException("An offline POI operation reached the server."));

    // Exercise the Engine's server transaction on a separate, disposable SQLite database.
    private SqlSugarClient OpenServer() => new(new ConnectionConfig
    {
        ConnectionString = $"Data Source={serverPath};Pooling=False", DbType = DbType.Sqlite, IsAutoCloseConnection = true,
        InitKeyType = InitKeyType.Attribute,
        ConfigureExternalServices = new ConfigureExternalServices
        {
            EntityService = (_, column) => { if (!column.IsPrimarykey) column.IsNullable = true; }
        }
    });

    private static PoiPoint Circle(string name) => new(0, -1, name, PoiShape.Circle, 120.75, 130.25, 21.5, 13.75);

    [Fact]
    public Task LocalSelectionSurvivesChannelChangesButNeverFollowsTheNextDocument() =>
        ConoscopeTestWorkspace.WithImage(view =>
        {
            FocusPoiTemplateRepository repository = new(Offline());
            Assert.Empty(repository.Load());
            var saved = repository.Save(null, 240, 240, [Circle("Original")]);
            Assert.True(PoiTemplateStorage.IsLocalId(saved.Id));

            view.RefreshRenderingFromConfig();
            var tools = view.FocusTools;
            tools.ShowTemplates(repository.Load(), null);
            tools.cbFocusPoiTemplate.SelectedIndex = 1;
            var target = Assert.IsType<PoiParam>(tools.cbFocusPoiTemplate.SelectedItem);
            var circle = Assert.Single(view.ImageView.FocusCircles);
            var persisted = ConoscopeFocusToolbar.ToPoiPoint(circle);
            Assert.Equal((120.75, 130.25, 21.5, 13.75), (persisted.PixX, persisted.PixY, persisted.PixWidth, persisted.PixHeight));

            tools.tglFocusCircleMode.IsChecked = true;
            tools.tglFocusCircleDrawTool.IsChecked = true;
            view.SetDisplayChannel(ExportChannel.X);
            tools.ShowTemplates(repository.Load(), target);
            Assert.Same(target, tools.cbFocusPoiTemplate.SelectedItem);
            Assert.Same(circle, Assert.Single(view.ImageView.FocusCircles));
            circle.Attribute.Text = "Updated";
            var updated = repository.Save(target, 240, 240, [ConoscopeFocusToolbar.ToPoiPoint(circle)]);
            Assert.Equal(saved.Id, updated.Id);
            Assert.Equal("Updated", Assert.Single(Assert.Single(repository.Load()).PoiPoints).Name);

            string path = Path.Combine(Path.GetTempPath(), $"Conoscope-{Guid.NewGuid():N}.cvcie");
            try
            {
                ConoscopeDocumentTests.WriteSample(path, 0);
                ConoscopeTestWorkspace.WaitForLoad(view, () => view.OpenConoscope(path));
                Assert.Null(tools.cbFocusPoiTemplate.SelectedItem);
                Assert.Empty(view.ImageView.FocusCircles);
                Assert.False(tools.tglFocusCircleMode.IsChecked);
                Assert.False(tools.tglFocusCircleDrawTool.IsChecked);
                Assert.False(tools.btnSaveFocusPoiTemplate.IsEnabled);
                Assert.True(view.State.CoordinateAxis.IsInteractionEnabled);
                Assert.Equal(FocusCircleInteractionMode.Browse, view.ImageView.InteractionMode);
                Assert.True(ConoscopeTestWorkspace.Document(view).HasXyzData);
            }
            finally { File.Delete(path); }
        });

    [Fact]
    public Task StaleEditorCannotReplaceAnotherEditorsPointsOrRename() => ConoscopeTestWorkspace.Run(() =>
    {
        FocusPoiTemplateRepository first = new(Offline());
        FocusPoiTemplateRepository second = new(Offline());
        first.Save(null, 240, 240, [Circle("Original")]);
        var old = Assert.Single(first.Load());
        var other = Assert.Single(second.Load());
        second.Save(other, 240, 240, [Circle("New")]);
        Assert.Throws<FocusTemplateChangedException>(() => first.Save(old, 240, 240, [Circle("Stale")]));
        Assert.Equal("Original", Assert.Single(old.PoiPoints).Name);
        var current = Assert.Single(first.Load());
        Assert.Equal("New", Assert.Single(current.PoiPoints).Name);
        other.Name = "Renamed";
        Offline().SaveMetadata(other);
        Assert.Throws<FocusTemplateChangedException>(() => first.Save(current, 240, 240, [Circle("Stale")]));
        Assert.Equal("Renamed", Assert.Single(first.Load()).Name);
    });

    [Theory]
    [InlineData(true, false, 240)]
    [InlineData(false, true, 240)]
    [InlineData(false, false, 480)]
    public Task UnrepresentedTemplateInformationRequiresAnIndependentCopy(bool mixed, bool dynamicPoints, int width) =>
        ConoscopeTestWorkspace.Run(() =>
        {
            var storage = Offline();
            var original = new PoiParam { Id = -1, Name = "Keep", Width = width, Height = 240, PoiPoints = [Circle("Original")] };
            if (mixed) original.PoiPoints.Add(new PoiPoint { PointType = PoiShape.Rect, Name = "Rectangle" });
            original.PoiConfig.IsPoiCIEFile = dynamicPoints;
            storage.Save(original);
            FocusPoiTemplateRepository repository = new(storage);
            var target = Assert.Single(repository.Load());
            Assert.False(FocusPoiTemplateRepository.CanReplace(target, 240, 240));
            Assert.Throws<FocusTemplateChangedException>(() => repository.Save(target, 240, 240, [Circle("Overwrite")]));
            var copy = repository.Save(null, 240, 240, [Circle("Copy")]);
            Assert.NotEqual(original.Id, copy.Id);
            var kept = repository.Load().Single(item => item.Id == original.Id);
            Assert.Equal("Original", kept.PoiPoints[0].Name);
            Assert.Equal(mixed ? 2 : 1, kept.PoiPoints.Count);
            Assert.Equal(width, kept.Width);
            Assert.Equal(dynamicPoints, kept.PoiConfig.IsPoiCIEFile);
        });

    [Fact]
    public Task FailedDetailInsertRollsBackBothTablesAndLeavesNoEmptyMasterOrDraftPoints() =>
        ConoscopeTestWorkspace.Run(() =>
        {
            bool connected = true;
            using var database = OpenServer();
            database.CodeFirst.InitTables<PoiMasterModel, PoiDetailModel>();
            var storage = new PoiTemplateStorage(new LocalTemplateStore(localPath), () => connected, OpenServer);
            FocusPoiTemplateRepository repository = new(storage);
            var saved = repository.Save(null, 240, 240, [Circle("Original")]);
            Assert.True(saved.Id > 0);
            var current = Assert.Single(repository.Load());
            FocusPoiTemplateRepository.LoadDetails(current);
            var original = Assert.Single(current.PoiPoints);
            Assert.Equal((120d, 130d, 21d, 13d), (original.PixX, original.PixY, original.PixWidth, original.PixHeight));

            // Make the master change observable even though Conoscope keeps the canvas size.
            var master = database.Queryable<PoiMasterModel>().Single();
            master.Remark = "untouched";
            database.Updateable(master).ExecuteCommand();
            database.Ado.ExecuteCommand("""
                CREATE TRIGGER fail_detail BEFORE INSERT ON t_scgd_algorithm_poi_template_detail
                WHEN NEW.name = 'Fail' BEGIN SELECT RAISE(ABORT, 'reject test point'); END;
                """);
            var error = Assert.ThrowsAny<Exception>(() => repository.Save(current, 240, 240, [Circle("Fail")]));
            Assert.Contains("reject test point", error.ToString());
            Assert.Same(original, Assert.Single(current.PoiPoints));
            Assert.ThrowsAny<Exception>(() => repository.Save(null, 240, 240, [Circle("Fail")]));
            Assert.Equal("untouched", database.Queryable<PoiMasterModel>().Single().Remark);
            Assert.Equal(saved.Id, Assert.Single(repository.Load()).Id);
            Assert.Equal("Original", Assert.Single(storage.ReadPoints(saved.Id)).Name);

            database.Ado.ExecuteCommand("DROP TRIGGER fail_detail");
            repository.Save(current, 240, 240, [Circle("Updated")]);
            Assert.Equal("Updated", Assert.Single(storage.ReadPoints(saved.Id)).Name);
            connected = false;
            Assert.Throws<InvalidOperationException>(() => repository.Save(null, 240, 240, [Circle("New")]));
            Assert.Throws<InvalidOperationException>(() => repository.Save(current, 240, 240, [Circle("Lost")]));
            Assert.False(File.Exists(localPath));
        });
}
