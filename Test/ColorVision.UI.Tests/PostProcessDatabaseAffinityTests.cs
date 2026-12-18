using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.FlowProcessing;
using ColorVision.Engine.FlowProcessing.Monitoring;
using ColorVision.Engine.FlowProcessing.PostProcess;
using ColorVision.Engine.FlowProcessing.PostProcess.IVL;
using ColorVision.Engine.FlowProcessing.PostProcess.Poi;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Algorithm;
using ColorVision.Engine.Services.Devices.SMU.Dao;
using ColorVision.Engine.Services.Devices.SMU.Views;
using ColorVision.Engine.Services.Devices.Spectrum.Dao;
using ColorVision.Engine.Services.Results;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.MTF2;
using ColorVision.Engine.Templates.POI.AlgorithmImp;
using ColorVision.Themes;
using ColorVision.UI;
using FlowStatus = FlowEngineLib.FlowStatus;
using Newtonsoft.Json;
using ScottPlot.Plottables;
using ScottPlot.WPF;
using SqlSugar;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

public sealed partial class PostProcessDatabaseAffinityTests
{
    private const int BatchId = 21;
    private const int MasterId = 1;

    [Fact]
    public void OwnedBatchFactoryStillReadsItsDatabaseAfterReconnect()
    {
        using var databases = new ResultDatabases();
        var batch = new MeasureBatchModel { Id = BatchId, DatabaseEndpoint = databases.First };
        Func<SqlSugarClient>? original = BatchResultMasterDao.Instance.TryGetOwnedDatabaseFactory(batch);
        Assert.NotNull(original);

        databases.Current = databases.Second;
        Assert.False(databases.First.IsCurrent);
        var replay = BatchResultMasterDao.Instance.TryGetOwnedDatabaseFactory(batch);
        Assert.Equal(original, replay);
        var replacement = new MeasureBatchModel { Id = BatchId, DatabaseEndpoint = databases.Second };
        Assert.NotEqual(replay, BatchResultMasterDao.Instance.TryGetOwnedDatabaseFactory(replacement));
        using var db = replay!();
        var result = Assert.Single(db.Queryable<AlgResultMasterModel>().Where(item => item.BatchId == batch.Id).ToList());
        Assert.Equal("original-master", result.Result);
        Assert.Null(BatchResultMasterDao.Instance.TryGetOwnedDatabaseFactory(new MeasureBatchModel { Id = BatchId }));
    }

