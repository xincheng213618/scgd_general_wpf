using LocalizedText = global::ProjectARVRPro.DisplayText;
#pragma warning disable CS8622
using ColorVision.Common.MVVM;
using ColorVision.Engine.Templates;
using ColorVision.Engine.Templates.Flow;
using ColorVision.UI;
using Newtonsoft.Json;
using ProjectARVRPro.Process.MTF;
using System.Windows;

namespace ProjectARVRPro.Process
{
    public class ProcessMeta : ViewModelBase
    {
        public ProcessMeta()
        {
            PictureSwitchConfig = new PictureSwitchConfig();
            FlowCameraParameterOverrideConfig = new FlowCameraParameterOverrideConfig();
        }

        public string Name { get => _Name; set { _Name = value; OnPropertyChanged(); OnPropertyChanged(nameof(FlowTemplateError)); } }
        private string _Name;

        public string FlowTemplate { get => _FlowTemplate; set { _FlowTemplate = value; OnPropertyChanged(); RefreshFlowTemplateValidation(); } }
        private string _FlowTemplate;

        [JsonIgnore]
        public bool IsFlowTemplateMissing => FindFlowTemplate() == null;

        [JsonIgnore]
        public string FlowTemplateError => !IsFlowTemplateMissing ? string.Empty
            : string.IsNullOrWhiteSpace(FlowTemplate)
                ? LocalizedText.Format($"流程项“{Name}”尚未选择流程模板。请在“流程处理配置”中重新选择流程模板。")
                : LocalizedText.Format($"流程项“{Name}”找不到流程模板“{FlowTemplate}”。流程可能已改名或删除，请在“流程处理配置”中重新选择流程模板。");

        internal TemplateModel<FlowParam>? FindFlowTemplate() => string.IsNullOrWhiteSpace(FlowTemplate) ? null
            : TemplateFlow.Params.FirstOrDefault(template => string.Equals(template.Key, FlowTemplate, StringComparison.OrdinalIgnoreCase));

        internal TemplateModel<FlowParam> RequireFlowTemplate() => FindFlowTemplate()
            ?? throw new InvalidOperationException(FlowTemplateError);

        internal void RefreshFlowTemplateValidation()
        {
            OnPropertyChanged(nameof(IsFlowTemplateMissing));
            OnPropertyChanged(nameof(FlowTemplateError));
        }

