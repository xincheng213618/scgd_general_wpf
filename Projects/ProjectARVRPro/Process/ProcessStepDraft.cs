using ColorVision.Common.MVVM;
using ColorVision.Engine.Templates;
using ColorVision.Engine.Templates.Flow;

namespace ProjectARVRPro.Process
{
    /// <summary>步骤卡片的编辑副本。只在明确保存时更换模板或创建新的处理器实例。</summary>
    public sealed class ProcessStepDraft : ViewModelBase
    {
        internal ProcessStepDraft(ProcessMeta step, ProcessManager manager)
        {
            Step = step;
            Name = step.Name ?? string.Empty;
            SocketCode = step.SocketCode ?? string.Empty;
            Templates = manager.templateModels;
            ProcessTypes = ProcessTypeCatalog.CreateOptions(manager.Processes);
            _template = Templates.FirstOrDefault(item => string.Equals(item.Key, step.FlowTemplate, StringComparison.OrdinalIgnoreCase));
            _processType = ProcessTypes.FirstOrDefault(item => item.Process.GetType() == step.Process?.GetType());
        }

        public ProcessMeta Step { get; }
        public string Name { get; set; }
        public string SocketCode { get; set; }
        public IReadOnlyList<TemplateModel<FlowParam>> Templates { get; }
        public IReadOnlyList<ProcessTypeOption> ProcessTypes { get; }

        private TemplateModel<FlowParam>? _template;
        public TemplateModel<FlowParam>? Template
        {
            get => _template;
            set
            {
                if (SetProperty(ref _template, value))
                    OnPropertyChanged(nameof(ResetsCameraOverride));
            }
        }

        private ProcessTypeOption? _processType;
        public ProcessTypeOption? ProcessType
        {
            get => _processType;
            set
            {
                if (SetProperty(ref _processType, value))
                    OnPropertyChanged(nameof(ChangesProcess));
            }
        }

        // 缺失的模板和未加载的处理器必须原样保留，不能默认取下拉列表的第一项。
        internal bool ChangesTemplate => Template != null && !string.Equals(Template.Key, Step.FlowTemplate, StringComparison.OrdinalIgnoreCase);
        public bool ResetsCameraOverride => ChangesTemplate && Step.FlowCameraParameterOverrideConfig.IsEnabled;
        public bool ChangesProcess => ProcessType != null && ProcessType.Process.GetType() != Step.Process?.GetType();
        internal bool HasChanges => ChangesTemplate || ChangesProcess || Name.Trim() != Step.Name || SocketCode != Step.SocketCode;

        private string? _error;
        public string? Error { get => _error; internal set => SetProperty(ref _error, value); }
    }
}
