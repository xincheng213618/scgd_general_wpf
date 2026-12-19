using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.FlowProcessing.Monitoring;
using ColorVision.Engine.FlowProcessing.PostProcess;
using ColorVision.Engine.FlowProcessing.PostProcess.IVL;
using ColorVision.Engine.FlowProcessing.PostProcess.Poi;
using ColorVision.Engine.Services.Devices.Algorithm;
using ColorVision.Engine.Services.Devices.SMU.Dao;
using ColorVision.Engine.Services.Devices.SMU.Views;
using ColorVision.Engine.Services.Devices.Spectrum.Dao;
using ColorVision.Engine.Services.Results;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.MTF2;
using ColorVision.Engine.Templates.POI.AlgorithmImp;
using ColorVision.Themes;
using FlowStatus = FlowEngineLib.FlowStatus;
using Newtonsoft.Json;
using ScottPlot.Plottables;
using ScottPlot.WPF;
using SqlSugar;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace ColorVision.UI.Tests;

public sealed partial class PostProcessDatabaseAffinityTests
{
    private const int BatchId = 21;
    private const int MasterId = 1;

    [Fact]
    public void BatchFactoryRequiresABoundDatabase()
    {
        using var databases = new ResultDatabases();
        var batch = new MeasureBatchModel { Id = BatchId, DatabaseEndpoint = databases.First };
        Func<SqlSugarClient>? original = BatchResultMasterDao.Instance.TryGetOwnedDatabaseFactory(batch);
        Assert.NotNull(original);
        using var db = original();
        var result = Assert.Single(db.Queryable<AlgResultMasterModel>().Where(item => item.BatchId == batch.Id).ToList());
        Assert.Equal("original-master", result.Result);
        Assert.Null(BatchResultMasterDao.Instance.TryGetOwnedDatabaseFactory(new MeasureBatchModel { Id = BatchId }));
    }

    [Fact]
    public async Task LiveIvlReadsSavedResultsFromTheBatchDatabase()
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

        LiveIvlSnapshot snapshot = await LiveIvlReader.ReadAsync(batch, CancellationToken.None);

        Assert.Equal("original", snapshot.Name);
        Assert.Contains(snapshot.Points, point => point is { Voltage: 7, Current: 8 });
        Assert.Contains(snapshot.Points, point => point is { IsScan: true, Voltage: 2, Current: 20 });
        Assert.Contains(snapshot.Points, point => point is { Luminance: 123, Voltage: 7, Current: 8 });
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
    public void PoiExportReadsMasterAndDetailsFromTheBatchDatabase()
    {
        using var databases = new ResultDatabases();
        var context = new PostProcessContext(new PostProcessConfig { SavePath = databases.DirectoryPath })
        {
            Batch = new MeasureBatchModel { Id = BatchId, FlowStatus = FlowStatus.Completed, DatabaseEndpoint = databases.First },
        };

        Assert.True(new PoiPostProcessor().Process(context));

        string csv = File.ReadAllText(Assert.Single(Directory.GetFiles(databases.DirectoryPath, "PoiY_*.csv")));
        Assert.Contains("original-poi", csv);
    }

    [Fact]
    public void IvScanExportReadsFromTheBatchDatabase()
    {
        using var databases = new ResultDatabases();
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

    [Fact]
    public Task AlgorithmResultLoadsItsBatchAndPoiDetails()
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

                await view.ProcessResultAsync(LocalMessage(databases.First, "original-batch"));
                var result = Assert.Single(view.ViewResults);
                Assert.Equal("original-master", result.ResultDesc);
                Assert.Equal("original-batch", result.Batch);
                Assert.Same(databases.First, result.AlgResultMasterModel.DatabaseEndpoint);

                Assert.True(PoiHistoryDetails.TryLoad(result, _ => throw new InvalidOperationException("The bound details must not use the legacy query.")));
                Assert.Equal("original-poi", Assert.IsType<PoiPointResultModel>(Assert.Single(result.ViewResults)).PoiName);
            }
            finally
            {
                foreach (var dictionary in dictionaries) Application.Current.Resources.MergedDictionaries.Remove(dictionary);
                TestEnvironment.SetConfig(previousConfig);
            }
        });
    }

    private static ResultMessage LocalMessage(MySqlConnectedEndpoint endpoint, string serialNumber) => new(
        ResultRoutes.LocalFlow, ResultKinds.Algorithm, string.Empty, "RealPOI", serialNumber, "synthetic-node", 0,
        new ResultReference(MasterId, (int)ViewResultAlgType.POI_Y), attachment: null, databaseEndpoint: endpoint);

    private sealed class ResultDatabases : IDisposable
    {
        private int firstReadCount;

        internal ResultDatabases(string? mtfDeviceCode = null)
        {
            DirectoryPath = Directory.CreateTempSubdirectory("ColorVision-post-process-db-").FullName;
            string path = Path.Combine(DirectoryPath, "results.db");
            if (mtfDeviceCode == null) Seed(path);
            else SeedMtf(path, mtfDeviceCode);
            First = new(_ => true, () =>
            {
                Interlocked.Increment(ref firstReadCount);
                return CreateDatabase(path);
            });
        }

        internal string DirectoryPath { get; }
        internal MySqlConnectedEndpoint First { get; }
        internal int FirstReadCount => Volatile.Read(ref firstReadCount);

        private static void Seed(string path)
        {
            using var db = CreateDatabase(path);
            db.CodeFirst.InitTables<AlgResultMasterModel>();
            db.CodeFirst.InitTables<PoiPointResultModel>();
            db.CodeFirst.InitTables<SMUResultModel>();
            var master = new AlgResultMasterModel
            {
                BatchId = BatchId, ImgFileType = ViewResultAlgType.POI_Y, Result = "original-master", CreateDate = DateTime.Now,
            };
            Assert.Equal(MasterId, db.Insertable(master).ExecuteReturnIdentity());
            db.Insertable(new PoiPointResultModel
            {
                Pid = MasterId, PoiId = 1, PoiName = "original-poi", PoiX = 1, PoiY = 2, PoiWidth = 1, PoiHeight = 1, Value = "{\"Y\":7}",
            }).ExecuteCommand();
            db.Insertable(new SMUResultModel { BatchId = BatchId, ZIndex = -1, VResult = 7, IResult = 8, CreateDate = DateTime.Now })
                .ExecuteCommand();
        }

        private void SeedMtf(string path, string deviceCode)
        {
            const string marker = "original";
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
                result = [new MTFItem { name = $"{marker}-mtf", x = 1, y = 2, w = 3, h = 4, mtfValue = 7 }]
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
