using LocalizedText = global::Spectrum.DisplayText;
#pragma warning disable CA1822
using ColorVision.Common.MVVM;
using ColorVision.Database;
using ColorVision.UI;
using cvColorVision;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Spectrum.Models;
using SqlSugar;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Data;

namespace Spectrum.Data
{
    [DisplayName("光谱仪视图配置")]
    public class ViewResultManagerConfig : ViewModelBase, IConfig
    {
        public static ViewResultManagerConfig Instance => ConfigService.Instance.GetRequiredService<ViewResultManagerConfig>();

        [DisplayName("查询数量"), Category("View")]
        public int Count { get => _Count; set { _Count = value; OnPropertyChanged(); } }
        private int _Count = 50;

        [DisplayName("自动刷新"), Category("View")]
        public bool AutoRefresh { get => _AutoRefresh; set { _AutoRefresh = value; OnPropertyChanged(); } }
        private bool _AutoRefresh = true;

        [DisplayName("IP 过曝阈值 (%)"), Category("View"), DisplayFormat(DataFormatString = "G")]
        public double OverexposureThreshold { get => field; set => SetProperty(ref field, value); } = 90;

        [DisplayName("IP 欠曝阈值 (%)"), Category("View"), DisplayFormat(DataFormatString = "G")]
        public double UnderexposureThreshold { get => field; set => SetProperty(ref field, value); } = 10;

        internal static bool AreExposureThresholdsValid(double lower, double upper)
            => lower >= 0 && lower < upper && upper <= 100;

        [DisplayName("防负亮度"), Category("Spectrum")]
        public bool EnableNegativeLuminanceGuard { get => _EnableNegativeLuminanceGuard; set { _EnableNegativeLuminanceGuard = value; OnPropertyChanged(); } }
        private bool _EnableNegativeLuminanceGuard = true;

        [DisplayName("亮度最小值"), Category("Spectrum")]
        public double MinLuminanceValue { get => _MinLuminanceValue; set { _MinLuminanceValue = value; OnPropertyChanged(); } }
        private double _MinLuminanceValue = 0.0001;

    }

    public class ViewResultManager : ViewModelBase
    {
        private static readonly log4net.ILog log = log4net.LogManager.GetLogger(typeof(ViewResultManager));
        private static ViewResultManager _instance;
        private static readonly object _locker = new();
        private static readonly object _dbInitLocker = new();
        private static readonly object _databaseGate = new();
        private static bool _dbInitialized;
        private static long _databaseGeneration;
        internal static long DatabaseGeneration => Volatile.Read(ref _databaseGeneration);
        private static int _activeQuerySessions;
        private readonly ConcurrentDictionary<int, ViewResultSpectrum> _pendingResultsToPublish = new();
        public static ViewResultManager GetInstance() { lock (_locker) { _instance ??= new ViewResultManager(); return _instance; } }
        public static string DirectoryPath { get; set; } = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData) + $"\\Spectromer\\Config\\";

        private static string databasePath = DirectoryPath + "Spectrum.db";
        public static string SqliteDbPath
        {
            get => databasePath;
            set
            {
                lock (_databaseGate)
                {
                    if (string.Equals(value, databasePath, StringComparison.OrdinalIgnoreCase)) return;
                    databasePath = value;
                    _dbInitialized = false;
                    Interlocked.Increment(ref _databaseGeneration);
                }
            }
        }

        private static void EnsureCurrent(SpectrumRecordKey? key, int id)
        {
            if (key is not { IsCurrent: true } || key.Value.Id != id)
                throw new InvalidOperationException("光谱记录所属数据库已更换，请重新查询。");
        }

        public ViewResultManagerConfig Config { get; set; }

        public ObservableCollection<ViewResultSpectrum> ViewResluts { get; set; } = new SpectrumHistoryCollection();
        private int historyVersion;
        private string historyWarning = string.Empty;
        public string HistoryWarning
        {
            get => historyWarning;
            private set
            {
                if (value == historyWarning) return;
                historyWarning = value;
                OnPropertyChanged();
            }
        }

        public int ViewReslutsSelectedIndex { get => _ViewReslutsSelectedIndex; set { _ViewReslutsSelectedIndex = value; OnPropertyChanged(); } }
        private int _ViewReslutsSelectedIndex = -1;
        public RelayCommand EditConfigCommand { get; set; }
        public RelayCommand QueryCommand { get; set; }
        public RelayCommand GenericQueryCommand { get; set; }
        public RelayCommand DeleteAllCommand { get; set; }
        public RelayCommand ResetDatabaseCommand { get; set; }

