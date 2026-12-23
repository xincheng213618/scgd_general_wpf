using ColorVision.Common.MVVM;
using ProjectARVRPro.Process.MTF.MTFHV0478_5;
using System.Collections.ObjectModel;

namespace ProjectARVRPro.Process
{
    /// <summary>
    /// 代表一组有序的流程配置，用于不同产品/场景的测试方案切换。
    /// </summary>
    public class ProcessGroup : ViewModelBase
    {
        /// <summary>
        /// 组名（唯一标识）
        /// </summary>
        public string Name { get => _Name; set { if (_Name != value) { _Name = value; OnPropertyChanged(); } } }
        private string _Name;

        /// <summary>
        /// 组内的流程列表
        /// </summary>
        public ObservableCollection<ProcessMeta> ProcessMetas { get; set; } = new();

        internal string? OpticalCalibrationId { get; set; }
        internal bool OpticalCalibrationEnabled { get; set; }

        internal string? GetDuplicateMtfOutputKeyError()
        {
            var stepsByKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (ProcessMeta step in ProcessMetas)
            {
                if (!step.IsEnabled || step.Process is not MTFHV0478_5Process mtf)
                    continue;

                string key = mtf.Config.GetOutputKey();
                if (stepsByKey.TryGetValue(key, out string? previousStep))
                    return DisplayText.Format($"流程“{previousStep}”和“{step.Name}”的 MTF 输出 Key 都是“{key}”。请在导出配置中为两步填写不同的 Key。");

                stepsByKey.Add(key, step.Name);
            }
            return null;
        }
    }
}