        /// <summary>
        /// Gets or sets the JSON representation of the process configuration.
        /// </summary>
        public string ConfigJson { get => _ConfigJson; set { _ConfigJson = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasProcessConfig)); } }
        private string _ConfigJson = string.Empty;

        public IProcess? Process 
        { 
            get => _Process; 
            set 
            { 
                _Process = value; 
                if (value != null)
                    UnresolvedProcessTypeFullName = null;
                OnPropertyChanged(); 
                OnPropertyChanged(nameof(ProcessTypeName)); 
                OnPropertyChanged(nameof(RecipeConfigTypeName));
                OnPropertyChanged(nameof(ProcessConfigTypeName));
                OnPropertyChanged(nameof(HasRecipeConfig));
                OnPropertyChanged(nameof(HasProcessConfig));
            } 
        }
        private IProcess? _Process;

        public bool IsEnabled { get => _IsEnabled; set { _IsEnabled = value; OnPropertyChanged(); } }
        private bool _IsEnabled = true;

        /// <summary>LUX 文本命令 T00XX 的末两位；与流程顺序和批次 Code 无关。</summary>
        public string SocketCode { get => _SocketCode; set { _SocketCode = value; OnPropertyChanged(); } }
        private string _SocketCode = string.Empty;

        /// <summary>
        /// 执行此流程前的切图配置（可选，默认不启用）
        /// </summary>
        public PictureSwitchConfig PictureSwitchConfig
        {
            get => _PictureSwitchConfig ??= new PictureSwitchConfig();
            set
            {
                if (_PictureSwitchConfig != null)
                    _PictureSwitchConfig.PropertyChanged -= PictureSwitchConfig_PropertyChanged;

                _PictureSwitchConfig = value ?? new PictureSwitchConfig();
                _PictureSwitchConfig.PropertyChanged += PictureSwitchConfig_PropertyChanged;
                OnPropertyChanged();
            }
        }
        private PictureSwitchConfig _PictureSwitchConfig;

        private void PictureSwitchConfig_PropertyChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            OnPropertyChanged(nameof(PictureSwitchConfig));
        }

        /// <summary>
        /// 本流程项的相机参数覆盖；仅修改每次加载后的运行时流程图。
        /// </summary>
        public FlowCameraParameterOverrideConfig FlowCameraParameterOverrideConfig
        {
            get => _FlowCameraParameterOverrideConfig ??= new FlowCameraParameterOverrideConfig();
            set
            {
                if (_FlowCameraParameterOverrideConfig != null)
                    _FlowCameraParameterOverrideConfig.PropertyChanged -= FlowCameraParameterOverrideConfig_PropertyChanged;

                _FlowCameraParameterOverrideConfig = value ?? new FlowCameraParameterOverrideConfig();
                _FlowCameraParameterOverrideConfig.PropertyChanged += FlowCameraParameterOverrideConfig_PropertyChanged;
                OnPropertyChanged();
            }
        }
        private FlowCameraParameterOverrideConfig _FlowCameraParameterOverrideConfig;

        private void FlowCameraParameterOverrideConfig_PropertyChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            OnPropertyChanged(nameof(FlowCameraParameterOverrideConfig));
        }

        public string ProcessTypeName => Process?.GetType().Name ?? string.Empty;
        public string ProcessTypeFullName => Process?.GetType().FullName ?? UnresolvedProcessTypeFullName ?? string.Empty;

        internal string? UnresolvedProcessTypeFullName { get; set; }

        internal bool HasConfiguredProcess => Process != null || !string.IsNullOrWhiteSpace(UnresolvedProcessTypeFullName);

        internal string? GetUnavailableProcessError() => Process == null && HasConfiguredProcess
            ? $"流程项“{Name}”无法加载处理类型“{UnresolvedProcessTypeFullName}”。请恢复处理器或重新选择处理类型。"
            : null;

        internal IProcess? GetProcessForExecution(IReadOnlyList<ProcessMeta>? group = null)
        {
            if (GetUnavailableProcessError() is string error)
                throw new InvalidOperationException(error);
            if (Process is MTF.MTFProcess mtf && group != null)
                return mtf.ForStep(this, group);
            return Process;
        }

        /// <summary>
        /// Gets the recipe config type name from the Process.
        /// </summary>
        [JsonIgnore]
        public string RecipeConfigTypeName => Process?.GetRecipeConfig()?.GetType().Name ?? string.Empty;

        /// <summary>
        /// Gets the process config type name from the Process.
        /// </summary>
        [JsonIgnore]
        public string ProcessConfigTypeName => Process?.GetProcessConfig()?.GetType().Name ?? string.Empty;

        /// <summary>
        /// Gets a value indicating whether a recipe config exists for this process.
        /// </summary>
        [JsonIgnore]
        public bool HasRecipeConfig => Process?.GetRecipeConfig() != null;

        /// <summary>
        /// Gets a value indicating whether a process config exists for this process.
        /// </summary>
        [JsonIgnore]
        public bool HasProcessConfig => Process?.GetProcessConfig() != null;

        /// <summary>
        /// Command to edit the recipe configuration.
        /// </summary>
        [JsonIgnore]
        public RelayCommand EditRecipeConfigCommand => _EditRecipeConfigCommand ??= new RelayCommand(
            a => EditRecipeConfig(),
            a => HasRecipeConfig
        );
        private RelayCommand _EditRecipeConfigCommand;

        /// <summary>
        /// Command to edit the process configuration.
        /// </summary>
        [JsonIgnore]
        public RelayCommand EditProcessConfigCommand => _EditProcessConfigCommand ??= new RelayCommand(
            a => EditProcessConfig(),
            a => HasProcessConfig
        );
        private RelayCommand _EditProcessConfigCommand;

        /// <summary>
        /// Opens the PropertyEditorWindow to edit the recipe configuration.
        /// </summary>
        private void EditRecipeConfig()
        {
            var recipeConfig = Process?.GetRecipeConfig();
            if (recipeConfig == null) return;

            var editor = new PropertyEditorWindow(recipeConfig)
            {
                Owner = Application.Current.GetActiveWindow(),
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };

            editor.ShowDialog();
            if (!ProcessManager.GetInstance().TrySaveProcessGroups())
            {
                MessageBox.Show(
                    Application.Current.GetActiveWindow(),
                    LocalizedText.Format($"Recipe 已修改，但保存 {ProcessManager.GroupPersistFileName} 失败。请检查磁盘空间和文件权限后重试。"),
                    "ColorVision",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }

        /// <summary>
        /// Opens the PropertyEditorWindow to edit the process configuration.
        /// </summary>
        private void EditProcessConfig()
        {
            if (Process == null) return;
            if (Process is CustomMTFProcess mtf)
            {
                if (CustomMTFWindow.TryEdit(Application.Current.GetActiveWindow(), mtf, ProcessManager.GetInstance().OtherMtfScreens(this)))
                    ConfigJson = JsonConvert.SerializeObject(mtf.Config);
                return;
            }

            var config = Process.GetProcessConfig();
            if (config == null) return;

            var editor = new PropertyEditorWindow(config)
            {
                Owner = Application.Current.GetActiveWindow(),
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };

            editor.ShowDialog();

            // Save the config as JSON after editing
            ConfigJson = JsonConvert.SerializeObject(config);
        }

        /// <summary>
        /// Applies the stored config JSON to the process.
        /// </summary>
        public void ApplyConfig()
        {
            if (Process != null && !string.IsNullOrEmpty(ConfigJson))
            {
                Process.SetProcessConfig(ConfigJson);
            }
        }
    }
}