        /// <summary>
        /// 创建短生命周期的数据库连接，避免长期持有导致数据库占用
        /// </summary>
        private static SqlSugarClient CreateDb()
        {
            return new SqlSugarClient(new ConnectionConfig
            {
                
                ConnectionString = $"Data Source={SqliteDbPath}",
                DbType = DbType.Sqlite,
                IsAutoCloseConnection = true
            });
        }

        private static void EnsureDatabaseInitialized()
        {
            if (_dbInitialized)
                return;

            lock (_dbInitLocker)
            {
                if (_dbInitialized)
                    return;

                Directory.CreateDirectory(DirectoryPath);
                using var db = CreateDb();
                db.CodeFirst.InitTables<SprectrumModel>();
                db.CodeFirst.InitTables<SpectrumMeasurementProfile>();
                _dbInitialized = true;
            }
        }

        public ViewResultManager()
        {
            Config = ConfigService.Instance.GetRequiredService<ViewResultManagerConfig>();
            EditConfigCommand = new RelayCommand(a => EditConfig());
            QueryCommand = new RelayCommand(async _ =>
            {
                try { await QueryAsync(); }
                catch (Exception ex)
                {
                    log.Error("查询光谱历史失败", ex);
                    MessageBox.Show(LocalizedText.Get("光谱查询失败，当前列表已保留。详情请查看日志。"),
                        LocalizedText.Get("查询失败"), MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            });
            GenericQueryCommand = new RelayCommand(a => GenericQuery());
            DeleteAllCommand = new RelayCommand(a =>
            {
                if (MessageBox.Show(LocalizedText.Get("确定要删除数据库中所有记录吗？此操作不可恢复。"), LocalizedText.Get("确认删除"), MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
                    DeleteAllRecords();
            });
            ResetDatabaseCommand = new RelayCommand(a =>
            {
                if (MessageBox.Show(LocalizedText.Get("确定要重置数据库吗？将删除数据库文件并重新创建。此操作不可恢复。"), LocalizedText.Get("确认重置"), MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
                {
                    if (!ResetDatabase())
                        MessageBox.Show(LocalizedText.Get("通用查询窗口正在使用数据库，请先关闭查询窗口再重置。"), LocalizedText.Get("无法重置"), MessageBoxButton.OK, MessageBoxImage.Information);
                }
            });
            // Startup has no previous list to fall back to. A damaged payload must not block new saves.
            List<int> unreadable = [];
            int version = Interlocked.Increment(ref historyVersion);
            if (PublishHistory(version, ReadHistory(version, Config.Count, unreadable)) && unreadable.Count != 0)
            {
                string ids = string.Join(", ", unreadable.Take(5)) + (unreadable.Count > 5 ? "…" : string.Empty);
                HistoryWarning = LocalizedText.Format($"启动时跳过 {unreadable.Count} 条无法解析的光谱记录（ID {ids}），原数据已保留。");
                log.Warn(HistoryWarning);
            }
        }


        public void EditConfig()
        {
            var editor = new PropertyEditorWindow(Config, PropertyEditorEditMode.Transactional)
            {
                Owner = Application.Current.GetActiveWindow(),
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };
            editor.Submitting += (_, args) =>
            {
                var inputs = BindingOperations.GetSourceUpdatingBindings(editor);
                foreach (var input in inputs)
                    if (input.IsDirty) input.UpdateSource();

                var draft = (ViewResultManagerConfig)editor.EditConfig;
                if (inputs.Any(input => input.HasError))
                    args.ErrorMessage = LocalizedText.Get("请检查标记的输入项。");
                else if (!ViewResultManagerConfig.AreExposureThresholdsValid(draft.UnderexposureThreshold, draft.OverexposureThreshold))
                    args.ErrorMessage = LocalizedText.Get("Spectrum_InvalidExposureThresholds");
                args.Cancel = args.ErrorMessage != null;
            };
            editor.Submitted += (_, _) => ConfigService.Instance.SaveConfigs();
            editor.ShowDialog();
        }
        public void ViewReslutsClear()
        {
            CancelHistoryQuery();
            ViewReslutsSelectedIndex = -1;
            ViewResluts.Clear();
        }

        public Task<IReadOnlyList<SpectrumRawExportRecord>> CreateRawExportSnapshotAsync(IReadOnlyList<ViewResultSpectrum> results, bool fluxMode)
        {
            // Capture selected results on the caller before querying history on a worker.
            long generation = DatabaseGeneration;
            var snapshot = results.Select(result =>
            {
                if (result.RecordKey.HasValue) EnsureCurrent(result.RecordKey, result.Id);
                return result.CreateRawExportRecord(fluxMode);
            }).ToArray();
            var tracked = results.Select(result => result.RecordKey.HasValue).ToArray();
            int[] ids = snapshot.Where((_, i) => tracked[i]).Select(r => r.MeasurementId).Distinct().ToArray();
            return Task.Run<IReadOnlyList<SpectrumRawExportRecord>>(() =>
            {
                if (ids.Length == 0) return snapshot;
                lock (_databaseGate)
                {
                    if (generation != DatabaseGeneration) throw new InvalidOperationException("导出期间光谱数据库已更换，请重新查询。");
                    EnsureDatabaseInitialized();
                    using var db = CreateDb();
                    var profiles = ReadProfiles(db, ids);
                    return snapshot.Select((record, index) => tracked[index] && profiles.TryGetValue(record.MeasurementId, out var profile)
                        ? WithMeasurementProfile(record, profile) : record).ToArray();
                }
            });
        }

        private static Dictionary<int, SpectrumMeasurementProfile> ReadProfiles(SqlSugarClient db, int[] ids)
        {
            var profiles = new Dictionary<int, SpectrumMeasurementProfile>();
            foreach (var batch in ids.Chunk(500))
            {
                var rows = db.Queryable<SpectrumMeasurementProfile>()
                    .Where(p => p.IsSuccess && p.SpectrumId.HasValue && batch.Contains(p.SpectrumId.Value))
                    .OrderByDescending(p => p.Id).ToList();
                foreach (var row in rows) profiles.TryAdd(row.SpectrumId!.Value, row);
            }
            return profiles;
        }

        private static bool? OriginalMode(SpectrumMeasurementProfile profile)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(profile.StepDetailsJson)
                    && JObject.Parse(profile.StepDetailsJson)["EqeMeasurement"] is { Type: JTokenType.Boolean } mode)
                    return mode.Value<bool>();
            }
            catch (JsonException) { /* Keep malformed historical metadata unchanged. */ }
            return null;
        }

        private static SpectrumRawExportRecord WithMeasurementProfile(SpectrumRawExportRecord record, SpectrumMeasurementProfile profile)
        {
            bool? flux = OriginalMode(profile);
            string? device = record.DeviceCode;
            try
            {
                if (device == null && !string.IsNullOrWhiteSpace(profile.InputParametersJson)
                    && JObject.Parse(profile.InputParametersJson)["SerialNumber"] is { Type: JTokenType.String } serial)
                    device = serial.Value<string>();
            }
            catch (JsonException) { /* The original JSON is still exported verbatim. */ }
            return record with
            {
                DeviceCode = device,
                Mode = flux.HasValue ? flux.Value ? "LuminousFlux" : "Luminance" : record.Mode,
                AbsoluteUnit = flux.HasValue ? flux.Value ? "W/nm" : "W/(sr*m^2*nm)" : record.AbsoluteUnit,
                ModeSource = flux.HasValue ? "MeasurementProfile" : record.ModeSource,
                AcquisitionParametersJson = JsonConvert.SerializeObject(new
                {
                    profile.MeasurementMode, profile.InputParametersJson, profile.StepDetailsJson
                })
            };
        }
        public void Query() => LoadAll(Config.Count);

        internal void CancelHistoryQuery() => Interlocked.Increment(ref historyVersion);

        internal async Task<bool> QueryAsync()
        {
            int version = Interlocked.Increment(ref historyVersion);
            int count = Config.Count;
            var rows = await Task.Run(() => ReadHistory(version, count));
            return count == Config.Count && PublishHistory(version, rows);
        }

        public void Delete(int index)
        {
            if (index >= 0 && index < ViewResluts.Count)
                DeleteSelected([ViewResluts[index]]);
        }

        /// <summary>
        /// 删除选中的数据（同时从数据库删除）
        /// </summary>
        public void DeleteSelected(IList<ViewResultSpectrum> items)
        {
            List<ViewResultSpectrum> selectedItems = items.ToList();
            if (selectedItems.Count == 0)
                return;

            lock (_databaseGate)
            {
                foreach (var item in selectedItems) EnsureCurrent(item.RecordKey, item.Id);
                int[] ids = selectedItems.Select(item => item.Id).Distinct().ToArray();
                EnsureDatabaseInitialized();
                using var db = CreateDb();
                ExecuteTransaction(db, () =>
                {
                    // Keep large history selections within bounded SQL statements and one transaction.
                    const int idsPerBatch = 500;
                    foreach (int[] batch in ids.Chunk(idsPerBatch))
                    {
                        db.Deleteable<SpectrumMeasurementProfile>()
                            .Where(x => x.SpectrumId.HasValue && batch.Contains(x.SpectrumId.Value)).ExecuteCommand();
                        db.Deleteable<SprectrumModel>().Where(x => batch.Contains(x.Id)).ExecuteCommand();
                    }
                });
                CancelHistoryQuery();
                foreach (int id in ids)
                    _pendingResultsToPublish.TryRemove(id, out _);
            }

            foreach (var item in selectedItems)
                ViewResluts.Remove(item);
        }

        /// <summary>
        /// 删除数据库中所有记录并清空列表
        /// </summary>
        public void DeleteAllRecords()
        {
            lock (_databaseGate)
            {
                EnsureDatabaseInitialized();
                using var db = CreateDb();
                ExecuteTransaction(db, () =>
                {
                    db.Deleteable<SprectrumModel>().ExecuteCommand();
                    db.Deleteable<SpectrumMeasurementProfile>().ExecuteCommand();
                });
                _pendingResultsToPublish.Clear();
                Interlocked.Increment(ref _databaseGeneration);
            }
            HistoryWarning = string.Empty;
            ViewReslutsClear();
        }

        /// <summary>
        /// 重置数据库（删除db文件并重新创建）
        /// </summary>
        public bool ResetDatabase()
        {
            lock (_databaseGate)
            {
                if (Volatile.Read(ref _activeQuerySessions) > 0)
                    return false;

                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                if (File.Exists(SqliteDbPath))
                    File.Delete(SqliteDbPath);
                _dbInitialized = false;
                EnsureDatabaseInitialized();
                _pendingResultsToPublish.Clear();
                Interlocked.Increment(ref _databaseGeneration);
            }
            HistoryWarning = string.Empty;
            ViewReslutsClear();
            return true;
        }

        /// <summary>
        /// 更新数据库中EQE相关字段
        /// </summary>
        public Task UpdateEqeFieldsAsync(
            IReadOnlyList<ViewResultSpectrum> viewResults,
            bool isRecalculated = false,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(viewResults);
            var changes = viewResults.Select(result => new
            {
                result.RecordKey, result.Id, result.V, result.I, result.Eqe, result.LuminousFlux,
                result.RadiantFlux, result.LuminousEfficacy, result.Chromaticity.ExcitationPurity
            }).ToArray();
            return Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                lock (_databaseGate)
                {
                    foreach (var change in changes) EnsureCurrent(change.RecordKey, change.Id);
                    EnsureDatabaseInitialized();
                    using var db = CreateDb();
                    ExecuteTransaction(db, () =>
                    {
                        foreach (var viewResult in changes)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            int affected = db.Updateable<SprectrumModel>()
                                .SetColumns(x => x.EqeVoltage == viewResult.V)
                                .SetColumns(x => x.EqeCurrentMA == viewResult.I)
                                .SetColumns(x => x.Eqe == viewResult.Eqe)
                                .SetColumns(x => x.LuminousFlux == viewResult.LuminousFlux)
                                .SetColumns(x => x.RadiantFlux == viewResult.RadiantFlux)
                                .SetColumns(x => x.LuminousEfficacy == viewResult.LuminousEfficacy)
                                .SetColumns(x => x.ExcitationPurity == viewResult.ExcitationPurity)
                                .SetColumns(x => x.IsRecalculated == isRecalculated)
                                .Where(x => x.Id == viewResult.Id)
                                .ExecuteCommand();
                            if (affected != 1) throw new InvalidOperationException("光谱记录已删除，请重新查询。");
                        }
                    });
                    CancelHistoryQuery();
                }
            }, cancellationToken);
        }

