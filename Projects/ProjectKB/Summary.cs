using ColorVision.Common.MVVM;
using ColorVision.UI;
using LocalizedText = global::ProjectKB.DisplayText;
using log4net;
using ProjectKB.Auth;
using System.ComponentModel;
using System.Windows;

namespace ProjectKB
{
    public class Summary : ViewModelBase
    {
        [DisplayName("启用ShopFloor"), Category("KB")]
        public bool UseMes { get => _UseMesh; set { _UseMesh = value; OnPropertyChanged(); } }
        private bool _UseMesh = true;

        [DisplayName("自动上传SN"), Category("KB")]
        public bool AutoUploadSN { get => _AutoUploadSN; set { _AutoUploadSN = value; OnPropertyChanged(); } }
        private bool _AutoUploadSN;

        /// <summary>
        /// 线别
        /// </summary>
        [DisplayName("站别")]
        public string Stage { get => _Stage; set { _Stage = value; OnPropertyChanged(); } }
        private string _Stage = "F100";

        /// <summary>
        /// 线别
        /// </summary>
        [DisplayName("线别")]
        public string LineNO { get => _LineNO; set { _LineNO = value; OnPropertyChanged(); } }
        private string _LineNO = string.Empty;
        /// <summary>
        /// 工号
        /// </summary>
        [DisplayName("工号")]
        public string WorkerNO { get => _WorkerNO; set { _WorkerNO = value; OnPropertyChanged(); } }
        private string _WorkerNO = string.Empty;

        [DisplayName("Opno")]
        public string Opno { get => _Opno; set { _Opno = value; OnPropertyChanged(); } }
        private string _Opno = string.Empty;

        
        [DisplayName("设备号")]
        public string MachineNO { get => _MachineNO; set { _MachineNO = value; OnPropertyChanged(); } }
        private string _MachineNO = string.Empty;

        /// <summary>
        /// 目标生产
        /// </summary>
        [DisplayName("目标生产")]
        public int TargetProduction { get => _TargetProduction; set { _TargetProduction = value; OnPropertyChanged(); } }
        private int _TargetProduction;

    }

    public class SummaryManager
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(SummaryManager));
        private static SummaryManager _instance;
        private static readonly object _locker = new();
        private readonly KBConfigurationFile file;
        public static SummaryManager GetInstance() { lock (_locker) { _instance ??= new SummaryManager(); return _instance; } }
        public RelayCommand EditCommand { get; set; }
        public RelayCommand OpenStatisticsCommand { get; set; }

        public static string DirectoryPath { get; set; } = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData) + $"\\ColorVision\\Config\\";

        public static string ConfigPath { get; set; } = DirectoryPath + "ProjectKBSummary.json";


        public Summary Summary { get; set; } = new Summary();
        internal string? LoadError { get; }

        public SummaryManager() : this(ConfigPath) { }

        internal SummaryManager(string path)
        {
            EditCommand = new RelayCommand(a => Edit());
            OpenStatisticsCommand = new RelayCommand(a => OpenStatistics());
            file = new KBConfigurationFile(path);

            try
            {
                if (file.Load<Summary>() is Summary summary) Summary = summary;
                else file.Save(Summary);
            }
            catch (Exception ex) when (KBConfigurationFile.IsFileError(ex))
            {
                LoadError = LocalizedText.Get("键盘生产信息配置不可用。请检查配置文件，恢复后重启软件。");
                log.Error(LoadError, ex);
            }
        }

        public void Edit()
        {
            if (!KBAuthManager.GetInstance().RequireAdmin(Application.Current.GetActiveWindow())) return;
            if (LoadError is string error)
            {
                MessageBox.Show(error, LocalizedText.Get("键盘生产信息配置"), MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            new PropertyEditorWindow(Summary) { Owner =Application.Current.GetActiveWindow(), WindowStartupLocation = System.Windows.WindowStartupLocation.CenterOwner }.ShowDialog();
            this.Save();
        }

        public static void OpenStatistics()
        {
            Window? owner = Application.Current.GetActiveWindow();
            new KBProductionStatisticsWindow
            {
                Owner = owner,
                WindowStartupLocation = owner == null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner
            }.Show();
        }

        public void Save()
        {
            if (LoadError != null) return;
            try
            {
                file.Save(Summary);
            }
            catch (Exception ex) when (KBConfigurationFile.IsFileError(ex))
            {
                log.Error("保存键盘生产信息配置失败。", ex);
            }
        }

        public static Summary? LoadFromFile(string filePath)
        {
            try
            {
                return new KBConfigurationFile(filePath).Load<Summary>();
            }
            catch (Exception ex) when (KBConfigurationFile.IsFileError(ex))
            {
                log.Error($"读取键盘生产信息配置失败：{filePath}", ex);
                return null;
            }
        }
    }


}
