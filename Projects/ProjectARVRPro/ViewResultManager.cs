#pragma warning disable CA1822,CS8625
using ColorVision.Common.MVVM;
using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.UI;
using Microsoft.Data.Sqlite;
using ProjectARVRPro.Exports;
using ProjectARVRPro.Exports.Lux;
using ProjectARVRPro.ImageExport;
using ProjectARVRPro.Process.Uniformity;
using SqlSugar;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Security.Cryptography;
using System.Windows;

namespace ProjectARVRPro
{
    public enum ResultImageFormat
    {
        PNG = 0,
        JPEG = 1,
    }

    public enum SourceImageFormat
    {
        TIFF = 0,
        PNG = 1,
        BMP = 2,
    }

    public enum SourceImageHighBitFormat
    {
        TIFF = 0,
        PNG = 1,
    }

    public enum SourceTiffCompression
    {
        LZW = 5,
        ZIP = 8,
    }

    public enum ImageExportSize
    {
        完整尺寸 = 0,
        二分之一尺寸 = 2,
        四分之一尺寸 = 4,
    }

    [DisplayName("结果与导出设置")]
    public class ViewResultManagerConfig : ViewModelBase, IConfig
    {
        internal const string DefaultCodeDateFormat = "yyyyMMdd'T'HHmmss.fffffff";

        [DisplayName("默认查询条数"), Category("结果列表")]
        [Description("打开结果列表或点击查询时加载的最新记录数；小于等于0表示全部，不删除历史数据。")]
        public int Count { get => _Count; set { _Count = value; OnPropertyChanged(); } }
        private int _Count = 50;

        [Browsable(false)]
        public double Height { get => _Height; set { _Height = value; OnPropertyChanged(); } }
        private double _Height = 300;

        [DisplayName("结果编号包含 SN"), Category("结果编号")]
        public bool CodeUseSN { get => _CodeUseSN; set { _CodeUseSN = value; OnPropertyChanged(); } }
        private bool _CodeUseSN =true;

        [DisplayName("编号时间格式"), Category("结果编号")]
        [Description("用于生成结果编号的时间部分，不能为空。默认格式为 " + DefaultCodeDateFormat + "。")]
        [AllowNull]
        public string CodeDateFormat
        {
            get => _CodeDateFormat;
            set
            {
                _CodeDateFormat = string.IsNullOrWhiteSpace(value) ? DefaultCodeDateFormat : value;
                OnPropertyChanged();
            }
        }
        private string _CodeDateFormat = DefaultCodeDateFormat;

        internal string CreateFlowCode(string? serialNumber, DateTime timestamp)
        {
            string prefix = CodeUseSN ? serialNumber + "_" : string.Empty;
            string formattedCode = ColorVision.Common.Utilities.Tool.SanitizeFileName(prefix + timestamp.ToString(CodeDateFormat));
            return $"{formattedCode}_{RandomNumberGenerator.GetHexString(16, lowercase: true)}";
        }

        [DisplayName("按日期创建文件夹"), Category("保存选项")]
        public bool SaveByDate { get => _SaveByDate; set { _SaveByDate = value; OnPropertyChanged(); } }
        private bool _SaveByDate;

        [DisplayName("保存 CSV 结果"), Category("保存选项")]
        public bool IsSaveCsv { get => _IsSaveCsv; set { _IsSaveCsv = value; OnPropertyChanged(); } }
        private bool _IsSaveCsv = true;

        [DisplayName("保存原图快捷方式"), Category("原图")]
        [Description("在结果输出目录中创建指向原图文件的快捷方式，不复制原图。")]
        public bool IsSaveLink { get => _IsSaveLink; set { _IsSaveLink = value; OnPropertyChanged(); } }
        private bool _IsSaveLink = true;