        public void SaveMeasurementProfile(SpectrumMeasurementProfile item)
        {
            if (item == null) return;
            lock (_databaseGate)
            {
                if (item.CaptureGeneration is long capture && capture != DatabaseGeneration) return;
                EnsureDatabaseInitialized();
                using var db = CreateDb();
                db.Insertable(item).ExecuteCommand();
            }
        }

        /// <summary>
        /// 按记录 ID 降序加载最新 count 条数据，count 不大于 0 时加载全部。
        /// </summary>
        public void LoadAll(int count = 100)
        {
            int version = Interlocked.Increment(ref historyVersion);
            PublishHistory(version, ReadHistory(version, count));
        }

        private List<ViewResultSpectrum>? ReadHistory(int version, int count, List<int>? unreadable = null)
        {
            List<SprectrumModel> dbList;
            Dictionary<int, SpectrumMeasurementProfile> profiles;
            long generation;
            lock (_databaseGate)
            {
                if (version != Volatile.Read(ref historyVersion)) return null;
                generation = DatabaseGeneration;
                EnsureDatabaseInitialized();
                using var db = CreateDb();
                var query = db.Queryable<SprectrumModel>().OrderBy(x => x.Id, OrderByType.Desc);
                dbList = count > 0 ? query.Take(count).ToList() : query.ToList();
                profiles = ReadProfiles(db, dbList.Where(row => row.IsRecalculated == true).Select(row => row.Id).ToArray());
            }

            List<ViewResultSpectrum> results = new(dbList.Count);
            foreach (var item in dbList)
            {
                if (version != Volatile.Read(ref historyVersion) || generation != DatabaseGeneration) return null;
                try
                {
                    ViewResultSpectrum row = new(item) { RecordKey = new(generation, item.Id) };
                    if (profiles.TryGetValue(item.Id, out var profile)) row.OriginalFluxMode = OriginalMode(profile);
                    results.Add(row);
                }
                catch (JsonException) when (unreadable != null)
                {
                    unreadable.Add(item.Id);
                }
            }
            return results;
        }

