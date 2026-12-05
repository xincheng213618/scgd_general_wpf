using ColorVision.Core;
using ColorVision.Engine;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Algorithm.Views;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.Devices.Camera.Views;
using ColorVision.Engine.Services.Results;
using ColorVision.Engine.Templates.Jsons.RingGhost;
using ColorVision.Database;
using ColorVision.UI.Sorts;
using Microsoft.VisualBasic.FileIO;
using Newtonsoft.Json;
using SqlSugar;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows.Controls;

namespace ColorVision.UI.Tests;

public sealed class ResultHistoryTests
{
    [Fact]
    public void SavingSelectedDataPreservesLockedOutputAndContinuesAfterFailures()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("cv-result-save-");
        try
        {
            string lockedPath = Path.Combine(directory.FullName, "locked_Ghost.json");
            File.WriteAllText(lockedPath, "previous result");
            var missingDetails = CreateRingGhostResult(11, "missing");
            missingDetails.ViewResults.Clear();
            var locked = CreateRingGhostResult(12, "locked");
            var valid = CreateRingGhostResult(13, "valid");
            // This result has a filename component that Windows cannot publish.
            var oversizedFilename = CreateRingGhostResult(14, new string('x', 256));
            var context = new ViewResultContext();
            using (File.Open(lockedPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert.Equal(new[] { 11, 14 }, AlgorithmResultDataSaver.SaveSelected(context, [missingDetails, locked, oversizedFilename, valid], directory.FullName));
                Assert.Equal("previous result", File.ReadAllText(lockedPath));
                Assert.False(File.Exists(Path.Combine(directory.FullName, "missing_Ghost.json")));
                Assert.Contains("\"GMR2\":0.5", File.ReadAllText(Path.Combine(directory.FullName, "locked_Ghost_result-Ghost-12.json")));
                Assert.Contains("\"GMR1\":1.25", File.ReadAllText(Path.Combine(directory.FullName, "valid_Ghost.json")));
                Assert.Empty(directory.EnumerateFiles("*.cv-side-data.tmp"));
            }
        }
        finally
        {
            foreach (FileInfo file in directory.EnumerateFiles()) file.Delete();
            directory.Delete();
        }
    }

    [Fact]
    public void SavingRingGhostResultsWithTheSameBatchKeepsBothMeasurements()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("cv-ring-ghost-export-");
        try
        {
            var first = CreateRingGhostResult(11, "LOT-42");
            var second = CreateRingGhostResult(12, "LOT-42", 2.5, 0.25);

            Assert.Empty(AlgorithmResultDataSaver.SaveSelected(new ViewResultContext(), [first, second], directory.FullName));
            Assert.Equal("{\"GMR1\":1.25,\"GMR2\":0.5}", File.ReadAllText(Path.Combine(directory.FullName, "LOT-42_Ghost.json")));
            Assert.Equal("{\"GMR1\":2.5,\"GMR2\":0.25}", File.ReadAllText(Path.Combine(directory.FullName, "LOT-42_Ghost_result-Ghost-12.json")));
            Assert.Equal(2, directory.EnumerateFiles().Count());
        }
        finally
        {
            foreach (FileInfo file in directory.EnumerateFiles()) file.Delete();
            directory.Delete();
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("code-16bit")]
    public void NonPhotometricHistoryExportsOnlyReferenceRatios(string? signalUnit)
    {
        var result = new LocalRingGhostResult { GMR1 = .27, GMR2 = .20, SignalUnit = signalUnit };
        var ratios = result.GetOutputRatios();
        Assert.Equal(.27, ratios["ReferenceRatio1Percent"]);
        Assert.Equal(.20, ratios["ReferenceRatio2Percent"]);
        Assert.DoesNotContain("GMR1", ratios.Keys);
        Assert.DoesNotContain("GMR2", ratios.Keys);
    }