        [DisplayName("保存标记图（8位）"), Category("标记图")]
        [Description("保存8位结果图；可选择是否把点位、文字等标记混合到图中")]
        public bool IsSaveImageReuslt
        {
            get => _IsSaveImageReuslt;
            set
            {
                _IsSaveImageReuslt = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ShowResultImageFileNameTemplate));
            }
        }
        private bool _IsSaveImageReuslt;

        [DisplayName("保存 VID 对焦图像"), Category("标记图")]
        [Description("本地 VID 自动聚焦或微聚焦完成后，在图像保存目录写出带 VID 和最佳电机位置的标记图、清晰度曲线及采样 CSV。采样 CSV 需要支持该功能的主程序。")]
        public bool SaveVidFocusImages { get => _SaveVidFocusImages; set { _SaveVidFocusImages = value; OnPropertyChanged(); } }
        private bool _SaveVidFocusImages;

        [DisplayName("标记图按流程模板名称命名"), Category("标记图")]
        [Description("开启后使用标记图文件名模板。同一目录中同名图片会被覆盖。")]
        [PropertyVisibility(nameof(IsSaveImageReuslt))]
        public bool UseFlowNameForResultImage
        {
            get => _UseFlowNameForResultImage;
            set
            {
                _UseFlowNameForResultImage = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ShowResultImageFileNameTemplate));
            }
        }
        private bool _UseFlowNameForResultImage;

        [DisplayName("标记图文件名模板"), Category("标记图")]
        [Description("填写不含扩展名的文件名，支持 {FlowName}（流程模板名）和 {SN}（序列号）。例如 {FlowName} 或 {SN}_{FlowName}。")]
        [PropertyVisibility(nameof(ShowResultImageFileNameTemplate))]
        public string ResultImageFileNameTemplate { get => _ResultImageFileNameTemplate; set { _ResultImageFileNameTemplate = value ?? string.Empty; OnPropertyChanged(); } }
        private string _ResultImageFileNameTemplate = ProjectImageExportService.DefaultResultFileNameTemplate;

        [Browsable(false), Newtonsoft.Json.JsonIgnore]
        public bool ShowResultImageFileNameTemplate => IsSaveImageReuslt && UseFlowNameForResultImage;

        [Browsable(false), EditorBrowsable(EditorBrowsableState.Never)]
        [Newtonsoft.Json.JsonIgnore]
        [Obsolete("结果快照已改为立即异步保存，不再使用保存延时。")]
        public int SaveImageReusltDelay
        {
            get => 0;
            set { }
        }

        [DisplayName("标记图格式"), Category("标记图")]
        [Description("PNG无损并兼容原有result.png；JPEG固定质量100、编码更快但属于有损格式")]
        [PropertyVisibility(nameof(IsSaveImageReuslt))]
        public ResultImageFormat ResultSnapshotFormat
        {
            get => _ResultSnapshotFormat;
            set
            {
                _ResultSnapshotFormat = value is ResultImageFormat.PNG or ResultImageFormat.JPEG
                    ? value
                    : ResultImageFormat.PNG;
                OnPropertyChanged();
            }
        }
        private ResultImageFormat _ResultSnapshotFormat = ResultImageFormat.PNG;

        [DisplayName("标记图尺寸"), Category("标记图")]
        [Description("完整、1/2或1/4宽高；缩小仅用于降低导出耗时和文件大小，不影响测量数据与算法结果")]
        [PropertyVisibility(nameof(IsSaveImageReuslt))]
        public ImageExportSize ResultSnapshotSize
        {
            get => _ResultSnapshotSize;
            set
            {
                _ResultSnapshotSize = value switch
                {
                    ImageExportSize.完整尺寸 or ImageExportSize.二分之一尺寸 or ImageExportSize.四分之一尺寸 => value,
                    _ when (int)value == 4096 => ImageExportSize.二分之一尺寸,
                    _ => ImageExportSize.完整尺寸,
                };
                OnPropertyChanged();
            }
        }
        private ImageExportSize _ResultSnapshotSize = ImageExportSize.完整尺寸;

        [DisplayName("混合保存标记"), Category("标记图")]
        [Description("开启时将点位、文字等标记混合到结果图；关闭时只保存底图")]
        [PropertyVisibility(nameof(IsSaveImageReuslt))]
        public bool ResultSnapshotIncludeOverlays { get => _ResultSnapshotIncludeOverlays; set { _ResultSnapshotIncludeOverlays = value; OnPropertyChanged(); } }
        private bool _ResultSnapshotIncludeOverlays = true;

        [DisplayName("标记图使用热力图底图"), Category("标记图")]
        [Description("开启后用按灰度范围生成的彩色热力图作为标记图底图，沿用标记图的文件名、格式、尺寸与混合标记设置。")]
        [PropertyVisibility(nameof(IsSaveImageReuslt))]
        public bool ResultSnapshotSaveHeatmap { get => _ResultSnapshotSaveHeatmap; set { _ResultSnapshotSaveHeatmap = value; OnPropertyChanged(); } }
        private bool _ResultSnapshotSaveHeatmap;

        [Browsable(false), EditorBrowsable(EditorBrowsableState.Never)]
        [Newtonsoft.Json.JsonIgnore]
        [Obsolete("JPEG质量固定为100，不再向用户开放压缩参数。")]
        public int ResultSnapshotJpegQuality
        {
            get => 100;
            set { }
        }

        [DisplayName("保存原图（保留位深）"), Category("原图")]
        [Description("直接保存ImageEditor当前已加载的原始像素，不混合标记、不改变尺寸；可与8位标记图同时保存")]
        public bool IsSaveSourceImage
        {
            get => _IsSaveSourceImage;
            set
            {
                _IsSaveSourceImage = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ShowSourceFormatWithBmp));
                OnPropertyChanged(nameof(ShowSourceFormatWithoutBmp));
                OnPropertyChanged(nameof(ShowSourceTiffCompression));
                OnPropertyChanged(nameof(ShowSourceImageFileNameTemplate));
            }
        }
        private bool _IsSaveSourceImage;

        [DisplayName("原图按流程模板名称命名"), Category("原图")]
        [Description("开启后使用原图文件名模板。同一目录中同名图片会被覆盖。")]
        [PropertyVisibility(nameof(IsSaveSourceImage))]
        public bool UseFlowNameForSourceImage
        {
            get => _UseFlowNameForSourceImage;
            set
            {
                _UseFlowNameForSourceImage = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ShowSourceImageFileNameTemplate));
            }
        }
        private bool _UseFlowNameForSourceImage;

        [DisplayName("原图文件名模板"), Category("原图")]
        [Description("填写不含扩展名的文件名，支持 {FlowName}（流程模板名）和 {SN}（序列号）。例如 {FlowName}_source。")]
        [PropertyVisibility(nameof(ShowSourceImageFileNameTemplate))]
        public string SourceImageFileNameTemplate { get => _SourceImageFileNameTemplate; set { _SourceImageFileNameTemplate = value ?? string.Empty; OnPropertyChanged(); } }
        private string _SourceImageFileNameTemplate = ProjectImageExportService.DefaultSourceFileNameTemplate;

        [Browsable(false), Newtonsoft.Json.JsonIgnore]
        public bool ShowSourceImageFileNameTemplate => IsSaveSourceImage && UseFlowNameForSourceImage;

        [Browsable(false)]
        public SourceImageFormat SourceExportFormat
        {
            get => _SourceImageFormat;
            set
            {
                _SourceImageFormat = value is SourceImageFormat.TIFF or SourceImageFormat.PNG or SourceImageFormat.BMP
                    ? value
                    : SourceImageFormat.TIFF;
                OnPropertyChanged();
                OnPropertyChanged(nameof(SourceExportFormatWithBmp));
                OnPropertyChanged(nameof(SourceExportFormatWithoutBmp));
                OnPropertyChanged(nameof(ShowSourceTiffCompression));
            }
        }
        private SourceImageFormat _SourceImageFormat = SourceImageFormat.TIFF;

        [DisplayName("原图格式"), Category("原图")]
        [Description("TIFF和PNG保留源图位深；BMP仅在当前ImageEditor源图可无损表示为8位格式时提供")]
        [PropertyVisibility(nameof(ShowSourceFormatWithBmp))]
        [Newtonsoft.Json.JsonIgnore]
        public SourceImageFormat SourceExportFormatWithBmp
        {
            get => SourceExportFormat;
            set => SourceExportFormat = value;
        }

        [DisplayName("原图格式"), Category("原图")]
        [Description("当前ImageEditor源图为高位深格式；PNG和TIFF可保留源图位深，BMP不提供")]
        [PropertyVisibility(nameof(ShowSourceFormatWithoutBmp))]
        [Newtonsoft.Json.JsonIgnore]
        public SourceImageHighBitFormat SourceExportFormatWithoutBmp
        {
            get => SourceExportFormat == SourceImageFormat.PNG
                ? SourceImageHighBitFormat.PNG
                : SourceImageHighBitFormat.TIFF;
            set => SourceExportFormat = value == SourceImageHighBitFormat.PNG
                ? SourceImageFormat.PNG
                : SourceImageFormat.TIFF;
        }

        [Browsable(false), Newtonsoft.Json.JsonIgnore]
        public bool SourceImageSupportsBmp
        {
            get => _SourceImageSupportsBmp;
            set
            {
                if (_SourceImageSupportsBmp == value)
                    return;

                _SourceImageSupportsBmp = value;
                if (!value && SourceExportFormat == SourceImageFormat.BMP)
                    SourceExportFormat = SourceImageFormat.TIFF;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ShowSourceFormatWithBmp));
                OnPropertyChanged(nameof(ShowSourceFormatWithoutBmp));
            }
        }
        private bool _SourceImageSupportsBmp;

        [Browsable(false), Newtonsoft.Json.JsonIgnore]
        public bool ShowSourceFormatWithBmp => IsSaveSourceImage && SourceImageSupportsBmp;

        [Browsable(false), Newtonsoft.Json.JsonIgnore]
        public bool ShowSourceFormatWithoutBmp => IsSaveSourceImage && !SourceImageSupportsBmp;

        [DisplayName("TIFF压缩"), Category("原图")]
        [Description("LZW为推荐默认；ZIP文件仅略小但速度可能慢很多。两者均为无损压缩并保留源图位深")]
        [PropertyVisibility(nameof(ShowSourceTiffCompression))]
        public SourceTiffCompression SourceTiffCompressionMode
        {
            get => _SourceTiffCompression;
            set
            {
                _SourceTiffCompression = value is SourceTiffCompression.LZW or SourceTiffCompression.ZIP
                    ? value
                    : SourceTiffCompression.LZW;
                OnPropertyChanged();
            }
        }
        private SourceTiffCompression _SourceTiffCompression = SourceTiffCompression.LZW;

        [Browsable(false), Newtonsoft.Json.JsonIgnore]
        public bool ShowSourceTiffCompression => IsSaveSourceImage && SourceExportFormat == SourceImageFormat.TIFF;

        [DisplayName("结果输出目录"), PropertyEditorType(typeof(TextSelectFolderPropertiesEditor)), Category("输出路径")]
        [Description("标准 CSV 和 LUX TCP 报表的根目录。图像保存开启跟随时也使用此目录。")]
        public string CsvSavePath { get => _CsvSavePath; set { _CsvSavePath = value; OnPropertyChanged(); } }
        private string _CsvSavePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "ARVR");

        [DisplayName("跟随结果输出目录"), Category("图像路径")]
        [Description("开启时，自动保存的图像和原图快捷方式使用结果输出目录。")]
        public bool FollowResultDirectoryForImages
        {
            get => _followResultDirectoryForImages;
            set { _followResultDirectoryForImages = value; OnPropertyChanged(); }
        }
        private bool _followResultDirectoryForImages = true;

        [DisplayName("图像保存目录"), PropertyEditorType(typeof(TextSelectFolderPropertiesEditor)), Category("图像路径")]
        [PropertyVisibility(nameof(FollowResultDirectoryForImages), isInverted: true)]
        [Description("自动保存的图像和原图快捷方式使用此目录。留空时沿用结果输出目录。")]
        public string ImageSavePath { get => _imageSavePath; set { _imageSavePath = value ?? string.Empty; OnPropertyChanged(); } }
        private string _imageSavePath = string.Empty;

        internal string EffectiveImageSavePath =>
            FollowResultDirectoryForImages || string.IsNullOrWhiteSpace(ImageSavePath) ? CsvSavePath : ImageSavePath;

        [DisplayName("空间不足时自动清理"), Category("磁盘空间")]
        [Description("保存前检查输出盘的剩余空间，不足时从结果、图像或客户报表对应目录中最早的导出文件开始删除。保留原始采集文件和数据库记录。默认关闭。")]
        public bool AutoCleanupEnabled { get => _AutoCleanupEnabled; set { _AutoCleanupEnabled = value; OnPropertyChanged(); } }
        private bool _AutoCleanupEnabled;

        [DisplayName("保留磁盘空间（GB）"), Category("磁盘空间")]
        [Description("剩余空间低于此值时触发清理，达到此值后停止；默认100，必须大于0。按1 GB = 1024³字节计算。正在写入的文件和当前SN目录不会被清理。")]
        [PropertyVisibility(nameof(AutoCleanupEnabled))]
        public int MinimumFreeSpaceGB { get => _MinimumFreeSpaceGB; set { _MinimumFreeSpaceGB = value; OnPropertyChanged(); } }
        private int _MinimumFreeSpaceGB = 100;

        // Retained for old configuration files; ARVRPro has no text-output consumer.
        [Browsable(false)]
        public string TextSavePath { get => _TextSavePath; set { _TextSavePath = value; OnPropertyChanged(); } }
        private string _TextSavePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "ARVR");

        [DisplayName("输出旧版 ARVR 格式"), Category("兼容格式")]
        [Description("启用后，CSV和Socket输出将使用旧版ProjectARVR扁平格式，保持对方系统兼容")]
        public bool UseLegacyARVROutput { get => _UseLegacyARVROutput; set { _UseLegacyARVROutput = value; OnPropertyChanged(); } }
        private bool _UseLegacyARVROutput;

        [DisplayName("保存客户报表"), Category("客制化输出")]
        [Description("启用后按所选客户格式输出XLSX或CSV；LUX格式按SN保存并更新同一个文件")]
        public bool IsSaveCustomXlsx
        {
            get => _IsSaveCustomXlsx;
            set
            {
                _IsSaveCustomXlsx = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ShowCustomProjectName));
                OnPropertyChanged(nameof(ShowLuxMtfFormat));
                OnPropertyChanged(nameof(ShowLuxLuminanceUniformityFormat));
            }
        }
        private bool _IsSaveCustomXlsx;

        [DisplayName("报表格式"), Category("客制化输出")]
        [PropertyVisibility(nameof(IsSaveCustomXlsx))]
        [Description("选择需要追加输出的客户表格格式")]
        public CustomTestResultOutputProfile CustomOutputProfile
        {
            get => _CustomOutputProfile;
            set
            {
                _CustomOutputProfile = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ShowCustomProjectName));
                OnPropertyChanged(nameof(ShowLuxMtfFormat));
                OnPropertyChanged(nameof(ShowLuxLuminanceUniformityFormat));
            }
        }
        private CustomTestResultOutputProfile _CustomOutputProfile = CustomTestResultOutputProfile.金星1_0光机抽检规格_视彩成像色度计;

        [Newtonsoft.Json.JsonIgnore, Browsable(false)]
        public bool ShowCustomProjectName => IsSaveCustomXlsx && !CustomTestResultExportService.IsCustomerCsvProfile(CustomOutputProfile);

        [Newtonsoft.Json.JsonIgnore, Browsable(false)]
        public bool ShowLuxMtfFormat => IsSaveCustomXlsx && CustomOutputProfile == CustomTestResultOutputProfile.LUX_Legacy_CSV;

        [DisplayName("MTF 点位格式"), Category("客制化输出")]
        [PropertyVisibility(nameof(ShowLuxMtfFormat))]
        [Description("058 使用 0F/0.5F/0.8F；048 使用 0F/0.4F/0.8F。应与当前项目的 MTF 点位约定一致。")]
        public LuxMtfPointFormat LuxMtfFormat { get => _luxMtfFormat; set { _luxMtfFormat = value; OnPropertyChanged(); } }
        private LuxMtfPointFormat _luxMtfFormat = LuxMtfPointFormat.Mtf058;

        [Newtonsoft.Json.JsonIgnore, Browsable(false)]
        public bool ShowLuxLuminanceUniformityFormat => IsSaveCustomXlsx && CustomTestResultExportService.IsCustomerCsvProfile(CustomOutputProfile);

        [DisplayName("亮度均匀性格式"), Category("客制化输出")]
        [PropertyVisibility(nameof(ShowLuxLuminanceUniformityFormat))]
        [Description("切换 LUX 客户 CSV 中 W255 亮度均匀性的数值与限值倍率。项目名和单位沿用所选报表格式。")]
        public UniformityDisplayFormat LuxLuminanceUniformityFormat { get => _luxLuminanceUniformityFormat; set { _luxLuminanceUniformityFormat = value; OnPropertyChanged(); } }
        private UniformityDisplayFormat _luxLuminanceUniformityFormat = UniformityDisplayFormat.Percentage;

        [DisplayName("报表项目名称"), Category("客制化输出")]
        [PropertyVisibility(nameof(ShowCustomProjectName))]
        [Description("用于生成每天汇总XLSX文件名，例如 2026-5-21TestResults+ProjectARVRPro.xlsx")]
        public string CustomXlsxProjectName { get => _CustomXlsxProjectName; set { _CustomXlsxProjectName = value; OnPropertyChanged(); } }
        private string _CustomXlsxProjectName = "ProjectARVRPro";

        [DisplayName("报表保存目录"), PropertyEditorType(typeof(TextSelectFolderPropertiesEditor)), Category("客制化输出")]
        [PropertyVisibility(nameof(IsSaveCustomXlsx))]
        [Description("客户XLSX或CSV的输出文件夹。留空时默认使用结果输出目录；LUX格式在这里保存C_<SN>.csv")]
        public string CustomXlsxSavePath { get => _CustomXlsxSavePath; set { _CustomXlsxSavePath = value; OnPropertyChanged(); } }
        private string _CustomXlsxSavePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "ARVR");

        [Browsable(false), EditorBrowsable(EditorBrowsableState.Never)]
        public string CustomXlsxTemplateDirectory
        {
            get => CustomXlsxSavePath;
            set
            {
                if (!string.IsNullOrWhiteSpace(value))
                    CustomXlsxSavePath = value;
            }
        }

        public bool ShouldSerializeCustomXlsxTemplateDirectory() => false;

    }

    internal readonly record struct ArvrResultIdentity(int Id, int BatchId, string SN, string Code, string Model, DateTime CreateTime)
    {
        internal static ArvrResultIdentity From(ProjectARVRReuslt item) =>
            new(item.Id, item.BatchId, item.SN, item.Code, item.Model, item.CreateTime);
    }

    public class ViewResultManager : ViewModelBase,IDisposable
    {
        internal const int MaximumLiveResults = 1000;
        private static volatile ViewResultManager? _instance;
        private static readonly object _locker = new();
        public static ViewResultManager GetInstance() { lock (_locker) { _instance ??= new ViewResultManager(); return _instance; } }
        internal static ResultStatisticsDataStore? GetPreparedStatisticsStore()
        {
            ViewResultManager? manager = _instance;
            return manager != null && string.Equals(manager._databasePath, Path.GetFullPath(SqliteDbPath), StringComparison.OrdinalIgnoreCase)
                ? manager.StatisticsStore
                : null;
        }

        public static string DirectoryPath { get; set; } = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData) + $"\\ColorVision\\Config\\";

        public static string SqliteDbPath { get; set; } = DirectoryPath + "ProjectARVRPro.db";

        public ViewResultManagerConfig Config { get; set; }

        public ObservableCollection<ProjectARVRReuslt> ViewResluts { get; set; } = new ObservableCollection<ProjectARVRReuslt>();

        public RelayCommand QueryCommand { get; set; }
        public RelayCommand GenericQueryCommand { get; set; }

        private readonly string _databasePath;
        private readonly SqlSugarClient _db;
        private readonly string _historyReadConnectionString;
        private readonly SemaphoreSlim _historyReadGate = new(1, 1);
        internal ResultStatisticsDataStore StatisticsStore { get; }

        public ViewResultManager() : this(SqliteDbPath, ConfigService.Instance.GetRequiredService<ViewResultManagerConfig>())
        {
        }

        internal ViewResultManager(string databasePath, ViewResultManagerConfig config)
        {
            _databasePath = Path.GetFullPath(databasePath);
            Config = config;
            QueryCommand = new RelayCommand(a => Query());
            GenericQueryCommand = new RelayCommand(a => GenericQuery());

            _historyReadConnectionString = new SqliteConnectionStringBuilder
            {
                DataSource = _databasePath,
                Mode = SqliteOpenMode.ReadOnly,
                DefaultTimeout = 5,
                Pooling = false
            }.ToString();
            _db = new SqlSugarClient(new ConnectionConfig
            {
                ConnectionString = $"Data Source={_databasePath};Default Timeout=5",
                DbType = DbType.Sqlite,
                IsAutoCloseConnection = true
            });
            _db.Ado.ExecuteCommand("PRAGMA busy_timeout = 5000;");
            _db.Ado.ExecuteCommand("PRAGMA journal_mode = WAL;");
            ResultSqliteSchema.EnsureCreated(_db);
            StatisticsStore = ResultStatisticsDataStore.FromPreparedDatabase(_databasePath);
            LoadAll(Config.Count);
        }
        public void Query()
        {
            Query(null,null,Config.Count);
        }


        /// <summary>
        /// 初始化，从数据库读取数据到ViewResluts，count=-1为全部，否则仅取最新count条
        /// </summary>
        public void LoadAll(int count = 100)
        {
            ViewResluts.Clear();
            var query = _db.Queryable<ProjectARVRReuslt>().OrderBy(x => x.Id, OrderByType.Desc);
            var dbList = count > 0 ? query.Take(count).ToList() : query.ToList();
            foreach (var dbItem in dbList)
            {
                ViewResluts.Add(dbItem);
            }
        }

        public ProjectARVRReuslt? FindByBatchId(int batchId)
        {
            if (batchId <= 0)
                return null;

            ProjectARVRReuslt? loadedResult = ViewResluts.FirstOrDefault(item => item.BatchId == batchId);
            return loadedResult
                ?? _db.Queryable<ProjectARVRReuslt>()
                    .Where(item => item.BatchId == batchId)
                    .OrderBy(item => item.Id, OrderByType.Desc)
                    .First();
        }

        internal ProjectARVRReuslt? FindByOwnedBatch(MeasureBatchModel batch, string flowName, string? databaseKey) =>
            FindPersistedOwnedBatch(_db, batch.Id, batch.Code, flowName, databaseKey);

        private static ProjectARVRReuslt? FindPersistedOwnedBatch(SqlSugarClient db, int batchId, string? code,
            string flowName, string? databaseKey)
        {
            if (batchId <= 0 || string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(databaseKey))
                return null;

            return db.Queryable<ProjectARVRReuslt>()
                .Where(item => item.BatchId == batchId)
                .Where("""
                    "Code" COLLATE BINARY = @code AND "Model" COLLATE BINARY = @flowName AND "BatchDatabaseKey" COLLATE BINARY = @databaseKey
                    """, new { code, flowName, databaseKey })
                .OrderBy(item => item.Id, OrderByType.Desc)
                .First();
        }

        internal ProjectARVRReuslt SaveReplayedBatch(ProjectARVRReuslt item, ObjectiveTestResult objective,
            Func<int, IReadOnlyList<MeasureResultImgModel>> readMeasureResults)
        {
            ArgumentNullException.ThrowIfNull(readMeasureResults);
            if (item.ObjectiveSessionKey == null)
                throw new InvalidOperationException("ARVR 重放缺少检测会话标识。");
            ValidateObjectiveSessionKey(item.ObjectiveSessionKey);
            if (item.Id <= 0)
                ResultImageDimensions.TryPopulate(item, readMeasureResults);
            var record = ObjectiveTestResultRecord.Create(item, objective);
            byte[]? stepPayload = ResultJsonPayloadStorage.Compress(item.ViewResultJson);
            byte[]? objectivePayload = ResultJsonPayloadStorage.Compress(record.ObjectiveTestResultJson);

            ProjectARVRReuslt saved = ResultJsonPayloadStorage.RunDatabaseMaintenance(() =>
            {
                using SqlSugarClient db = CreateSqliteClient(_databasePath);
                db.Ado.Open();
                // Reserve the write lock before checking ownership across ColorVision processes.
                db.Ado.Transaction = ((SqliteConnection)db.Ado.Connection).BeginTransaction(deferred: false);
                int originalId = item.Id;
                try
                {
                    var existing = FindPersistedOwnedBatch(db, item.BatchId, item.Code, item.Model, item.BatchDatabaseKey);
                    if (existing != null)
                    {
                        db.Ado.CommitTran();
                        return existing;
                    }
                    if (item.Id > 0)
                        throw new InvalidOperationException("ARVR 重放结果已经分配记录编号，无法重新写入。");

                    item.Id = db.Insertable(item).ExecuteReturnIdentity();
                    if (stepPayload != null)
                        ResultJsonPayloadStorage.SaveViewResultPayload(db, item.Id, stepPayload);
                    record.ResultId = item.Id;
                    int recordId = db.Insertable(record).ExecuteReturnIdentity();
                    ResultJsonPayloadStorage.SaveObjectiveTestResultPayload(db, recordId, objectivePayload);
                    db.Ado.CommitTran();
                    return item;
                }
                catch
                {
                    item.Id = originalId;
                    db.Ado.RollbackTran();
                    throw;
                }
            });

            if (ReferenceEquals(saved, item))
                AddLiveResult(ViewResluts, item);
            return saved;
        }

        internal bool DeleteResult(ArvrResultIdentity selection)
        {
            if (selection.Id <= 0) return false;
            int deleted = ResultJsonPayloadStorage.RunDatabaseMaintenance(() => _db.Deleteable<ProjectARVRReuslt>()
                .Where(item => item.Id == selection.Id && item.BatchId == selection.BatchId && item.SN == selection.SN
                    && item.Code == selection.Code && item.Model == selection.Model && item.CreateTime == selection.CreateTime)
                .ExecuteCommand());
            if (deleted == 0) return false;

            var displayed = ViewResluts.FirstOrDefault(item => ArvrResultIdentity.From(item) == selection);
            if (displayed != null) ViewResluts.Remove(displayed);
            return true;
        }

        public void Save(ProjectARVRReuslt item) => Save(item, null);

        internal void Save(ProjectARVRReuslt item, ResultSqliteWriteTiming? timing = null,
            Func<int, IReadOnlyList<MeasureResultImgModel>>? readMeasureResults = null)
        {
            if (item == null) return;
            ValidateObjectiveSessionKey(item.ObjectiveSessionKey);

            bool isNew = item.Id <= 0;
            if (isNew)
                ResultImageDimensions.TryPopulate(item, readMeasureResults);

            string? json = item.ViewResultJson;
            timing?.PrepareMs = timing.FinishStage();
            // SQLite and the shared maintenance gate are only needed for the write.
            byte[]? payload = ResultJsonPayloadStorage.Compress(json);
            if (json != null)
                timing?.CompressionMs = timing.FinishStage();
            bool saved = ResultJsonPayloadStorage.RunDatabaseMaintenance(() =>
            {
                timing?.GateWaitMs = timing.FinishStage();
                _db.Ado.BeginTran();
                try
                {
                    timing?.BeginMs = timing.FinishStage();
                    bool rowWritten = isNew;
                    if (isNew)
                    {
                        item.Id = _db.Insertable(item).ExecuteReturnIdentity();
                    }
                    else
                    {
                        rowWritten = _db.Updateable(item)
                            .IgnoreColumns(step => step.ObjectiveSessionKey)
                            .Where(step => step.Id == item.Id)
                            .Where("\"ObjectiveSessionKey\" IS @ownerKey", new { ownerKey = item.ObjectiveSessionKey })
                            .ExecuteCommand() > 0;
                    }

                    timing?.RowMs = timing.FinishStage();
                    if (rowWritten && json != null)
                    {
                        ResultJsonPayloadStorage.SaveViewResultPayload(_db, item.Id, payload);
                        timing?.PayloadMs = timing.FinishStage();
                    }
                    _db.Ado.CommitTran();
                    timing?.CommitMs = timing.FinishStage();
                    return rowWritten;
                }
                catch
                {
                    _db.Ado.RollbackTran();
                    if (isNew)
                        item.Id = 0;
                    throw;
                }
            });

            if (!saved)
            {
                timing?.Succeeded = false;
                return;
            }

            if (isNew || !ViewResluts.Any(x => ReferenceEquals(x, item) || x.Id == item.Id))
                AddLiveResult(ViewResluts, item);
            timing?.PublicationMs = timing.FinishStage();
            timing?.Succeeded = true;
        }

        private static void ValidateObjectiveSessionKey(string? sessionKey)
        {
            if (sessionKey != null && (!Guid.TryParseExact(sessionKey, "N", out Guid key) || key == Guid.Empty))
                throw new InvalidOperationException("ARVR 检测会话标识无效。");
        }

        internal bool MarkResultProcessingCompleted(ProjectARVRReuslt item, DateTime completedAt, ResultSqliteWriteTiming? timing = null)
        {
            ArgumentNullException.ThrowIfNull(item);
            item.ResultProcessingCompletedAt = completedAt;
            timing?.PrepareMs = timing.FinishStage();
            if (item.Id <= 0)
                return false;

            int updatedRows = ResultJsonPayloadStorage.RunDatabaseMaintenance(() =>
            {
                timing?.GateWaitMs = timing.FinishStage();
                int rows = _db.Updateable<ProjectARVRReuslt>()
                    .SetColumns(result => result.ResultProcessingCompletedAt == completedAt)
                    .Where(result => result.Id == item.Id)
                    .ExecuteCommand();
                timing?.RowMs = timing.FinishStage();
                return rows;
            });
            timing?.Succeeded = updatedRows > 0;
            return updatedRows > 0;
        }

        internal bool UpdateSavedImagePaths(
            ProjectARVRReuslt item,
            ResultImageExportPathUpdate update)
        {
            ArgumentNullException.ThrowIfNull(item);
            return ApplySavedImagePathUpdate(item, update, (savedResultImageFileName, savedSourceImageFileName) =>
            {
                int updatedRows = ResultJsonPayloadStorage.RunDatabaseMaintenance(() =>
                    _db.Updateable<ProjectARVRReuslt>()
                        .SetColumns(result => new ProjectARVRReuslt
                        {
                            SavedResultImageFileName = savedResultImageFileName,
                            SavedSourceImageFileName = savedSourceImageFileName,
                        })
                        .Where(result => result.Id == item.Id)
                        .ExecuteCommand());
                if (updatedRows != 1)
                    throw new InvalidOperationException($"未能更新结果图像路径：resultId={item.Id}, affectedRows={updatedRows}");
            });
        }

        internal static bool ApplySavedImagePathUpdate(
            ProjectARVRReuslt item,
            ResultImageExportPathUpdate update,
            Action<string?, string?> persist)
        {
            ArgumentNullException.ThrowIfNull(item);
            ArgumentNullException.ThrowIfNull(persist);

            string? savedResultImageFileName = update.UpdateSavedResultImageFileName
                ? update.SavedResultImageFileName
                : item.SavedResultImageFileName;
            string? savedSourceImageFileName = update.UpdateSavedSourceImageFileName
                ? update.SavedSourceImageFileName
                : item.SavedSourceImageFileName;
            bool resultPathChanged = update.UpdateSavedResultImageFileName
                && !string.Equals(item.SavedResultImageFileName, savedResultImageFileName, StringComparison.OrdinalIgnoreCase);
            bool sourcePathChanged = update.UpdateSavedSourceImageFileName
                && !string.Equals(item.SavedSourceImageFileName, savedSourceImageFileName, StringComparison.OrdinalIgnoreCase);
            if (!resultPathChanged && !sourcePathChanged)
                return false;

            if (item.Id > 0)
                persist(savedResultImageFileName, savedSourceImageFileName);

            item.SavedResultImageFileName = savedResultImageFileName;
            item.SavedSourceImageFileName = savedSourceImageFileName;

            return true;
        }

        public string? LoadViewResultJson(ProjectARVRReuslt item)
        {
            ArgumentNullException.ThrowIfNull(item);
            if (item.ViewResultJson == null && item.Id > 0)
                item.ViewResultJson = ResultJsonPayloadStorage.LoadViewResultJson(_db, item.Id) ?? string.Empty;
            return item.ViewResultJson;
        }

        internal async Task<string?> ReadHistoricalViewResultJsonAsync(int id, CancellationToken cancellationToken)
        {
            await _historyReadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // Keep the gate until the synchronous SQLite read and decompression have finished.
                string? json = await Task.Run(() =>
                {
                    using SqlSugarClient db = CreateHistoryReadClient();
                    return ResultJsonPayloadStorage.LoadViewResultJson(db, id);
                }, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                return json;
            }
            finally
            {
                _historyReadGate.Release();
            }
        }

        public IReadOnlyList<ProjectARVRReuslt> GetObjectiveTestFlowResults(int objectiveRecordId) =>
            ReadObjectiveTestFlowResults(objectiveRecordId, null);

        internal IReadOnlyList<ProjectARVRReuslt> ReadObjectiveTestFlowResults(int objectiveRecordId, Func<ProjectARVRReuslt, bool>? requiresPayload)
        {
            if (objectiveRecordId <= 0)
                return Array.Empty<ProjectARVRReuslt>();

            using SqlSugarClient db = CreateHistoryReadClient();
            // Resolve the batch boundaries, steps and payloads from one committed WAL snapshot.
            db.Ado.Open();
            db.Ado.Transaction = ((SqliteConnection)db.Ado.Connection).BeginTransaction(deferred: true);
            try
            {
                ObjectiveTestResultRecord? record = db.Queryable<ObjectiveTestResultRecord>()
                    .Where(item => item.Id == objectiveRecordId)
                    .First();
                IReadOnlyList<ProjectARVRReuslt> results = [];
                if (record != null)
                {
                    var steps = db.Queryable<ProjectARVRReuslt>().Where(item => item.SN == record.SN);
                    if (!string.IsNullOrEmpty(record.ObjectiveSessionKey))
                    {
                        results = steps.Where(item => item.ObjectiveSessionKey == record.ObjectiveSessionKey)
                            .OrderBy(item => item.Id, OrderByType.Asc).ToList();
                    }
                    else if (record.ResultId > 0 && !string.IsNullOrWhiteSpace(record.SN))
                    {
                        int previousResultId = db.Ado.GetInt($$"""
                            SELECT {{ResultFlowBoundaries.PreviousResultIdSql("O", normalizeSerial: false, excludeKeyedPredecessors: true)}}
                            FROM "ObjectiveTestResultRecord" AS O WHERE O."Id" = @id;
                            """, new SugarParameter("@id", record.Id));
                        results = steps.Where(item => item.Id > previousResultId && item.Id <= record.ResultId
                                && (item.ObjectiveSessionKey == null || item.ObjectiveSessionKey == ""))
                            .OrderBy(item => item.Id, OrderByType.Asc).ToList();
                    }
                    ResultJsonPayloadStorage.LoadViewResultJsons(db, requiresPayload == null ? results : results.Where(requiresPayload));
                }
                db.Ado.CommitTran();
                return results;
            }
            catch
            {
                db.Ado.RollbackTran();
                throw;
            }
        }

        private SqlSugarClient CreateHistoryReadClient() => new(new ConnectionConfig
        {
            ConnectionString = _historyReadConnectionString,
            DbType = DbType.Sqlite,
            IsAutoCloseConnection = true
        });

        internal static void AddLiveResult(ObservableCollection<ProjectARVRReuslt> results, ProjectARVRReuslt item)
        {
            results.Insert(0, item);
            // History remains in SQLite. Do not mutate evicted items: an image export may still own them.
            while (results.Count > MaximumLiveResults)
                results.RemoveAt(results.Count - 1);
        }

        public int SaveObjectiveTestResult(int currentRecordId, ProjectARVRReuslt result, ObjectiveTestResult objectiveTestResult)
            => SaveObjectiveTestResult(currentRecordId, result, objectiveTestResult, null);

        internal int SaveObjectiveTestResult(int currentRecordId, ProjectARVRReuslt result,
            ObjectiveTestResult objectiveTestResult, ResultSqliteWriteTiming? timing)
        {
            if (result == null || objectiveTestResult == null) return currentRecordId;

            var record = ObjectiveTestResultRecord.CreateMetadata(result, objectiveTestResult);
            timing?.PrepareMs = timing.FinishStage();
            // Serialization and compression share one stage before the database write lock.
            byte[]? payload = ResultJsonPayloadStorage.CompressObjectiveTestResult(objectiveTestResult);
            timing?.CompressionMs = timing.FinishStage();
            return ResultJsonPayloadStorage.RunDatabaseMaintenance(() =>
            {
                timing?.GateWaitMs = timing.FinishStage();
                _db.Ado.BeginTran();
                try
                {
                    timing?.BeginMs = timing.FinishStage();
                    if (record.ObjectiveSessionKey != null && !HasSavedObjectiveStep(_db, record))
                        throw new InvalidOperationException("未找到属于本次 ARVR 检测的流程结果。");

                    // Preserve the original session start, key, and finalization state in SQLite.
                    record.Id = currentRecordId;
                    if (record.Id <= 0 && record.ObjectiveSessionKey != null)
                        record.Id = _db.Queryable<ObjectiveTestResultRecord>()
                            .Where(item => item.ObjectiveSessionKey == record.ObjectiveSessionKey).Select(item => item.Id).First();

                    if (record.Id <= 0 || _db.Updateable(record)
                        .IgnoreColumns(x => new { x.CreateTime, x.IsFinalized, x.ObjectiveSessionKey })
                        .Where(x => x.Id == record.Id)
                        .Where("\"ObjectiveSessionKey\" IS @ownerKey", new { ownerKey = record.ObjectiveSessionKey })
                        .ExecuteCommand() == 0)
                    {
                        if (record.Id > 0 && _db.Queryable<ObjectiveTestResultRecord>().Any(item => item.Id == record.Id))
                            throw new InvalidOperationException("批次记录已属于另一轮 ARVR 检测。");

                        record.Id = 0;
                        record.Id = _db.Insertable(record).ExecuteReturnIdentity();
                    }

                    timing?.RowMs = timing.FinishStage();
                    ResultJsonPayloadStorage.SaveObjectiveTestResultPayload(_db, record.Id, payload);
                    timing?.PayloadMs = timing.FinishStage();
                    _db.Ado.CommitTran();
                    timing?.CommitMs = timing.FinishStage();
                    timing?.Succeeded = true;
                    return record.Id;
                }
                catch
                {
                    _db.Ado.RollbackTran();
                    throw;
                }
            });
        }

        internal int FinalizeObjectiveTestResult(ObjectiveTestResultRecord snapshot, DateTime completedAt)
        {
            if (snapshot.Id < 0 || snapshot.ResultId <= 0)
                return 0;
            if (snapshot.Id == 0 && (!Guid.TryParseExact(snapshot.ObjectiveSessionKey, "N", out Guid sessionKey) || sessionKey == Guid.Empty))
                return 0;

            byte[]? payload = ResultJsonPayloadStorage.Compress(snapshot.ObjectiveTestResultJson);
            if (payload == null)
                return 0;

            snapshot.IsFinalized = true;
            snapshot.UpdateTime = completedAt;
            return ResultJsonPayloadStorage.RunDatabaseMaintenance(() =>
            {
                using SqlSugarClient db = CreateSqliteClient(_databasePath);
                db.Ado.Open();
                db.Ado.Transaction = ((SqliteConnection)db.Ado.Connection).BeginTransaction(deferred: false);
                try
                {
                    int updated = 0;
                    int recordId = snapshot.Id;
                    if (HasSavedObjectiveStep(db, snapshot))
                    {
                        if (recordId == 0)
                            recordId = db.Queryable<ObjectiveTestResultRecord>()
                                .Where(item => item.ObjectiveSessionKey == snapshot.ObjectiveSessionKey && item.SN == snapshot.SN)
                                .Select(item => item.Id).First();

                        // Only a session that has never received a summary ID may create its terminal row.
                        if (recordId == 0)
                        {
                            recordId = db.Insertable(snapshot).ExecuteReturnIdentity();
                            updated = 1;
                        }
                        else
                        {
                            updated = db.Updateable(snapshot)
                                .IgnoreColumns(item => new { item.Id, item.CreateTime, item.ObjectiveSessionKey })
                                .Where(item => item.Id == recordId && item.SN == snapshot.SN
                                    && (item.IsFinalized == false || item.IsFinalized == null))
                                .Where("\"ObjectiveSessionKey\" IS @ownerKey", new { ownerKey = snapshot.ObjectiveSessionKey })
                                .ExecuteCommand();
                        }
                        if (updated > 0)
                            ResultJsonPayloadStorage.SaveObjectiveTestResultPayload(db, recordId, payload);
                    }
                    db.Ado.CommitTran();
                    if (updated > 0)
                        snapshot.Id = recordId;
                    return updated;
                }
                catch
                {
                    db.Ado.RollbackTran();
                    throw;
                }
            });
        }

        private static bool HasSavedObjectiveStep(SqlSugarClient db, ObjectiveTestResultRecord record) =>
            db.Queryable<ProjectARVRReuslt>()
                .Where(step => step.Id == record.ResultId && step.SN == record.SN)
                .Where("\"ObjectiveSessionKey\" IS @ownerKey", new { ownerKey = record.ObjectiveSessionKey })
                .Any();

        public IReadOnlyList<CycleTimeGroup> QueryCycleTimeGroups(
            DateTime? from = null,
            DateTime? toExclusive = null,
            string? sn = null,
            bool? result = null,
            int count = -1)
        {
            using SqlSugarClient db = CreateSqliteClient();
            ISugarQueryable<ProjectARVRReuslt> query = db.Queryable<ProjectARVRReuslt>()
                .Where(item => item.SN != string.Empty);
            if (from.HasValue)
            {
                // Include a lead-in window so an execution crossing midnight is grouped before
                // applying the completion-time filter below. This legacy table has no stable
                // execution id, so retain the prior one-day boundary rather than silently
                // truncating a long prepared/session run.
                DateTime scanFrom = from.Value.Date.AddDays(-1);
                query = query.Where(item => item.CreateTime >= scanFrom);
            }
            if (toExclusive.HasValue)
            {
                DateTime scanTo = toExclusive.Value.Date.AddDays(1);
                query = query.Where(item => item.CreateTime < scanTo);
            }
            if (!string.IsNullOrWhiteSpace(sn))
                query = query.Where(item => item.SN.Contains(sn));

            List<CycleTimeResultSample> samples = query
                .Select(item => new CycleTimeResultSample
                {
                    Id = item.Id,
                    SN = item.SN,
                    TestType = item.TestType,
                    Result = item.Result,
                    RunTime = item.RunTime,
                    CreateTime = item.CreateTime
                })
                .ToList();

            IEnumerable<CycleTimeGroup> groups = CycleTimeCalculator.Calculate(samples);
            if (from.HasValue)
                groups = groups.Where(group => group.LastTime >= from.Value);
            if (toExclusive.HasValue)
                groups = groups.Where(group => group.LastTime < toExclusive.Value);
            if (result.HasValue)
                groups = groups.Where(group => group.Result == result.Value);
            if (count > 0)
                groups = groups.Take(count);
            return groups.ToList();
        }

        public IReadOnlyList<ProjectARVRReuslt> QueryCycleTimeDetails(CycleTimeGroup group)
        {
            if (group == null || string.IsNullOrWhiteSpace(group.SN))
            {
                return [];
            }

            using SqlSugarClient db = CreateSqliteClient();
            return db.Queryable<ProjectARVRReuslt>()
                .Where(item => item.SN == group.SN && item.Id >= group.FirstId && item.Id <= group.LatestId)
                .OrderBy(item => item.Id, OrderByType.Asc)
                .ToList();
        }

        private static SqlSugarClient CreateSqliteClient(string? databasePath = null)
        {
            return new SqlSugarClient(new ConnectionConfig
            {
                ConnectionString = $"Data Source={databasePath ?? SqliteDbPath};Default Timeout=5",
                DbType = DbType.Sqlite,
                IsAutoCloseConnection = true
            });
        }

        public void GenericQuery()
        {
            GenericQuery<ProjectARVRReuslt> genericQuery = new GenericQuery<ProjectARVRReuslt>(_db,ViewResluts);
            GenericQueryWindow genericQueryWindow = new GenericQueryWindow(genericQuery) { Owner = Application.Current.GetActiveWindow(), WindowStartupLocation = WindowStartupLocation.CenterOwner }; ;
            genericQueryWindow.ShowDialog();
        }

        /// <summary>
        /// 根据条件查询，举例：根据SN或Model等
        /// </summary>
        public void Query(string model = null, string sn = null, int count = -1)
        {
            ViewResluts.Clear();

            var query = _db.Queryable<ProjectARVRReuslt>();
            if (!string.IsNullOrWhiteSpace(model))
                query = query.Where(item => item.Model.Contains(model.Trim()));
            if (!string.IsNullOrWhiteSpace(sn))
                query = query.Where(item => item.SN.Contains(sn.Trim()));
            query = query.OrderBy(x => x.Id, OrderByType.Desc);
            var dbList = count > 0 ? query.Take(count).ToList() : query.ToList();

            foreach (var dbItem in dbList)
            {
                ViewResluts.Add(dbItem);
            }
        }

        public void Dispose()
        {
            _db?.Dispose();
            GC.SuppressFinalize(this);
        }
    }
}
