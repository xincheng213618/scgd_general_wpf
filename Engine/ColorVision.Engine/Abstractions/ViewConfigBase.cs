using ColorVision.Common.MVVM;
using ColorVision.Engine.Services;
using System.ComponentModel;
using System.Windows;
using ColorVision.Engine.Utilities;
using ColorVision.Engine.Properties;

namespace ColorVision.Engine
{
    /// <summary>
    /// 配置视图的基类，提供通用配置选项
    /// </summary>
    public abstract class ViewConfigBase : ViewModelBase
    {
        /// <summary>
         /// 获取用于编辑属性的命令
         /// </summary>
        [Browsable(false)]
        public RelayCommand EditCommand { get; set; }

        public ViewConfigBase()
        {
            EditCommand = new RelayCommand(_ => new ResultViewSettingsWindow(this)
            {
                Owner = Application.Current?.GetActiveWindow()
            }.ShowDialog());
        }

        /// <summary>
        /// 指示视图是否应自动刷新
        /// </summary>
        [LocalizedDisplayName("ResultView_AutoRefresh")]
        [LocalizedDescription("ResultView_AutoRefreshHelp")]
        public bool AutoRefreshView { get => _AutoRefreshView; set { _AutoRefreshView = value; OnPropertyChanged(); } }
        private bool _AutoRefreshView = true;

        [LocalizedDisplayName(nameof(Resources.QueryCount)), Category("View")]
        [LocalizedDescription("ResultView_QueryCountHelp")]
        public int Count { get => _Count; set { _Count = value; OnPropertyChanged(); } }
        private int _Count = 50;
    }
}