    private static ViewResultAlg CreateRingGhostResult(int id, string batch, double gmr1 = 1.25, double gmr2 = 0.5) => new()
    {
        Id = id,
        Batch = batch,
        ResultType = ViewResultAlgType.Ghost,
        Version = LocalRingGhostResult.ResultVersion,
        ViewResults =
        [
            new RingGhostView
            {
                Measurement = new LocalRingGhostResult { GMR1 = gmr1, GMR2 = gmr2, SignalUnit = "luminance" },
                ResultFilePath = string.Empty
            }
        ]
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AlgorithmHistoryCsvKeepsValuesUnderTheirHeaders(bool quotedFields)
    {
        var result = new ViewResultAlg
        {
            Id = 17,
            CreateTime = new DateTime(2026, 1, 20, 13, 42, 51),
            ResultType = ViewResultAlgType.POI_XYZ,
            ResultDesc = quotedFields ? "亮度,\"通过\"\r\n第二行" : "通过",
            FilePath = quotedFields ? @"D:\captures\left,right.cvcie" : @"D:\captures\left.cvcie",
            POITemplateName = "Standard POI",
            ResultImagFile = @"D:\captures\result.png",
            TotalTime = 357,
            Batch = quotedFields ? "LOT-1,2" : "LOT-1"
        };
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        AlgorithmView.WriteHistoryCsv(output, [result]);
        using var parser = new TextFieldParser(new StringReader(output.ToString())) { HasFieldsEnclosedInQuotes = true };
        parser.SetDelimiters(",");

        string[] headers = Assert.IsType<string[]>(parser.ReadFields());
        string[] values = Assert.IsType<string[]>(parser.ReadFields());
        Assert.Equal(result.CreateTime?.ToString(), values[1]);
        Assert.Equal([
            ColorVision.Engine.Properties.Resources.SerialNumber1, ColorVision.Engine.Properties.Resources.CreateTime,
            "ResultType", "ResultDesc", ColorVision.Engine.Properties.Resources.File, ColorVision.Engine.Properties.Resources.Template,
            "img_result", ColorVision.Engine.Properties.Resources.Duration, ColorVision.Engine.Properties.Resources.BatchNumber
        ], headers);
        Assert.Equal([
            "17", result.CreateTime?.ToString(), "POI_XYZ", result.ResultDesc, result.FilePath,
            result.POITemplateName, result.ResultImagFile, "357", result.Batch
        ], values);
        Assert.True(parser.EndOfData);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StreamingHistoryStaysBoundedAndSortedDisplayDoesNotChangeRetention(bool prepend)
    {
        var history = new ResultHistoryCollection<Row>(row => row.Id, 3);
        history.CollectionChanged += (_, _) => Assert.InRange(history.Count, 0, 3);
        for (int id = 1; id <= 20; id++)
        {
            if (prepend) history.Insert(0, new Row { Id = id });
            else history.Add(new Row { Id = id });
            if (history.Count > 1) history.Move(0, history.Count - 1);
        }
        Assert.Equal(new[] { 18, 19, 20 }, history.Select(row => row.Id).Order());
        history.Add(new Row { Id = 20 });
        history.Add(new Row { Id = 2 });
        Assert.Equal(new[] { 18, 19, 20 }, history.Select(row => row.Id).Order());
        history.MaxCount = 1;
        Assert.Equal(20, Assert.Single(history).Id);
        history.Clear();
        Assert.False(history.ContainsId(20));
        history.Add(new Row { Id = 2 });
        Assert.Equal(2, Assert.Single(history).Id);
    }

    [Fact]
    public void DeletingAndReplacingRowsKeepTheDeduplicationIndexConsistent()
    {
        var history = new ResultHistoryCollection<Row>(row => row.Id, 3) { new() { Id = 1 }, new() { Id = 2 } };
        history.RemoveAt(0);
        history.Add(new Row { Id = 1 });
        history[0] = new Row { Id = 3 };
        Assert.False(history.ContainsId(2));
        Assert.True(history.ContainsId(3));
        Assert.Throws<InvalidOperationException>(() => history[0] = new Row { Id = 1 });
        Assert.Equal(new[] { 3, 1 }, history.Select(row => row.Id));
    }

    [Fact]
    public void EvictingASelectedResultClearsTheListSelection()
    {
        WpfTestHost.Invoke(() =>
        {
            var history = new ResultHistoryCollection<Row>(row => row.Id, 1) { new() { Id = 1 } };
            ListView list = new() { ItemsSource = history, SelectedItem = history[0] };
            history.Add(new Row { Id = 2 });
            Assert.Null(list.SelectedItem);
            Assert.Equal(-1, list.SelectedIndex);
            Assert.Equal(2, Assert.IsType<Row>(Assert.Single(list.Items.Cast<object>())).Id);
            list.ItemsSource = null;
        });
    }

    [Theory]
    [InlineData(999, false)]
    [InlineData(1000, true)]
    public void SortingKeepsStableOrderAndTheSelectedHistoryRows(int count, bool batchSort)
    {
        WpfTestHost.Invoke(() =>
        {
            var history = new ResultHistoryCollection<ViewResultImage>(row => row.Id, count);
            DateTime date = new(2026, 1, 20);
            ViewResultImage[] rows = Enumerable.Range(1, count)
                .Select(id => new ViewResultImage { Id = id, CreateTime = date.AddDays(id % 3) })
                .ToArray();
            history.QueryResults.AddRange(rows);
            ListView list = new() { ItemsSource = history, SelectionMode = SelectionMode.Extended };
            ViewResultImage firstSelected = rows[count / 2];
            ViewResultImage secondSelected = rows[count / 3];
            list.SelectedItems.Add(firstSelected);
            list.SelectedItems.Add(secondSelected);

            List<NotifyCollectionChangedAction> changes = [];
            history.CollectionChanged += (_, args) => changes.Add(args.Action);
            history.SortByProperty(nameof(ViewResultImage.CreateTime));

            Assert.Equal(rows.OrderBy(row => row.CreateTime), history);
            Assert.Same(firstSelected, list.SelectedItem);
            Assert.Contains(secondSelected, list.SelectedItems.Cast<ViewResultImage>());
            Assert.Equal(2, list.SelectedItems.Count);
            if (batchSort)
                Assert.Equal(NotifyCollectionChangedAction.Reset, Assert.Single(changes));
            else
            {
                Assert.NotEmpty(changes);
                Assert.All(changes, change => Assert.Equal(NotifyCollectionChangedAction.Move, change));
            }

            changes.Clear();
            history.SortByProperty(nameof(ViewResultImage.CreateTime));
            Assert.Empty(changes);
            history.Add(new ViewResultImage { Id = count + 1 });
            Assert.False(history.ContainsId(1));
            Assert.True(history.ContainsId(count + 1));
            list.ItemsSource = null;
        });
    }

    [Fact]
    public void EvictionAndClearReleaseResultsFromTheIndex()
    {
        var history = new ResultHistoryCollection<Row>(row => row.Id, 1);
        WeakReference evicted = AddTrackedRow(history, 1);
        WeakReference cleared = AddTrackedRow(history, 2);
        WeakReference queried = AddTrackedRow(history, 3, queried: true);
        history.Clear();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.False(evicted.IsAlive);
        Assert.False(cleared.IsAlive);
        Assert.False(queried.IsAlive);
        GC.KeepAlive(history);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference AddTrackedRow(ResultHistoryCollection<Row> history, int id, bool queried = false)
    {
        Row row = new() { Id = id };
        if (queried) history.QueryResults.Add(row);
        else history.Add(row);
        return new WeakReference(row);
    }

    [Fact]
    public void LegacyConfigurationGetsAFiniteLimitAndNonpositiveValuesCannotDisableIt()
    {
        ViewCameraConfig camera = JsonConvert.DeserializeObject<ViewCameraConfig>("{\"Count\":0}")!;
        ViewAlgorithmConfig algorithm = JsonConvert.DeserializeObject<ViewAlgorithmConfig>("{}")!;
        Assert.Equal(500, camera.MaxHistoryCount);
        Assert.Equal(500, algorithm.MaxHistoryCount);
        Assert.Equal(0, camera.Count);
        camera.MaxHistoryCount = 0;
        Assert.Equal(1, camera.MaxHistoryCount);
        algorithm.Count = 10000;
        Assert.Equal(10000, algorithm.Count);
    }

    [Theory]
    [InlineData(0, 0, 10)]
    [InlineData(1, 0, 10)]
    [InlineData(2, 0, 10)]
    [InlineData(0, 8, 8)]
    [InlineData(1, 8, 8)]
    [InlineData(2, 8, 8)]
    [InlineData(1, 2, 2)]
    [InlineData(2, 2, 2)]
    public void HistoryQueryLoadsFullyAndTheNextLiveResultsRestoreTheLimit(int conversionMode, int requested, int expected)
    {
        WpfTestHost.Invoke(() =>
        {
            using var db = new SqlSugarClient(new ConnectionConfig { ConnectionString = "Data Source=:memory:", DbType = DbType.Sqlite, IsAutoCloseConnection = false });
            db.CodeFirst.InitTables<Row>();
            db.Insertable(Enumerable.Range(1, 10).Select(id => new Row { Id = id }).ToArray()).ExecuteCommand();
            var rows = new ResultHistoryCollection<Row>(row => row.Id, 3) { new() { Id = 100 } };
            ListView list = new() { ItemsSource = rows, SelectedItem = rows[0] };
            int conversions = 0;
            var batchInputs = new List<int[]>();
            var batchOutputs = new List<Row[]>();
            GenericQueryBase query;
            if (conversionMode == 0)
                query = new GenericQuery<Row>(db, rows.QueryResults);
            else
            {
                var convertedQuery = new GenericQuery<Row, Row>(db, rows.QueryResults, row => { conversions++; return row; });
                if (conversionMode == 2)
                {
                    convertedQuery.BatchConverter = input =>
                    {
                        batchInputs.Add(input.Select(row => row.Id).ToArray());
                        Row[] output = input.Select(row => new Row { Id = row.Id }).ToArray();
                        batchOutputs.Add(output);
                        return output;
                    };
                }
                query = convertedQuery;
            }
            query.QueryConfig.Count = requested;
            var changes = new List<NotifyCollectionChangedAction>();
            NotifyCollectionChangedEventHandler onChanged = (_, e) => changes.Add(e.Action);
            rows.CollectionChanged += onChanged;
            query.QueryDB();
            rows.CollectionChanged -= onChanged;
            Assert.Equal(new[] { NotifyCollectionChangedAction.Reset, NotifyCollectionChangedAction.Reset }, changes);
            Assert.Null(list.SelectedItem);
            Assert.Equal(expected, list.Items.Count);
            Assert.Equal(expected, rows.Count);
            Assert.Equal(Enumerable.Range(11 - expected, expected).Reverse(), rows.Select(row => row.Id));
            Assert.Equal(conversionMode == 1 ? expected : 0, conversions);
            if (conversionMode == 2)
            {
                Assert.Equal(Enumerable.Range(11 - expected, expected).Reverse(), Assert.Single(batchInputs));
                Assert.Equal(Assert.Single(batchOutputs), rows.ToArray());
            }
            Assert.Equal(10, db.Queryable<Row>().Count());
            for (int id = 11; id <= 14; id++) rows.Add(new Row { Id = id });
            Assert.Equal(new[] { 12, 13, 14 }, rows.Select(row => row.Id));
            rows.MaxCount = 1;
            Assert.Equal(14, Assert.Single(rows).Id);
            query.QueryConfig.Count = 2;
            query.QueryDB();
            Assert.Equal(new[] { 10, 9 }, rows.Select(row => row.Id));
            Assert.Equal(conversionMode == 1 ? expected + 2 : 0, conversions);
            if (conversionMode == 2)
            {
                Assert.Equal(2, batchInputs.Count);
                Assert.Equal(new[] { 10, 9 }, batchInputs[1]);
                Assert.Equal(batchOutputs[1], rows.ToArray());
            }
            rows.Add(new Row { Id = 14 });
            Assert.Equal(14, Assert.Single(rows).Id);
            list.ItemsSource = null;
        });
    }

    [Fact]
    public void BatchQueryKeepsTheUniqueRowsAlreadyConvertedIfEnumerationFails()
    {
        WpfTestHost.Invoke(() =>
        {
            var rows = new ResultHistoryCollection<Row>(row => row.Id, 1);
            ListView list = new() { ItemsSource = rows };
            var first = new Row { Id = 3 };

            IEnumerable<Row> ConvertRows()
            {
                yield return first;
                yield return new Row { Id = first.Id };
                throw new InvalidOperationException("Conversion failed.");
            }

            Assert.Throws<InvalidOperationException>(() => rows.QueryResults.AddRange(ConvertRows()));
            Assert.Same(first, Assert.Single(list.Items.Cast<Row>()));
            Assert.True(rows.ContainsId(first.Id));
            rows.Add(new Row { Id = 4 });
            Assert.Equal(4, Assert.Single(list.Items.Cast<Row>()).Id);
            list.ItemsSource = null;
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LargeSearchLoadsFullyAndResumingLiveResultsPreservesSelectionOnlyForRetainedRows(bool selectRetained)
    {
        WpfTestHost.Invoke(() =>
        {
            var rows = new ResultHistoryCollection<Row>(row => row.Id, 500);
            rows.QueryResults.AddRange(Enumerable.Range(1, 2000).Select(id => new Row { Id = id }));
            Row selected = selectRetained ? rows[^1] : rows[0];
            ListView list = new() { ItemsSource = rows, SelectedItem = selected };
            var changes = new List<NotifyCollectionChangedAction>();
            NotifyCollectionChangedEventHandler onChanged = (_, e) => changes.Add(e.Action);
            rows.CollectionChanged += onChanged;
            rows.Insert(0, new Row { Id = 2001 });
            rows.CollectionChanged -= onChanged;
            Assert.Equal(new[] { NotifyCollectionChangedAction.Reset, NotifyCollectionChangedAction.Remove, NotifyCollectionChangedAction.Add }, changes);
            Assert.Same(selectRetained ? selected : null, list.SelectedItem);
            Assert.Equal(Enumerable.Range(1502, 499).Prepend(2001), rows.Select(row => row.Id));
            Assert.False(rows.ContainsId(1501));

            for (int id = 2002; id <= 2600; id++) rows.Insert(0, new Row { Id = id });
            rows.Move(0, rows.Count - 1);
            rows.Add(new Row { Id = 2600 });
            rows.Add(new Row { Id = 2001 });
            Assert.Equal(500, rows.Count);
            Assert.Equal(Enumerable.Range(2101, 500), rows.Select(row => row.Id).Order());
            Assert.Null(list.SelectedItem);
            rows.MaxCount = 1;
            Assert.Equal(2600, Assert.Single(rows).Id);
            rows.Clear();
            Assert.Null(list.SelectedItem);
            Assert.False(rows.ContainsId(1));
            rows.Add(new Row { Id = 2 });
            Assert.Equal(2, Assert.Single(rows).Id);
            list.ItemsSource = null;
        });
    }

    [Fact]
    public void ResultMenusAndCommandsAreCreatedOnlyOnDemandAndSaveEntryIsNotDuplicated()
    {
        WpfTestHost.Invoke(() =>
        {
            ViewResultAlg algorithm = new();
            ViewResultImage camera = new();
            Assert.Null(typeof(ViewResultAlg).GetField("_contextMenu", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(algorithm));
            Assert.Null(typeof(ViewResultImage).GetField("_contextMenu", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(camera));
            Assert.Null(typeof(ViewResultAlg).GetField("_exportCVCIECommand", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(algorithm));
            Assert.Null(typeof(ViewResultImage).GetField("_exportCVCIECommand", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(camera));
            ContextMenu cameraMenu = camera.ContextMenu;
            Assert.Same(cameraMenu, camera.ContextMenu);
            Assert.Single(cameraMenu.Items.OfType<MenuItem>(), item => ReferenceEquals(item.Command, camera.OpenCVCIECommand));
            Assert.Single(cameraMenu.Items.OfType<MenuItem>(), item => ReferenceEquals(item.Command, camera.ExportCVCIECommand));
            AlgorithmResultDataSaver.EnsureContextMenu(algorithm);
            AlgorithmResultDataSaver.EnsureContextMenu(algorithm);
            MenuItem saveEntry = Assert.Single(algorithm.ContextMenu.Items.OfType<MenuItem>(), item => ReferenceEquals(item.Command, AlgorithmResultDataSaver.SaveCommand));
            Assert.Same(algorithm, saveEntry.CommandParameter);
        });
    }

    [Fact]
    public void DeviceViewsApplyChangedLimitsAndReleaseHistoryWhenDisposed()
    {
        WpfTestHost.Invoke(() =>
        {
            IConfigService previousConfig = ConfigService.Instance;
            try
            {
                TestEnvironment.SetConfig(new ConfigHandler { IsAutoSave = false });
                using var device = new DeviceCamera(new SysResourceModel { Id = -2, Code = "history-offline", Value = "{}" });
                using var camera = new ViewCamera(device, true);
                using var algorithm = new AlgorithmView(null, true);
                for (int id = 1; id <= 4; id++)
                {
                    camera.ViewResults.Add(new ViewResultImage { Id = id });
                    algorithm.ViewResults.Add(new ViewResultAlg { Id = id });
                }
                ViewCamera.Config.MaxHistoryCount = 2;
                algorithm.Config.MaxHistoryCount = 2;
                Assert.Equal(new[] { 3, 4 }, camera.ViewResults.Select(row => row.Id));
                Assert.Equal(new[] { 3, 4 }, algorithm.ViewResults.Select(row => row.Id));
                Assert.IsType<ResultHistoryCollection<ViewResultImage>>(camera.ViewResults).QueryResults.Add(new ViewResultImage { Id = 1 });
                Assert.IsType<ResultHistoryCollection<ViewResultAlg>>(algorithm.ViewResults).QueryResults.Add(new ViewResultAlg { Id = 1 });
                ViewCamera.Config.MaxHistoryCount = 1;
                algorithm.Config.MaxHistoryCount = 1;
                Assert.Equal(4, Assert.Single(camera.ViewResults).Id);
                Assert.Equal(4, Assert.Single(algorithm.ViewResults).Id);
                camera.Dispose();
                algorithm.Dispose();
                Assert.Empty(camera.ViewResults);
                Assert.Empty(algorithm.ViewResults);
                ViewCamera.Config.MaxHistoryCount = 1;
                algorithm.Config.MaxHistoryCount = 1;
                Assert.Empty(camera.ViewResults);
                Assert.Empty(algorithm.ViewResults);
            }
            finally { TestEnvironment.SetConfig(previousConfig); }
        });
    }

    public sealed class Row : IEntity
    {
        [SugarColumn(IsPrimaryKey = true)]
        public int Id { get; set; }
    }
}