    [Fact]
    public async Task LiveIvlReadsSavedResultsFromTheBatchDatabaseAfterReconnect()
    {
        using var databases = new ResultDatabases();
        var batch = new MeasureBatchModel { Id = BatchId, Name = "original", DatabaseEndpoint = databases.First };
        using (var db = databases.First.CreateDbClient())
        {
            db.CodeFirst.InitTables<MeasureBatchModel, SmuScanModel, SpectumResultEntity>();
            db.Insertable(batch).OffIdentity().ExecuteCommand();
            db.Insertable(new SmuScanModel { BatchId = BatchId, CreateDate = DateTime.Now, VResult = "[1,2]", IResult = "[0.01,0.02]" }).ExecuteCommand();
            db.Insertable(new SpectumResultEntity { BatchId = BatchId, CreateDate = DateTime.Now, SmuDataId = 1, fPh = 123 }).ExecuteCommand();
        }
        databases.Current = databases.Second;

        LiveIvlSnapshot snapshot = await LiveIvlReader.ReadAsync(batch, CancellationToken.None);

        Assert.Equal("original", snapshot.Name);
        Assert.Contains(snapshot.Points, point => point is { Voltage: 7, Current: 8 });
        Assert.Contains(snapshot.Points, point => point is { IsScan: true, Voltage: 2, Current: 20 });
        Assert.Contains(snapshot.Points, point => point is { Luminance: 123, Voltage: 7, Current: 8 });
        Assert.Equal(0, databases.SecondReadCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LiveIvlLegacyFallbackRequiresCompleteSmuHistory(bool omitOlderChannel)
    {
        using var databases = new ResultDatabases();
        const int batchId = BatchId + 10;
        var start = new DateTime(2026, 11, 29);
        var batch = new MeasureBatchModel { Id = batchId, CreateDate = start, DatabaseEndpoint = databases.First };
        int limit = LiveIvlData.MaximumRows;
        using (var db = databases.First.CreateDbClient())
        {
            db.CodeFirst.InitTables<MeasureBatchModel, SmuScanModel, SpectumResultEntity>();
            db.Insertable(batch).OffIdentity().ExecuteCommand();
            if (omitOlderChannel)
            {
                db.Insertable(new SMUResultModel { BatchId = batchId, DeviceCode = "SMU-1", ZIndex = 1, ChannelType = SMUChannelType.B,
                    VResult = 3, IResult = 30, CreateDate = start }).ExecuteCommand();
            }

            db.Ado.ExecuteCommand("""
                WITH RECURSIVE points(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM points WHERE n < @limit)
                INSERT INTO t_scgd_measure_result_smu (batch_id, device_code, z_index, channel, result_code, create_date, v_result, i_result)
                SELECT @batchId, 'SMU-1', 1, 0, 0, datetime(@start, '+' || n || ' seconds'), 2, 20 FROM points
                """, new SugarParameter("@limit", limit), new SugarParameter("@batchId", batchId), new SugarParameter("@start", start.ToString("s")));
            int retainedId = db.Queryable<SMUResultModel>().Where(row => row.BatchId == batchId)
                .OrderBy(row => row.Id, OrderByType.Desc).First().Id;
            DateTime opticalTime = start.AddSeconds(limit + 1);
            db.Insertable(new[]
            {
                new SpectumResultEntity { BatchId = batchId, CreateDate = opticalTime, fPh = 101 },
                new SpectumResultEntity { BatchId = batchId, CreateDate = opticalTime, fPh = 102, SmuDataId = retainedId },
                new SpectumResultEntity { BatchId = batchId, CreateDate = opticalTime, fPh = 103, VResult = 4, IResult = 40 },
            }).ExecuteCommand();
        }

        LiveIvlSnapshot snapshot = await LiveIvlReader.ReadAsync(batch, CancellationToken.None);

        Assert.Equal(limit, snapshot.Points.Count(point => point.Luminance == null));
        Assert.Equal(omitOlderChannel, snapshot.Truncated);
        Assert.Equal(omitOlderChannel ? 1 : 0, snapshot.Unpaired);
        LiveIvlPoint legacy = Assert.Single(snapshot.Points, point => point.Luminance == 101);
        Assert.Equal(omitOlderChannel ? (double?)null : 2, legacy.Voltage);
        Assert.Equal(omitOlderChannel ? (double?)null : 20, legacy.Current);
        Assert.Contains(snapshot.Points, point => point is { Luminance: 102, Voltage: 2, Current: 20 });
        Assert.Contains(snapshot.Points, point => point is { Luminance: 103, Voltage: 4, Current: 40 });
    }

    [Fact]
    public void PoiExportReadsMasterAndDetailsFromTheBatchDatabaseAfterReconnect()
    {
        using var databases = new ResultDatabases();
        databases.Current = databases.Second;
        var context = new PostProcessContext(new PostProcessConfig { SavePath = databases.DirectoryPath })
        {
            Batch = new MeasureBatchModel { Id = BatchId, FlowStatus = FlowStatus.Completed, DatabaseEndpoint = databases.First },
        };

        Assert.True(new PoiPostProcessor().Process(context));

        string csv = File.ReadAllText(Assert.Single(Directory.GetFiles(databases.DirectoryPath, "PoiY_*.csv")));
        Assert.Contains("original-poi", csv);
        Assert.DoesNotContain("replacement-poi", csv);
    }

    [Fact]
    public void IvScanExportReadsFromTheBatchDatabaseAfterReconnect()
    {
        using var databases = new ResultDatabases();
        databases.Current = databases.Second;
        var context = new PostProcessContext(new PostProcessConfig { SavePath = databases.DirectoryPath })
        {
            FlowName = "synthetic-iv-scan",
            Batch = new MeasureBatchModel { Id = BatchId, FlowStatus = FlowStatus.Completed, DatabaseEndpoint = databases.First },
        };
        var processor = new IvScanPostProcessor();
        processor.Config.ShowPlot = false;

        Assert.True(processor.Process(context));

        string[] csv = File.ReadAllLines(Assert.Single(Directory.GetFiles(databases.DirectoryPath, "IV_Scan_*.csv")));
        Assert.Contains(",7,8,", Assert.Single(csv.Skip(1)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IvScanExportReadsPersistedSweepPointsFromTheBatchDatabase(bool hasLegacyPoints)
    {
        using var databases = new ResultDatabases();
        const int zIndex = 6;
        DateTime start = new(2026, 11, 25, 11, 0, 0);
        using (var first = databases.First.CreateDbClient())
        {
            if (hasLegacyPoints)
            {
                first.Insertable(new SMUResultModel
                {
                    BatchId = BatchId, ZIndex = zIndex, CreateDate = start.AddSeconds(3), ResultCode = 0,
                    VResult = 16, IResult = 17, SrcValue = 7, LimitValue = 8,
                }).ExecuteCommand();
            }
            else
            {
                first.DbMaintenance.DropTable<SMUResultModel>();
            }
            first.CodeFirst.InitTables<SmuScanModel>();
            InsertSweep(first, BatchId, zIndex, 0, start, "[1,2,99]", "[0.003,0.007]");
            InsertSweep(first, BatchId, zIndex, null, start.AddSeconds(1), "[4]", "[0.011]");
            InsertSweep(first, BatchId, zIndex, 17, start.AddSeconds(2), "[5]", "[0.012]");
            InsertSweep(first, BatchId, zIndex + 1, 0, start, "[6]", "[0.013]");
            InsertSweep(first, BatchId + 1, zIndex, 0, start, "[7]", "[0.014]");
        }
        using (var second = databases.Second.CreateDbClient())
        {
            second.CodeFirst.InitTables<SmuScanModel>();
            InsertSweep(second, BatchId, zIndex, 0, start, "[8]", "[0.015]");
        }
        int replacementReads = databases.SecondReadCount;
        databases.Current = databases.Second;
        var context = new PostProcessContext(new PostProcessConfig { SavePath = databases.DirectoryPath })
        {
            FlowName = "synthetic-sweep",
            Batch = new MeasureBatchModel { Id = BatchId, FlowStatus = FlowStatus.Completed, DatabaseEndpoint = databases.First },
        };
        var processor = new IvScanPostProcessor();
        processor.Config.ZIndex = zIndex;
        processor.Config.ShowPlot = false;

        Assert.True(processor.Process(context));

        string[] csv = File.ReadAllLines(Assert.Single(Directory.GetFiles(databases.DirectoryPath, "IV_Scan_*.csv")));
        Assert.Equal("Time,Index,Voltage(V),Current(mA),ScanId,SourceMeterType,Recipe,Channel,SrcBegin,SrcEnd", csv[0]);
        var rows = csv.Skip(1).Select(line => line.Split(',')).ToArray();
        string[] expectedPairs = hasLegacyPoints ? ["1,3", "2,7", "4,11", "16,17"] : ["1,3", "2,7", "4,11"];
        string[] expectedRows = hasLegacyPoints ? ["1", "1", "2", "3"] : ["1", "1", "2"];
        Assert.Equal(expectedPairs, rows.Select(row => string.Join(',', row[2..4])));
        Assert.Equal(expectedRows, rows.Select(row => row[1]));
        Assert.All(rows.Take(3), row => Assert.Equal(new[] { "1", "4" }, row[8..10]));
        if (hasLegacyPoints)
            Assert.Equal(new[] { "7", "8" }, rows[^1][8..10]);
        Assert.Equal(replacementReads, databases.SecondReadCount);

        static void InsertSweep(SqlSugarClient db, int batchId, int z, int? status, DateTime createdAt, string voltages, string currents)
        {
            db.Insertable(new SmuScanModel
            {
                BatchId = batchId, ZIndex = z, CreateDate = createdAt, ResultCode = status, IsSourceV = true,
                SrcBegin = 1, SrcEnd = 4, VResult = voltages, IResult = currents,
            }).ExecuteCommand();
        }
    }

    [Fact]
    public void IvScanPlotKeepsSameIdPointAndSweepSeparateAndLabelsCurrentInMilliamps()
    {
        WpfTestHost.Invoke(() =>
        {
            var resources = Application.Current.Resources.MergedDictionaries;
            var styles = new ResourceDictionary { ["DataGrid.Small"] = new Style(typeof(DataGrid)) };
            resources.Add(styles);
            IVPlotWindow? window = null;
            try
            {
                var point = new ViewResultSMU(new SMUResultModel { Id = 7, VResult = 4, IResult = 8 });
                var scan = new ViewResultSMU(new SmuScanModel { Id = 7, VResult = "[1,2,99]", IResult = "[0.003,0.007]" });
                window = new IVPlotWindow([point, scan]);

                var plot = Assert.IsType<WpfPlot>(window.FindName("wpfPlot"));
                Assert.Equal("Current (mA)", plot.Plot.Axes.Left.Label.Text);
                var curves = plot.Plot.GetPlottables().OfType<Scatter>().ToDictionary(curve => curve.LegendText);
                Assert.Equal(2, curves.Count);
                Assert.Equal(8d, Assert.Single(curves["VI Curve"].Data.GetScatterPoints()).Y);
                Assert.Equal(new[] { 3d, 7d }, curves["Scan 7"].Data.GetScatterPoints().Select(sample => sample.Y));
                Assert.Contains(" mA", Assert.IsType<TextBlock>(window.FindName("TxtLegendInfo")).Text);

                string csv = window.BuildSelectedSeriesCsv();
                Assert.StartsWith("Series,Index,Voltage (V),Current (A)", csv);
                Assert.Contains("VI Curve,1,4.000000,0.008000", csv);
                Assert.Contains("Scan 7,2,2.000000,0.007000", csv);
            }
            finally
            {
                window?.Close();
                resources.Remove(styles);
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IvlSpectrumExportsTheSavedSmuAssociationForEachSpectrum(bool combined) => StaTest.Run(() =>
    {
        using var databases = new ResultDatabases();
        using (var db = databases.First.CreateDbClient())
        {
            db.CodeFirst.InitTables<SpectumResultEntity>();
            DateTime start = DateTime.UnixEpoch;
            db.Updateable<SMUResultModel>().SetColumns(row => row.CreateDate == start).Where(row => row.BatchId == BatchId).ExecuteCommand();
            int sharedSmuId = db.Insertable(new SMUResultModel { BatchId = BatchId, ZIndex = -1, VResult = 13, IResult = 17, CreateDate = start.AddSeconds(1) }).ExecuteReturnIdentity();
            int otherBatchSmuId = db.Insertable(new SMUResultModel { BatchId = BatchId + 1, VResult = 97, IResult = 99, CreateDate = start.AddSeconds(2) }).ExecuteReturnIdentity();
            db.Insertable(new SMUResultModel { BatchId = BatchId, ZIndex = -1, VResult = 29, IResult = 31, CreateDate = start.AddSeconds(4) }).ExecuteCommand();
            db.Insertable(new[]
            {
                new SpectumResultEntity { BatchId = BatchId, SmuDataId = sharedSmuId, fPh = 21, CreateDate = start.AddSeconds(2) },
                new SpectumResultEntity { BatchId = BatchId, SmuDataId = sharedSmuId, fPh = 22, CreateDate = start.AddSeconds(3) },
                new SpectumResultEntity { BatchId = BatchId, SmuDataId = otherBatchSmuId, fPh = 23, CreateDate = start.AddSeconds(3) },
                new SpectumResultEntity { BatchId = BatchId, SmuDataId = sharedSmuId, VResult = 4, IResult = 6, fPh = 24, CreateDate = start.AddSeconds(3) },
                new SpectumResultEntity { BatchId = BatchId, fPh = 25, CreateDate = start.AddSeconds(3) },
            }).ExecuteCommand();
        }
        databases.Current = databases.Second;
        var context = new PostProcessContext(new PostProcessConfig { SavePath = databases.DirectoryPath })
        {
            Batch = new MeasureBatchModel { Id = BatchId, FlowStatus = FlowStatus.Completed, DatabaseEndpoint = databases.First },
        };
        IPostProcessor processor;
        if (combined)
        {
            var ivl = new IvlPostProcessor();
            ivl.Config.ShowPlot = false;
            ivl.Config.SaveCameraCsv = false;
            processor = ivl;
        }
        else
        {
            var spectrum = new IvlSpectrumPostProcessor();
            spectrum.Config.ShowPlot = false;
            processor = spectrum;
        }

        ProcessWithoutDevices(processor, context);

        string csvPath = Assert.Single(Directory.GetFiles(databases.DirectoryPath, "SP_IVL_*.csv"));
        var rows = File.ReadAllLines(csvPath).Skip(1).Select(row => row.Split(',')).ToDictionary(columns => columns[4]);
        Assert.Equal(5, rows.Count);
        Assert.Equal(("13", "17"), (rows["21"][2], rows["21"][3]));
        Assert.Equal(("13", "17"), (rows["22"][2], rows["22"][3]));
        Assert.Equal((float.NaN.ToString(), float.NaN.ToString()), (rows["23"][2], rows["23"][3]));
        Assert.Equal(("4", "6"), (rows["24"][2], rows["24"][3]));
        Assert.Equal(("13", "17"), (rows["25"][2], rows["25"][3]));

        using var original = databases.First.CreateDbClient();
        var spectrumRows = original.Queryable<SpectumResultEntity>().Where(row => row.BatchId == BatchId).ToList();
        var smuRows = original.Queryable<SMUResultModel>().ToList();
        var projected = IVLViewResultSpectrumExt.CreateSpectrumResults(BatchId, spectrumRows, smuRows);
        var plotPoints = ILvPlotWindow.GetSpectrumPlotPoints(projected).ToDictionary(point => point.Luminance);
        Assert.Equal(4, plotPoints.Count);
        Assert.DoesNotContain(23d, plotPoints.Keys);
        Assert.Equal((13d, 17d), (plotPoints[21].Voltage, plotPoints[21].Current));
        Assert.Equal((13d, 17d), (plotPoints[22].Voltage, plotPoints[22].Current));
        Assert.Equal((4d, 6d), (plotPoints[24].Voltage, plotPoints[24].Current));
        Assert.Equal((13d, 17d), (plotPoints[25].Voltage, plotPoints[25].Current));
        Assert.Equal(0, databases.SecondReadCount);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IvlCameraExportsEachPoiUsingItsOwnAlgorithmMaster(bool combined) => StaTest.Run(() =>
    {
        using var databases = new ResultDatabases();
        using (var db = databases.First.CreateDbClient())
        {
            db.CodeFirst.InitTables<SpectumResultEntity>();
            DateTime start = DateTime.UnixEpoch;
            db.Updateable<SMUResultModel>().SetColumns(row => row.CreateDate == start).Where(row => row.BatchId == BatchId).ExecuteCommand();
            int sharedSmuId = db.Insertable(new SMUResultModel { BatchId = BatchId, ZIndex = -1, VResult = 13, IResult = 17, CreateDate = start.AddSeconds(1) }).ExecuteReturnIdentity();
            int otherBatchSmuId = db.Insertable(new SMUResultModel { BatchId = BatchId + 1, VResult = 97, IResult = 99, CreateDate = start.AddSeconds(2) }).ExecuteReturnIdentity();
            db.Insertable(new SMUResultModel { BatchId = BatchId, ZIndex = -1, VResult = 29, IResult = 31, CreateDate = start.AddSeconds(4) }).ExecuteCommand();

            AddMaster(BatchId, sharedSmuId, null, null, null, "center");
            AddMaster(BatchId, sharedSmuId, 0, null, null, "side-a", "side-b");
            AddMaster(BatchId, otherBatchSmuId, 0, null, null, "unpaired");
            AddMaster(BatchId, sharedSmuId, 0, 4, 6, "saved-values");
            AddMaster(BatchId, null, 0, null, null, "legacy-time");
            AddMaster(BatchId, otherBatchSmuId, 0, 2, null, "partial-values");
            AddMaster(BatchId, sharedSmuId, 8, null, null, "failed-xyz");
            AddMaster(BatchId + 1, otherBatchSmuId, 0, null, null, "different-batch");
            AddMaster(BatchId, sharedSmuId, 0, null, null);

            void AddMaster(int batchId, int? smuId, int? status, float? voltage, float? current, params string[] pointNames)
            {
                int masterId = db.Insertable(new AlgResultMasterModel
                {
                    BatchId = batchId, ImgFileType = ViewResultAlgType.POI_XYZ, SMUDataID = smuId, ResultCode = status,
                    VResult = voltage, IResult = current, CreateDate = start.AddSeconds(3),
                }).ExecuteReturnIdentity();
                int pointId = 0;
                foreach (string name in pointNames)
                {
                    db.Insertable(new PoiPointResultModel
                    {
                        Pid = masterId, PoiId = ++pointId, PoiName = name, PoiX = 1, PoiY = 2, PoiWidth = 1, PoiHeight = 1,
                        Value = """{"X":1,"Y":11,"Z":2}""",
                    }).ExecuteCommand();
                }
            }
        }
        databases.Current = databases.Second;
        var context = new PostProcessContext(new PostProcessConfig { SavePath = databases.DirectoryPath })
        {
            Batch = new MeasureBatchModel { Id = BatchId, FlowStatus = FlowStatus.Completed, DatabaseEndpoint = databases.First },
        };
        IPostProcessor processor;
        if (combined)
        {
            var ivl = new IvlPostProcessor();
            ivl.Config.ShowPlot = false;
            ivl.Config.SaveSpectrumCsv = false;
            processor = ivl;
        }
        else
        {
            var camera = new IvlCameraPostProcessor();
            camera.Config.ShowPlot = false;
            processor = camera;
        }
        ProcessWithoutDevices(processor, context);

        string csvPath = Assert.Single(Directory.GetFiles(databases.DirectoryPath, "Camera_IVL_*.csv"));
        var rows = File.ReadAllLines(csvPath).Skip(1).Select(row => row.Split(',')).ToDictionary(columns => columns[2]);
        foreach (string name in new[] { "center", "side-a", "side-b", "legacy-time" })
            Assert.Equal(("13", "17"), (rows[name][3], rows[name][4]));
        Assert.Equal((string.Empty, string.Empty), (rows["unpaired"][3], rows["unpaired"][4]));
        Assert.Equal(("4", "6"), (rows["saved-values"][3], rows["saved-values"][4]));
        Assert.Equal(("2", string.Empty), (rows["partial-values"][3], rows["partial-values"][4]));
        Assert.DoesNotContain("failed-xyz", rows.Keys);
        Assert.DoesNotContain("different-batch", rows.Keys);
        Assert.Equal(7, rows.Count);

        using var original = databases.First.CreateDbClient();
        var measurements = original.Queryable<SMUResultModel>().ToList();
        var cameraResults = IvlCameraResults.Read(original, BatchId, measurements);
        var plotPoints = ILvPlotWindow.GetCameraPlotPoints(cameraResults).ToDictionary(row => row.Name, row => row.Point);
        foreach (string name in new[] { "center", "side-a", "side-b", "legacy-time" })
            Assert.Equal((13d, 17d), (plotPoints[name].Voltage, plotPoints[name].Current));
        Assert.Equal((4d, 6d), (plotPoints["saved-values"].Voltage, plotPoints["saved-values"].Current));
        Assert.DoesNotContain("unpaired", plotPoints.Keys);
        Assert.DoesNotContain("partial-values", plotPoints.Keys);
        Assert.Equal(5, plotPoints.Count);
        Assert.Equal(0, databases.SecondReadCount);
    });

    [Fact]
    public Task PendingAlgorithmResultCannotReadOrPublishFromAnotherDatabase()
    {
        return WpfTestHost.Invoke(async () =>
        {
            var previousConfig = ConfigService.Instance;
            var dictionaries = new List<ResourceDictionary>();
            try
            {
                TestEnvironment.SetConfig(new ConfigHandler { IsAutoSave = false });
                foreach (string uri in ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase))
                {
                    var dictionary = new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) };
                    dictionaries.Add(dictionary);
                    Application.Current.Resources.MergedDictionaries.Add(dictionary);
                }

                using var databases = new ResultDatabases();
                using var device = new DeviceAlgorithm(new SysResourceModel { Id = -2, Code = "synthetic-affinity-algorithm", Value = "{}" });
                device.ViewRegistration.IsVisible = true;
                device.ResultDatabaseEndpoint = databases.First;
                var view = device.ViewShell;
                view.Config.AutoRefreshView = false;
                view.Config.AutoSaveSideData = false;

                var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var releaseRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                databases.BeforeFirstRead = () =>
                {
                    readStarted.TrySetResult();
                    releaseRead.Task.WaitAsync(TimeSpan.FromSeconds(8)).GetAwaiter().GetResult();
                };
                Task pending = view.ProcessResultAsync(LocalMessage(databases.First, "original-batch"));
                try
                {
                    await readStarted.Task.WaitAsync(TimeSpan.FromSeconds(8));
                    databases.Current = databases.Second;
                    device.ResultDatabaseEndpoint = databases.Second;
                }
                finally { releaseRead.TrySetResult(); }
                await pending.WaitAsync(TimeSpan.FromSeconds(8));

                await view.ProcessResultAsync(LocalMessage(databases.First, "late-original-batch"));
                Assert.Empty(view.ViewResults);
                Assert.Equal(1, databases.FirstReadCount);

                await view.ProcessResultAsync(LocalMessage(databases.Second, "replacement-batch"));
                var result = Assert.Single(view.ViewResults);
                Assert.Equal("replacement-master", result.ResultDesc);
                Assert.Equal("replacement-batch", result.Batch);
                Assert.Same(databases.Second, result.AlgResultMasterModel.DatabaseEndpoint);

                databases.Current = databases.First;
                Assert.True(PoiHistoryDetails.TryLoad(result, _ => throw new InvalidOperationException("The bound details must not use the legacy query.")));
                Assert.Equal("replacement-poi", Assert.IsType<PoiPointResultModel>(Assert.Single(result.ViewResults)).PoiName);
            }
            finally
            {
                foreach (var dictionary in dictionaries) Application.Current.Resources.MergedDictionaries.Remove(dictionary);
                TestEnvironment.SetConfig(previousConfig);
            }
        });
    }

    private static void ProcessWithoutDevices(IPostProcessor processor, PostProcessContext context)
    {
        var serviceManager = new ServiceManager(Dispatcher.CurrentDispatcher);
        FieldInfo instanceField = typeof(ServiceManager).GetField("_instance", BindingFlags.Static | BindingFlags.NonPublic)!;
        object? previous = instanceField.GetValue(null);
        instanceField.SetValue(null, serviceManager);
        try { Assert.True(processor.Process(context)); }
        finally
        {
            instanceField.SetValue(null, previous);
            (typeof(ServiceManager).GetField("_copilotAgentExtensionRegistration", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(serviceManager) as IDisposable)?.Dispose();
        }
    }

    private static ResultMessage LocalMessage(MySqlConnectedEndpoint endpoint, string serialNumber) => new(
        ResultRoutes.LocalFlow, ResultKinds.Algorithm, string.Empty, "RealPOI", serialNumber, "synthetic-node", 0,
        new ResultReference(MasterId, (int)ViewResultAlgType.POI_Y), attachment: null, databaseEndpoint: endpoint);

    private sealed class ResultDatabases : IDisposable
    {
        private readonly string firstPath;
        private readonly string secondPath;
        private MySqlConnectedEndpoint current = null!;
        private int firstReadCount;
        private int secondReadCount;

        internal ResultDatabases(string? mtfDeviceCode = null)
        {
            DirectoryPath = Directory.CreateTempSubdirectory("ColorVision-post-process-db-").FullName;
            firstPath = Path.Combine(DirectoryPath, "first.db");
            secondPath = Path.Combine(DirectoryPath, "second.db");
            if (mtfDeviceCode == null)
            {
                Seed(firstPath, "original");
                Seed(secondPath, "replacement");
            }
            else
            {
                SeedMtf(firstPath, "original", mtfDeviceCode);
                SeedMtf(secondPath, "replacement", mtfDeviceCode);
            }
            First = new(candidate => ReferenceEquals(candidate, Current), () =>
            {
                Interlocked.Increment(ref firstReadCount);
                BeforeFirstRead?.Invoke();
                var db = CreateDatabase(firstPath);
                if (BeforeFirstQuery is { } inspect) db.Aop.OnLogExecuting = (sql, _) => inspect(sql);
                return db;
            });
            Second = new(candidate => ReferenceEquals(candidate, Current), () =>
            {
                Interlocked.Increment(ref secondReadCount);
                return CreateDatabase(secondPath);
            });
            Current = First;
        }

        internal string DirectoryPath { get; }
        internal MySqlConnectedEndpoint First { get; }
        internal MySqlConnectedEndpoint Second { get; }
        internal MySqlConnectedEndpoint Current { get => Volatile.Read(ref current); set => Volatile.Write(ref current, value); }
        internal int FirstReadCount => Volatile.Read(ref firstReadCount);
        internal int SecondReadCount => Volatile.Read(ref secondReadCount);
        internal Action? BeforeFirstRead { get; set; }
        internal Action<string>? BeforeFirstQuery { get; set; }

        private static void Seed(string path, string marker)
        {
            using var db = CreateDatabase(path);
            db.CodeFirst.InitTables<AlgResultMasterModel>();
            db.CodeFirst.InitTables<PoiPointResultModel>();
            db.CodeFirst.InitTables<SMUResultModel>();
            var master = new AlgResultMasterModel
            {
                BatchId = BatchId, ImgFileType = ViewResultAlgType.POI_Y, Result = $"{marker}-master", CreateDate = DateTime.Now,
            };
            Assert.Equal(MasterId, db.Insertable(master).ExecuteReturnIdentity());
            db.Insertable(new PoiPointResultModel
            {
                Pid = MasterId, PoiId = 1, PoiName = $"{marker}-poi", PoiX = 1, PoiY = 2, PoiWidth = 1, PoiHeight = 1, Value = "{\"Y\":7}",
            }).ExecuteCommand();
            bool fromOriginal = marker == "original";
            db.Insertable(new SMUResultModel { BatchId = BatchId, ZIndex = -1, VResult = fromOriginal ? 7 : 27, IResult = fromOriginal ? 8 : 28, CreateDate = DateTime.Now })
                .ExecuteCommand();
        }

        private void SeedMtf(string path, string marker, string deviceCode)
        {
            using var db = CreateDatabase(path);
            db.CodeFirst.InitTables(typeof(MeasureBatchModel), typeof(AlgResultMasterModel), typeof(DetailCommonModel));
            string code = $"{marker}-owned-batch";
            int batchId = db.Insertable(new MeasureBatchModel { Name = code, Code = code }).ExecuteReturnIdentity();
            Assert.Equal(MasterId, db.Insertable(new AlgResultMasterModel
            {
                BatchId = batchId, DeviceCode = deviceCode, ImgFileType = ViewResultAlgType.MTF, version = "2.0", Result = $"{marker}-master",
                CreateDate = DateTime.UnixEpoch,
            }).ExecuteReturnIdentity());
            string detailPath = Path.Combine(DirectoryPath, $"{marker}-mtf.json");
            File.WriteAllText(detailPath, JsonConvert.SerializeObject(new MTFResult
            {
                result = [new MTFItem { name = $"{marker}-mtf", x = 1, y = 2, w = 3, h = 4, mtfValue = marker == "original" ? 7 : 27 }]
            }));
            db.Insertable(new DetailCommonModel { PId = MasterId, ResultJson = JsonConvert.SerializeObject(new ResultFile { ResultFileName = detailPath }) })
                .ExecuteCommand();
        }

        private static SqlSugarClient CreateDatabase(string path) => new(new ConnectionConfig
        {
            ConnectionString = $"Data Source={path};Pooling=False",
            DbType = DbType.Sqlite,
            IsAutoCloseConnection = true,
            InitKeyType = InitKeyType.Attribute,
        });

        public void Dispose()
        {
            foreach (string path in Directory.GetFiles(DirectoryPath)) File.Delete(path);
            Directory.Delete(DirectoryPath);
        }
    }
}