        // Only the requesting UI thread may replace its visible collection. A later edit or measurement wins.
        private bool PublishHistory(int version, List<ViewResultSpectrum>? rows)
        {
            if (rows == null || version != Volatile.Read(ref historyVersion)
                || rows.Count != 0 && rows[0].RecordKey?.IsCurrent != true) return false;
            HistoryWarning = string.Empty;
            ViewReslutsSelectedIndex = -1;
            if (ViewResluts is SpectrumHistoryCollection history) history.Replace(rows);
            else
            {
                ViewResluts.Clear();
                foreach (var row in rows) ViewResluts.Add(row);
            }
            return true;
        }

        public ViewResultSpectrum SaveMeasurement(
            SprectrumModel item,
            float? eqeVoltage,
            float? eqeCurrentMA,
            SpectrumMeasurementProfile profile)
        {
            ArgumentNullException.ThrowIfNull(item);
            ArgumentNullException.ThrowIfNull(profile);
            long preparationStarted = Stopwatch.GetTimestamp();
            item.BlueRatioVersion = SpectrumBlueLight.FixedBandVersion;
            ViewResultSpectrum viewResultSpectrum = new(item) { AcquisitionFluxMode = eqeVoltage.HasValue && eqeCurrentMA.HasValue };
            viewResultSpectrum.AcquisitionParametersJson = JsonConvert.SerializeObject(new
            {
                profile.MeasurementMode, profile.InputParametersJson, profile.StepDetailsJson
            });
            COLOR_PARA color = item.ColorParam;
            color.fPL = viewResultSpectrum.GetSpectrumSamplesForStorage(color.fPL);
            color.fCCT = viewResultSpectrum.fCCT;
            color.dC = viewResultSpectrum.dC;
            color.fLd = viewResultSpectrum.fLd;
            color.fPur = viewResultSpectrum.fPur;
            color.fRa = viewResultSpectrum.fRa;
            color.fRi = viewResultSpectrum.fRi;
            color.fLav = viewResultSpectrum.fLav;
            item.ColorParam = color;
            if (eqeVoltage.HasValue && eqeCurrentMA.HasValue)
                viewResultSpectrum.CalculateEqeParams(eqeVoltage.Value, eqeCurrentMA.Value);

            item.EqeVoltage = eqeVoltage;
            item.EqeCurrentMA = eqeCurrentMA;
            item.Eqe = viewResultSpectrum.Eqe;
            item.LuminousFlux = viewResultSpectrum.LuminousFlux;
            item.RadiantFlux = viewResultSpectrum.RadiantFlux;
            item.LuminousEfficacy = viewResultSpectrum.LuminousEfficacy;
            item.ExcitationPurity = viewResultSpectrum.Chromaticity.ExcitationPurity;
            item.IsRecalculated = false;
            item.TotalDurationMs = (item.TotalDurationMs ?? 0) + (long)Stopwatch.GetElapsedTime(preparationStarted).TotalMilliseconds;
            viewResultSpectrum.TotalDurationMs = item.TotalDurationMs;

            long generation;
            lock (_databaseGate)
            {
                if (profile.CaptureGeneration is long capture && capture != DatabaseGeneration)
                    throw new InvalidOperationException("测量期间光谱数据库已更换，本次测量未写入新库。");
                EnsureDatabaseInitialized();
                using var db = CreateDb();
                db.Ado.BeginTran();
                try
                {
                    int id = db.Insertable(item).ExecuteReturnIdentity();
                    item.Id = id;
                    viewResultSpectrum.Id = id;
                    profile.SpectrumId = id;
                    profile.IsSuccess = true;
                    profile.PersistDurationMs = (long)Stopwatch.GetElapsedTime(preparationStarted).TotalMilliseconds;
                    profile.TotalDurationMs += profile.PersistDurationMs.Value;
                    db.Insertable(profile).ExecuteCommand();
                    db.Ado.CommitTran();
                }
                catch
                {
                    db.Ado.RollbackTran();
                    profile.SpectrumId = null;
                    profile.IsSuccess = false;
                    throw;
                }
                generation = DatabaseGeneration;
                CancelHistoryQuery();
                viewResultSpectrum.RecordKey = new(generation, viewResultSpectrum.Id);
                // A query can surface this row before the dispatcher publishes the captured result.
                _pendingResultsToPublish[viewResultSpectrum.Id] = viewResultSpectrum;
            }

            PublishResult(viewResultSpectrum, generation);
            return viewResultSpectrum;
        }

