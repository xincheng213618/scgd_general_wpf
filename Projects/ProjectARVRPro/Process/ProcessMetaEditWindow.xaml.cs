using LocalizedText = global::ProjectARVRPro.DisplayText;
#pragma warning disable CA1852
using ColorVision.Common.MVVM;
using ColorVision.Engine.Templates;
using ColorVision.Engine.Templates.Flow;
using ColorVision.UI;
using Newtonsoft.Json;
using ProjectARVRPro.Process.KeyedResults.FieldOfView;
using ProjectARVRPro.Process.MTF;
using ProjectARVRPro.Process.W51;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace ProjectARVRPro.Process
{
    public partial class ProcessMetaEditWindow : Window
    {
        private readonly ProcessMetaEditViewModel _viewModel;

        public string MetaName => _viewModel.MetaName.Trim();
        public TemplateModel<FlowParam>? SelectedTemplate => _viewModel.SelectedTemplate;
        public IProcess? SelectedProcess => _viewModel.SelectedProcess;
        public bool IsMetaEnabled => _viewModel.IsEnabled;
        internal bool IsEditingProcessType => _viewModel.IsProcessPage;
        internal IEnumerable<CustomMTFConfig> OtherMtfScreens { get; init; } = [];

        public ProcessMetaEditWindow(
            IEnumerable<TemplateModel<FlowParam>> templates,
            IEnumerable<IProcess> processes,
            string title,
            string metaName = "",
            string flowTemplate = "",
            IProcess? process = null,
            bool isEnabled = true,
            bool showMetaFields = true,
            bool isEdit = false,
            ProcessMetaEditTarget editTarget = ProcessMetaEditTarget.Choice,
            Func<string, bool>? isMetaNameTaken = null)
        {
            InitializeComponent();
            ColorVision.Themes.ThemeManagerExtensions.ApplyCaption(this);
            Title = title;
            _viewModel = new ProcessMetaEditViewModel(
                templates,
                processes,
                metaName,
                flowTemplate,
                process,
                isEnabled,
                showMetaFields,
                isEdit,
                editTarget,
                isMetaNameTaken);
            DataContext = _viewModel;
            _viewModel.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(ProcessMetaEditViewModel.SelectedProcess))
                    RefreshDraftConfigPanel();
            };
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            if (_viewModel.IsCreateBasicsPage && _viewModel.ShowMetaFields)
                CreateTemplateSelector.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));

            RefreshDraftConfigPanel();
            if (_viewModel.SelectedOption is { } option) ProcessCards.ScrollIntoView(option);
        }

        protected override void OnPreviewKeyDown(KeyEventArgs e)
        {
            base.OnPreviewKeyDown(e);
            if (!_viewModel.IsProcessPage) return;
            if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
            {
                ProcessSearch.Focus();
                ProcessSearch.SelectAll();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape && _viewModel.IsSearching)
            {
                _viewModel.ProcessSearchText = string.Empty;
                e.Handled = true;
            }
        }

        private void Primary_Click(object sender, RoutedEventArgs e)
        {
            if (_viewModel.IsCreateBasicsPage)
            {
                if (!ValidateTemplate() || !ValidateName())
                    return;

                _viewModel.GoToProcessPage();
                RefreshDraftConfigPanel();
                return;
            }

            if (_viewModel.IsEditTemplatePage && !ValidateTemplate())
                return;

            if (_viewModel.IsProcessPage && SelectedProcess == null)
            {
                MessageBox.Show(this, LocalizedText.Get("请选择处理类型"), "ColorVision");
                return;
            }

            DialogResult = true;
        }

        private bool ValidateName()
        {
            if (!_viewModel.ShowMetaFields)
                return true;

            string name = MetaName;
            if (name.Length == 0)
            {
                MessageBox.Show(this, LocalizedText.Get("名称不能为空"), "ColorVision");
                return false;
            }

            if (_viewModel.IsMetaNameTaken(name))
            {
                MessageBox.Show(this, LocalizedText.Get("名称重复"), "ColorVision");
                return false;
            }

            return true;
        }

        private bool ValidateTemplate()
        {
            if (SelectedTemplate == null)
            {
                MessageBox.Show(this, LocalizedText.Get("请选择流程模板"), "ColorVision");
                return false;
            }

            return true;
        }

        private void Back_Click(object sender, RoutedEventArgs e)
        {
            _viewModel.GoBack();
        }

        private void EditTemplate_Click(object sender, RoutedEventArgs e)
        {
            _viewModel.BeginEditTemplate();
        }

        private void EditProcess_Click(object sender, RoutedEventArgs e)
        {
            _viewModel.BeginEditProcess();
            RefreshDraftConfigPanel();
        }

        private void ClearProcessSearch_Click(object sender, RoutedEventArgs e)
        {
            _viewModel.ProcessSearchText = string.Empty;
            ProcessSearch.Focus();
        }

        private void ProcessType_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // Refreshing ItemsSource temporarily clears the ListBox. Only a new card should replace the draft.
            if (e.OriginalSource == ProcessCards && ProcessCards.SelectedItem is ProcessTypeOption option)
            {
                _viewModel.SelectedOption = option;
                ProcessCards.ScrollIntoView(option);
            }
        }

        private void ShowReference_Click(object sender, RoutedEventArgs e)
        {
            if (ReferencePreview.Source is not { } source) return;
            var preview = new Window
            {
                Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Title = $"{_viewModel.SelectedOption?.DisplayName} · {LocalizedText.Get("参考示意图")}",
                Width = Math.Min(860, ActualWidth * .85), Height = Math.Min(570, ActualHeight * .85),
                Background = Background, Content = new Image { Source = source, Margin = new Thickness(12) }
            };
            ColorVision.Themes.ThemeManagerExtensions.ApplyCaption(preview);
            preview.PreviewKeyDown += (_, key) => { if (key.Key == Key.Escape) preview.Close(); };
            preview.ShowDialog();
        }

        private void RefreshDraftConfigPanel()
        {
            if (!IsInitialized || DraftProcessConfigPanel == null)
                return;

            DraftProcessConfigPanel.Children.Clear();
            ConfigScroll.ScrollToTop();
            if (SelectedProcess is CustomMTFProcess mtf)
            {
                // Only change this card's draft. The outer Save commits it to the step.
                DraftProcessConfigPanel.Children.Add(new CustomMTFPanel(mtf, OtherMtfScreens, () =>
                {
                    _viewModel.RefreshPreview();
                    RefreshDraftConfigPanel();
                }));
                return;
            }

            object? config = SelectedProcess?.GetProcessConfig();
            if (config == null)
            {
                var placeholder = new TextBlock
                {
                    Text = SelectedProcess == null ? LocalizedText.Get("选择处理类型后显示配置") : LocalizedText.Get("此处理类型无需额外配置"),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 10, 0, 0)
                };
                placeholder.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
                DraftProcessConfigPanel.Children.Add(placeholder);
                return;
            }

            DraftProcessConfigPanel.Children.Add(PropertyEditorHelper.GenPropertyEditorControl(config,
                advancedOptions: new PropertyEditorAdvancedOptions(_ => false) { ShowFirstCategoryHeader = false, PropertyLabelWidth = 156 }));
        }
    }

    public enum ProcessMetaEditTarget
    {
        Choice,
        Template,
        Process
    }

    internal enum ProcessMetaEditPage
    {
        CreateBasics,
        EditChoice,
        EditTemplate,
        Process
    }

    internal sealed class ProcessMetaEditViewModel : ViewModelBase
    {
        private readonly IReadOnlyList<ProcessTypeOption> _allOptions;
        private readonly List<TemplateModel<FlowParam>> _allTemplates;
        private readonly TemplateModel<FlowParam>? _originalTemplate;
        private readonly ProcessTypeOption? _originalOption;
        private readonly IProcess? _originalProcess;
        private readonly ProcessMetaEditTarget _editTarget;
        private readonly Func<string, bool>? _isMetaNameTaken;
        private string? _suggestedMetaName;

        public ObservableCollection<TemplateModel<FlowParam>> VisibleTemplates { get; } = new();
        public ObservableCollection<string> Categories { get; } = new();
        public IReadOnlyList<string> Subcategories { get; }
        public IReadOnlyList<ProcessTypeOption> VisibleProcesses { get; private set; } = [];
        public int ProcessCardColumns => VisibleProcesses.Count > 0 && VisibleProcesses.All(option => option.Subcategory == ProcessTypeCatalog.MtfSubcategory) ? 3 : 2;
        private readonly Dictionary<ProcessTypeOption, IProcess> _drafts = new();

        public bool IsEditMode { get; }
        public bool ShowMetaFields { get; }
        public GridLength MetaColumnWidth => ShowMetaFields ? new GridLength(280) : new GridLength(0);

        public string MetaName
        {
            get => _metaName;
            set
            {
                if (_metaName == value)
                    return;

                _metaName = value;
                OnPropertyChanged();
            }
        }
        private string _metaName;

        public bool IsEnabled
        {
            get => _isEnabled;
            set
            {
                if (_isEnabled == value)
                    return;

                _isEnabled = value;
                OnPropertyChanged();
            }
        }
        private bool _isEnabled;

        public TemplateModel<FlowParam>? SelectedTemplate
        {
            get => _selectedTemplate;
            set
            {
                if (_selectedTemplate == value)
                    return;

                _selectedTemplate = value;
                if (!IsEditMode && ShowMetaFields && value?.Key is string templateName &&
                    (string.IsNullOrWhiteSpace(MetaName) || MetaName == _suggestedMetaName))
                {
                    string baseName = templateName.Trim();
                    string name = baseName;
                    for (int suffix = 1; IsMetaNameTaken(name); suffix++)
                        name = $"{baseName}（{suffix}）";

                    _suggestedMetaName = name;
                    MetaName = name;
                }

                OnPropertyChanged();
            }
        }
        private TemplateModel<FlowParam>? _selectedTemplate;

        public string TemplateSearchText
        {
            get => _templateSearchText;
            set
            {
                if (_templateSearchText == value)
                    return;

                _templateSearchText = value;
                OnPropertyChanged();
                RefreshVisibleTemplates();
            }
        }
        private string _templateSearchText = string.Empty;

        public string ProcessSearchText
        {
            get => _processSearchText;
            set
            {
                if (_processSearchText == value) return;
                // A later query can hide the card the user just chose in this search.
                if (!IsSearching || SelectedOption != null) _searchSelection = SelectedOption;
                _processSearchText = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsSearching));
                if (!IsSearching && _searchSelection is { } selected)
                {
                    _selectedCategory = selected.Category;
                    OnPropertyChanged(nameof(SelectedCategory));
                    OnPropertyChanged(nameof(ShowSubcategories));
                    RefreshSubcategories(selected.Subcategory);
                    SelectedOption = selected;
                }
                RefreshVisibleProcesses();
            }
        }
        private string _processSearchText = string.Empty;
        private ProcessTypeOption? _searchSelection;
        public bool IsSearching => !string.IsNullOrWhiteSpace(ProcessSearchText);

        public string? SelectedCategory
        {
            get => _selectedCategory;
            set
            {
                if (_selectedCategory == value)
                    return;

                _selectedCategory = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ShowSubcategories));

                if (SelectedOption?.Category != value)
                    SelectedOption = null;

                RefreshSubcategories();
                RefreshVisibleProcesses();
            }
        }
        private string? _selectedCategory;

        public string? SelectedSubcategory
        {
            get => _selectedSubcategory;
            set
            {
                if (_selectedSubcategory == value)
                    return;

                _selectedSubcategory = value;
                OnPropertyChanged();

                if (SelectedOption?.Subcategory != value)
                    SelectedOption = null;

                RefreshVisibleProcesses();
            }
        }
        private string? _selectedSubcategory;

        public bool ShowSubcategories => SelectedCategory == ProcessTypeCatalog.ArvrCategory;

        public ProcessTypeOption? SelectedOption
        {
            get => _selectedOption;
            set
            {
                if (_selectedOption == value)
                    return;

                if (_selectedOption != null && _selectedProcessDraft != null)
                    _drafts[_selectedOption] = _selectedProcessDraft;
                _selectedOption = value;
                _selectedProcessDraft = value == null ? null : _drafts.GetValueOrDefault(value) ?? CreateProcessDraft(value.Process);
                OnPropertyChanged();
                OnPropertyChanged(nameof(SelectedProcess));
                RefreshPreview();
            }
        }
        private ProcessTypeOption? _selectedOption;
        private IProcess? _selectedProcessDraft;

        public IProcess? SelectedProcess => _selectedProcessDraft;

        private bool _showMarks = true;
        public bool ShowMarks
        {
            get => _showMarks;
            set
            {
                if (SetProperty(ref _showMarks, value)) RefreshPreview();
            }
        }

        public DrawingImage? Preview => SelectedProcess is CustomMTFProcess mtf
            ? ProcessReferenceImage.Create(nameof(CustomMTFProcess), ShowMarks, mtf.Config)
            : ShowMarks ? SelectedOption?.ReferenceImage : SelectedOption?.InputPattern;

        internal void RefreshPreview() => OnPropertyChanged(nameof(Preview));

        public bool IsCreateBasicsPage => CurrentPage == ProcessMetaEditPage.CreateBasics;
        public bool IsEditChoicePage => CurrentPage == ProcessMetaEditPage.EditChoice;
        public bool IsEditTemplatePage => CurrentPage == ProcessMetaEditPage.EditTemplate;
        public bool IsProcessPage => CurrentPage == ProcessMetaEditPage.Process;
        public bool CanGoBack => !IsEditMode
            ? IsProcessPage
            : _editTarget == ProcessMetaEditTarget.Choice && (IsProcessPage || IsEditTemplatePage);
        public bool ShowPrimaryButton => !IsEditChoicePage;
        public string PrimaryButtonText => IsCreateBasicsPage ? "下一步" : "保存";
        public string StepText => !IsEditMode
            ? (IsCreateBasicsPage ? "步骤 1 / 2" : "步骤 2 / 2")
            : (IsEditChoicePage ? "选择修改项" : "单项编辑");

        public string PageTitle => CurrentPage switch
        {
            ProcessMetaEditPage.CreateBasics => "选择流程模板",
            ProcessMetaEditPage.EditChoice => "选择要修改的内容",
            ProcessMetaEditPage.EditTemplate => "修改流程模板",
            ProcessMetaEditPage.Process => "选择处理类型",
            _ => string.Empty
        };

        public string PageSubtitle => CurrentPage switch
        {
            ProcessMetaEditPage.CreateBasics => "完成基本信息后，再进入处理类型选择。",
            ProcessMetaEditPage.EditChoice => "每次只进入一个明确的编辑入口，类型再多也容易查找。",
            ProcessMetaEditPage.EditTemplate => "名称和处理类型保持不变。",
            ProcessMetaEditPage.Process => LocalizedText.Get("参考图用于识别图案，实际点位以流程模板为准。"),
            _ => string.Empty
        };

        private ProcessMetaEditPage CurrentPage
        {
            get => _currentPage;
            set
            {
                if (_currentPage == value)
                    return;

                _currentPage = value;
                NotifyPageChanged();
            }
        }
        private ProcessMetaEditPage _currentPage;

        public ProcessMetaEditViewModel(
            IEnumerable<TemplateModel<FlowParam>> templates,
            IEnumerable<IProcess> processes,
            string metaName,
            string flowTemplate,
            IProcess? process,
            bool isEnabled,
            bool showMetaFields,
            bool isEdit,
            ProcessMetaEditTarget editTarget,
            Func<string, bool>? isMetaNameTaken = null)
        {
            IsEditMode = isEdit;
            ShowMetaFields = showMetaFields;
            _editTarget = editTarget;
            _isMetaNameTaken = isMetaNameTaken;
            _allTemplates = templates.ToList();
            _allOptions = ProcessTypeCatalog.CreateOptions(processes);
            Subcategories = _allOptions.Where(option => option.Category == ProcessTypeCatalog.ArvrCategory)
                .Select(option => option.Subcategory).Distinct(StringComparer.Ordinal).ToArray();

            _metaName = metaName;
            _isEnabled = isEnabled;
            SelectedTemplate = _allTemplates.FirstOrDefault(template => string.Equals(template.Key, flowTemplate, StringComparison.OrdinalIgnoreCase))
                ?? (!isEdit && !showMetaFields && string.IsNullOrWhiteSpace(flowTemplate) ? _allTemplates.FirstOrDefault() : null);
            _selectedOption = _allOptions.FirstOrDefault(option => option.FullTypeName == process?.GetType().FullName);
            _selectedProcessDraft = _selectedOption == null
                ? null
                : CreateProcessDraft(process ?? _selectedOption.Process);

            _originalTemplate = _selectedTemplate;
            _originalOption = _selectedOption;
            _originalProcess = process;

            foreach (string category in new[]
                     {
                         ProcessTypeCatalog.ArvrCategory,
                         ProcessTypeCatalog.BlankCategory,
                         ProcessTypeCatalog.AoiCategory,
                         ProcessTypeCatalog.DemuraCategory
                     })
            {
                Categories.Add(category);
            }

            _selectedCategory = _selectedOption?.Category ?? ProcessTypeCatalog.ArvrCategory;
            RefreshVisibleTemplates();
            RefreshSubcategories(_selectedOption?.Subcategory);
            RefreshVisibleProcesses();

            _currentPage = IsEditMode
                ? editTarget switch
                {
                    ProcessMetaEditTarget.Template => ProcessMetaEditPage.EditTemplate,
                    ProcessMetaEditTarget.Process => ProcessMetaEditPage.Process,
                    _ => ProcessMetaEditPage.EditChoice
                }
                : ProcessMetaEditPage.CreateBasics;
        }

        public bool IsMetaNameTaken(string name) => _isMetaNameTaken?.Invoke(name) == true;

        public void GoToProcessPage()
        {
            CurrentPage = ProcessMetaEditPage.Process;
        }

        public void BeginEditTemplate()
        {
            SelectedTemplate = _originalTemplate;
            TemplateSearchText = string.Empty;
            CurrentPage = ProcessMetaEditPage.EditTemplate;
        }

        public void BeginEditProcess()
        {
            RestoreProcessSelection();
            CurrentPage = ProcessMetaEditPage.Process;
        }

        public void GoBack()
        {
            if (!IsEditMode && IsProcessPage)
            {
                CurrentPage = ProcessMetaEditPage.CreateBasics;
                return;
            }

            if (!IsEditMode)
                return;

            if (_editTarget != ProcessMetaEditTarget.Choice)
                return;

            if (IsEditTemplatePage)
            {
                SelectedTemplate = _originalTemplate;
                TemplateSearchText = string.Empty;
            }
            else if (IsProcessPage)
                RestoreProcessSelection();

            CurrentPage = ProcessMetaEditPage.EditChoice;
        }

        private void RestoreProcessSelection()
        {
            _drafts.Clear();
            _searchSelection = null;
            _processSearchText = string.Empty;
            OnPropertyChanged(nameof(ProcessSearchText));
            OnPropertyChanged(nameof(IsSearching));
            _selectedOption = _originalOption;
            _selectedProcessDraft = _originalOption == null
                ? null
                : CreateProcessDraft(_originalProcess ?? _originalOption.Process);
            _selectedCategory = _originalOption?.Category ?? ProcessTypeCatalog.ArvrCategory;
            OnPropertyChanged(nameof(SelectedOption));
            OnPropertyChanged(nameof(SelectedProcess));
            RefreshPreview();
            OnPropertyChanged(nameof(SelectedCategory));
            OnPropertyChanged(nameof(ShowSubcategories));
            RefreshSubcategories(_originalOption?.Subcategory);
            RefreshVisibleProcesses();
        }

        private IProcess CreateProcessDraft(IProcess source)
        {
            IProcess draft = source.CreateInstance();
            // Keep the existing screen name, FOV calibration and limits when adding a cross to this step.
            var seed = source is FieldOfViewCrossProcess && _originalOption != null && _originalProcess is White51Process or FieldOfViewProcess
                ? _drafts.GetValueOrDefault(_originalOption) ?? _originalProcess
                : source;
            object? config = seed.GetProcessConfig();
            if (config != null)
            {
                draft.SetProcessConfig(JsonConvert.SerializeObject(config));
                if (draft is FieldOfViewCrossProcess combined && seed is FieldOfViewProcess fov)
                    combined.Config.Key = fov.Config.GetOutputKey();
            }

            return draft;
        }

        private void RefreshVisibleTemplates()
        {
            VisibleTemplates.Clear();
            string keyword = TemplateSearchText.Trim();
            foreach (TemplateModel<FlowParam> template in _allTemplates.Where(template =>
                         string.IsNullOrEmpty(keyword)
                         || template.Key.Contains(keyword, StringComparison.CurrentCultureIgnoreCase)))
            {
                VisibleTemplates.Add(template);
            }

            OnPropertyChanged(nameof(SelectedTemplate));
        }

        private void RefreshSubcategories(string? preferredSubcategory = null)
        {
            _selectedSubcategory = ShowSubcategories ? preferredSubcategory ?? _selectedSubcategory ?? Subcategories.FirstOrDefault() : null;
            OnPropertyChanged(nameof(SelectedSubcategory));
        }

        private void RefreshVisibleProcesses()
        {
            string query = ProcessSearchText.Trim();
            var selection = SelectedOption;
            VisibleProcesses = _allOptions.Where(option => IsSearching
                ? option.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || option.TypeName.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || option.Capabilities.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || (option.Subcategory == ProcessTypeCatalog.MtfSubcategory && option.Description.Contains(query, StringComparison.OrdinalIgnoreCase))
                : option.Category == SelectedCategory && (!ShowSubcategories || option.Subcategory == SelectedSubcategory)).ToArray();
            OnPropertyChanged(nameof(VisibleProcesses));
            OnPropertyChanged(nameof(ProcessCardColumns));
            SelectedOption = selection != null && VisibleProcesses.Contains(selection) ? selection : null;
            OnPropertyChanged(nameof(SelectedOption));
        }

        private void NotifyPageChanged()
        {
            OnPropertyChanged(nameof(IsCreateBasicsPage));
            OnPropertyChanged(nameof(IsEditChoicePage));
            OnPropertyChanged(nameof(IsEditTemplatePage));
            OnPropertyChanged(nameof(IsProcessPage));
            OnPropertyChanged(nameof(CanGoBack));
            OnPropertyChanged(nameof(ShowPrimaryButton));
            OnPropertyChanged(nameof(PrimaryButtonText));
            OnPropertyChanged(nameof(StepText));
            OnPropertyChanged(nameof(PageTitle));
            OnPropertyChanged(nameof(PageSubtitle));
        }
    }
}