        private void PublishResult(ViewResultSpectrum viewResultSpectrum, long generation)
        {
            var pending = KeyValuePair.Create(viewResultSpectrum.Id, viewResultSpectrum);
            void Publish()
            {
                if (!_pendingResultsToPublish.TryRemove(pending) || generation != Volatile.Read(ref _databaseGeneration))
                    return;

                ViewResultSpectrum? publishedResult = ViewResluts.FirstOrDefault(item => item.Id == viewResultSpectrum.Id);
                if (publishedResult == null)
                {
                    ViewResluts.Insert(0, viewResultSpectrum);
                    publishedResult = viewResultSpectrum;
                }

                TrimVisibleResults();
                if (!Config.AutoRefresh)
                    return;

                ViewReslutsSelectedIndex = ViewResluts.IndexOf(publishedResult);
            }

            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
            {
                try
                {
                    var operation = dispatcher.BeginInvoke(Publish);
                    if (operation.Status == System.Windows.Threading.DispatcherOperationStatus.Aborted)
                        _pendingResultsToPublish.TryRemove(pending);
                }
                catch (Exception ex)
                {
                    _pendingResultsToPublish.TryRemove(pending);
                    Debug.WriteLine($"发布光谱结果到界面失败: {ex.Message}");
                }
            }
            else
                Publish();
        }

        private static void ExecuteTransaction(SqlSugarClient db, Action operation)
        {
            db.Ado.BeginTran();
            try
            {
                operation();
                db.Ado.CommitTran();
            }
            catch
            {
                db.Ado.RollbackTran();
                throw;
            }
        }

        private void TrimVisibleResults()
        {
            if (Config.Count <= 0)
                return;

            while (ViewResluts.Count > Config.Count)
                ViewResluts.RemoveAt(ViewResluts.Count - 1);
        }

        public void GenericQuery()
        {
            CancelHistoryQuery();
            SqlSugarClient db;
            long generation;
            lock (_databaseGate)
            {
                generation = DatabaseGeneration;
                EnsureDatabaseInitialized();
                db = CreateDb();
                Interlocked.Increment(ref _activeQuerySessions);
            }
            try
            {
                GenericQuery<SprectrumModel, ViewResultSpectrum> genericQuery = new GenericQuery<SprectrumModel, ViewResultSpectrum>(db, ViewResluts, a => new ViewResultSpectrum(a) { RecordKey = new(generation, a.Id) });
                GenericQueryWindow genericQueryWindow = new GenericQueryWindow(genericQuery) { Owner = Application.Current.GetActiveWindow(), WindowStartupLocation = WindowStartupLocation.CenterOwner };
                genericQueryWindow.ShowDialog();
            }
            finally
            {
                db.Dispose();
                Interlocked.Decrement(ref _activeQuerySessions);
            }
        }

    }
}
