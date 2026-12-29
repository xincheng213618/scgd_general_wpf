using LocalizedText = global::ProjectARVRPro.DisplayText;
using ColorVision.Common.MVVM;
using ColorVision.Engine.FlowProcessing.Editor;
using ColorVision.Engine.Templates;
using ColorVision.Engine.Templates.Flow;
using ColorVision.UI;
using log4net;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using System.Collections.Specialized;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.IO;
using System.Text;
using Microsoft.Win32;
using ProjectARVRPro.Process.Blank;
using ProjectARVRPro.Process.Calibration;
using ProjectARVRPro.Process.Chessboard;
using ProjectARVRPro.Process.Distortion;
using ProjectARVRPro.Process.Ghost;
using ProjectARVRPro.Process.KeyedResults;
using ProjectARVRPro.Process.KeyedResults.LuminanceChromaticity;
using ProjectARVRPro.Process.MTF;
using ProjectARVRPro.Process.OpticCenter;
using ProjectARVRPro.Recipe;

namespace ProjectARVRPro.Process
{
    public partial class ProcessManager : ViewModelBase
    {
        private static readonly ILog log = LogManager.GetLogger(nameof(ProcessManager));
        private const string LegacyPersistFileName = "ProcessMetas.json";
        private const string LegacyGroupPersistFileName = "ProcessGroups.json";
        internal const string GroupPersistFileName = "ProjectARVRProProcessGroups.json";
        private const string ExportConfigFilter = "ARVR流程配置 (*.arvrprocess.json)|*.arvrprocess.json|JSON文件 (*.json)|*.json|所有文件 (*.*)|*.*";
        private const string LegacyRecipeFilter = "旧版 ARVR Recipe (ARVRRecipe.json)|ARVRRecipe.json|JSON文件 (*.json)|*.json|所有文件 (*.*)|*.*";

        private static string PersistDirectory => ViewResultManager.DirectoryPath;
        private static string LegacyPersistFilePath => Path.Combine(PersistDirectory, LegacyPersistFileName);
        private static string LegacyGroupPersistFilePath => Path.Combine(PersistDirectory, LegacyGroupPersistFileName);
        internal static string GroupPersistFilePath => Path.Combine(PersistDirectory, GroupPersistFileName);
        private static JsonSerializerSettings ExportJsonSerializerSettings => new()
        {
            TypeNameHandling = TypeNameHandling.All,
            Formatting = Formatting.Indented
        };

        private static ProcessManager _instance;
        private static readonly object _locker = new();
        private bool _suppressPersistence;
        private string? _persistedActiveGroupName;
        public static ProcessManager GetInstance() { lock (_locker) { _instance ??= new ProcessManager(); return _instance; } }
        internal static ProcessManager? Current => _instance;
        internal static string? CurrentActiveGroupName => Current?.ActiveGroup?.Name;

        public ObservableCollection<IProcess> Processes { get; } = new ObservableCollection<IProcess>();
        public ObservableCollection<ProcessMeta> ResultParserMetas { get; } = new();

        /// <summary>
        /// 所有流程组
        /// </summary>
        public ObservableCollection<ProcessGroup> ProcessGroups { get; } = new ObservableCollection<ProcessGroup>();

        public RecipeConfig RecipeConfig { get; private set; } = new();

        internal IReadOnlyList<OpticalCalibration> OpticalCalibrations { get; private set; } = [];

        internal OpticalCalibration? ActiveOpticalCalibration => ActiveGroup is { OpticalCalibrationEnabled: true, OpticalCalibrationId: { } id }
            ? OpticalCalibrations.FirstOrDefault(profile => profile.Id == id) : null;

        public string OpticalCalibrationLabel => ActiveOpticalCalibration is { } profile
            ? $"{profile.Name} · v{profile.Version}" : ActiveGroup?.OpticalCalibrationEnabled == true ? LocalizedText.Get("标定缺失")
            : ActiveGroup?.OpticalCalibrationId == null ? "" : LocalizedText.Get("未启用");

        internal string? GetOpticalCalibrationError()
        {
            if (ActiveGroup?.OpticalCalibrationEnabled != true) return null;
            var profile = ActiveOpticalCalibration;
            return profile == null ? "当前流程组引用的光机标定不存在，请重新选择。" : profile.GetError();
        }

        internal bool TrySetOpticalCalibrations(ProcessGroup group, IReadOnlyList<OpticalCalibration> profiles,
            string? selectedId, bool enabled, out string errorMessage)
        {
            if (!ReferenceEquals(ActiveGroup, group))
            {
                errorMessage = LocalizedText.Get("流程组已切换，请重新打开光机标定。");
                return false;
            }

            var candidate = CreateProcessGroupsRoot();
            candidate.OpticalCalibrations = [.. profiles];
            candidate.Groups[ActiveGroupIndex].OpticalCalibrationId = selectedId;
            candidate.Groups[ActiveGroupIndex].OpticalCalibrationEnabled = enabled;
            if (!ValidateOpticalCalibrations(candidate, out errorMessage)) return false;

            var updated = new List<OpticalCalibration>();
            foreach (var draft in profiles)
            {
                var profile = draft.Clone();
                profile.Name = profile.Name.Trim();
                var previous = OpticalCalibrations.FirstOrDefault(p => p.Id == profile.Id);
                profile.Version = previous == null ? 1 : previous.Version + (profile.HasSameValues(previous) ? 0 : 1);
                updated.Add(profile);
            }
            candidate.OpticalCalibrations = updated;
            return TryApplyGroupChange(candidate, () =>
            {
                OpticalCalibrations = updated;
                group.OpticalCalibrationId = selectedId;
                group.OpticalCalibrationEnabled = enabled;
                OnPropertyChanged(nameof(OpticalCalibrationLabel));
            }, out errorMessage);
        }

        /// <summary>
        /// 当前激活的组索引
        /// </summary>
        public int ActiveGroupIndex
        {
            get => _ActiveGroupIndex;
            set
            {
                if (value < 0 || (ProcessGroups.Count > 0 && value >= ProcessGroups.Count))
                    return;
                if (_ActiveGroupIndex != value)
                {
                    // Unhook old group events
                    UnhookProcessMetasEvents();
                    SelectedProcessMeta = null;
                    _ActiveGroupIndex = value;
                    ParserCopyStatus = string.Empty;
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(ActiveGroup));
                    OnPropertyChanged(nameof(OpticalCalibrationLabel));
                    OnPropertyChanged(nameof(ProcessMetas));
                    // Hook new group events
                    HookProcessMetasEvents();
                    ActiveGroupChanged?.Invoke(this, EventArgs.Empty);
                    SavePersistedGroups();
                }
            }
        }
        private int _ActiveGroupIndex;

        /// <summary>
        /// 当前激活组
        /// </summary>
        [JsonIgnore]
        public ProcessGroup? ActiveGroup => (ProcessGroups.Count > 0 && _ActiveGroupIndex >= 0 && _ActiveGroupIndex < ProcessGroups.Count)
            ? ProcessGroups[_ActiveGroupIndex] : null;

        /// <summary>
        /// 当前组的 ProcessMetas（兼容属性，与 ActiveGroup.ProcessMetas 同步）
        /// </summary>
        public ObservableCollection<ProcessMeta> ProcessMetas => ActiveGroup?.ProcessMetas ?? _emptyMetas;
        private static readonly ObservableCollection<ProcessMeta> _emptyMetas = new();

        /// <summary>
        /// 组切换事件
        /// </summary>
        public event EventHandler ActiveGroupChanged;
        public event EventHandler? ActiveProcessMetasChanged;
        public event EventHandler? RecipeConfigImported;

        public ObservableCollection<TemplateModel<FlowParam>> templateModels { get; set; } = TemplateFlow.Params;

        public RelayCommand EditCommand { get; set; }

        public ProcessMeta? SelectedProcessMeta
        {
            get => _SelectedProcessMeta;
            set
            {
                if (_SelectedProcessMeta == value)
                    return;

                _SelectedProcessMeta = value;
                StepDraft = null;
                OnPropertyChanged();
                OnPropertyChanged(nameof(SelectedConfigurationMeta));
                CommandManager.InvalidateRequerySuggested();
            }
        }
        private ProcessMeta? _SelectedProcessMeta;

        public ProcessMeta? SelectedResultParserMeta
        {
            get => _SelectedResultParserMeta;
            set
            {
                if (_SelectedResultParserMeta == value)
                    return;

                _SelectedResultParserMeta = value;
                ParserCopyStatus = string.Empty;
                OnPropertyChanged();
                OnPropertyChanged(nameof(SelectedConfigurationMeta));
                CommandManager.InvalidateRequerySuggested();
            }
        }
        private ProcessMeta? _SelectedResultParserMeta;

        [JsonIgnore]
        public ProcessMeta? SelectedConfigurationMeta => SelectedResultParserMeta ?? SelectedProcessMeta;

        public RelayCommand AddMetaCommand { get; set; }
        public RelayCommand DuplicateMetaCommand { get; set; }
        public RelayCommand RemoveMetaCommand { get; set; }
        public RelayCommand EditStepCommand { get; set; }
        public RelayCommand SaveStepCommand { get; set; }
        public RelayCommand CancelStepCommand { get; set; }
        public RelayCommand EditMetaTemplateCommand { get; set; }
        public RelayCommand OpenFlowTemplateEditorCommand { get; set; }
        public RelayCommand EditMetaProcessCommand { get; set; }
        public RelayCommand MoveUpCommand { get; set; }
        public RelayCommand MoveDownCommand { get; set; }
        public RelayCommand AddResultParserCommand { get; set; }
        public RelayCommand CopyGroupParsersCommand { get; }
        public RelayCommand RemoveResultParserCommand { get; set; }
        public RelayCommand UpdateResultParserCommand { get; set; }

        private string _parserCopyStatus = string.Empty;
        public string ParserCopyStatus
        {
            get => _parserCopyStatus;
            private set => SetProperty(ref _parserCopyStatus, value);
        }

        // Group management commands
        public RelayCommand AddGroupCommand { get; set; }
        public RelayCommand RemoveGroupCommand { get; set; }
        public RelayCommand RenameGroupCommand { get; set; }
        public RelayCommand DuplicateGroupCommand { get; set; }
        public RelayCommand ImportConfigCommand { get; set; }
        public RelayCommand ImportLegacyRecipeCommand { get; set; }
        public RelayCommand ExportConfigCommand { get; set; }

        private ProcessStepDraft? _stepDraft;
        public ProcessStepDraft? StepDraft
        {
            get => _stepDraft;
            private set
            {
                if (_stepDraft == value) return;
                _stepDraft = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsEditingStep));
                CommandManager.InvalidateRequerySuggested();
            }
        }

        public bool IsEditingStep => StepDraft != null;

        public ProcessManager()
        {
            LoadProcesses();
            EditCommand = new RelayCommand(a => Edit());
            AddMetaCommand = new RelayCommand(a => AddMeta(), a => ActiveGroup != null);
            DuplicateMetaCommand = new RelayCommand(a => DuplicateMeta(), a => SelectedProcessMeta != null);
            RemoveMetaCommand = new RelayCommand(a => RemoveMeta(), a => SelectedProcessMeta != null);
            EditStepCommand = new RelayCommand(a => BeginStepEdit((ProcessMeta)a), a => a is ProcessMeta && !IsEditingStep);
            SaveStepCommand = new RelayCommand(a => SaveStepEdit(), a => IsEditingStep);
            CancelStepCommand = new RelayCommand(a => StepDraft = null, a => IsEditingStep);
            EditMetaTemplateCommand = new RelayCommand(
                a => UpdateMeta(a as ProcessMeta, ProcessMetaEditTarget.Template),
                a => a is ProcessMeta);
            OpenFlowTemplateEditorCommand = new RelayCommand(
                a => OpenFlowTemplateEditor(a as ProcessMeta),
                a => a is ProcessMeta);
            EditMetaProcessCommand = new RelayCommand(
                a => UpdateMeta(a as ProcessMeta, ProcessMetaEditTarget.Process),
                a => a is ProcessMeta);
            MoveUpCommand = new RelayCommand(a => MoveUp(), a => CanMoveUp());
            MoveDownCommand = new RelayCommand(a => MoveDown(), a => CanMoveDown());
            AddResultParserCommand = new RelayCommand(a => AddResultParser());
            CopyGroupParsersCommand = new RelayCommand(_ => CopyGroupParsers(), _ => ProcessMetas.Count > 0 && !IsEditingStep);
            RemoveResultParserCommand = new RelayCommand(a => RemoveResultParser(), a => SelectedResultParserMeta != null);
            UpdateResultParserCommand = new RelayCommand(a => UpdateResultParser(), a => SelectedResultParserMeta != null);

            AddGroupCommand = new RelayCommand(a => AddGroup());
            RemoveGroupCommand = new RelayCommand(a => RemoveGroup(), a => ProcessGroups.Count > 1);
            RenameGroupCommand = new RelayCommand(a => RenameGroup(), a => ActiveGroup != null);
            DuplicateGroupCommand = new RelayCommand(a => DuplicateGroup(), a => ActiveGroup != null);
            ImportConfigCommand = new RelayCommand(a => ImportConfig());
            ImportLegacyRecipeCommand = new RelayCommand(a => ImportLegacyRecipe());
            ExportConfigCommand = new RelayCommand(a => ExportConfig(), a => ProcessGroups.Count > 0);

            LoadPersistedGroups();
        }

        #region Group Management

        private void AddGroup()
        {
            new ProcessGroupNameWindow(this, null)
            {
                Owner = Application.Current.GetActiveWindow()
            }.ShowDialog();
        }

        internal string? GetGroupNameError(string? name, ProcessGroup? renamedGroup)
        {
            string normalizedName = name?.Trim() ?? string.Empty;
            if (normalizedName.Length == 0)
                return LocalizedText.Get("名称不能为空");
            if (normalizedName.Any(char.IsControl))
                return LocalizedText.Get("组名不能包含换行或控制字符。");
            if (ProcessGroups.Any(group => !ReferenceEquals(group, renamedGroup)
                && string.Equals(group.Name?.Trim(), normalizedName, StringComparison.OrdinalIgnoreCase)))
                return LocalizedText.Get("组名重复");
            return null;
        }

        internal bool TryAddGroup(string name, out string errorMessage, ProcessGroup? source = null)
        {
            errorMessage = GetGroupNameError(name, null) ?? string.Empty;
            if (errorMessage.Length > 0)
                return false;

            var group = new ProcessGroup { Name = name.Trim() };
            if (source != null)
            {
                if (!ProcessGroups.Contains(source))
                {
                    errorMessage = LocalizedText.Get("流程组已不存在，请关闭后重新选择。");
                    return false;
                }
                group.OpticalCalibrationId = source.OpticalCalibrationId;
                group.OpticalCalibrationEnabled = source.OpticalCalibrationEnabled;
                foreach (var step in source.ProcessMetas)
                    group.ProcessMetas.Add(CloneProcessMeta(step, step.Name));
            }

            var candidate = CreateProcessGroupsRoot(RecipeConfig, ProcessGroups.Append(group), ResultParserMetas, ProcessGroups.Count);
            return TryApplyGroupChange(candidate, () =>
            {
                ProcessGroups.Add(group);
                ActiveGroupIndex = ProcessGroups.Count - 1;
            }, out errorMessage);
        }

        private void RemoveGroup()
        {
            if (ActiveGroup is not { } group) return;
            Window? owner = Application.Current.GetActiveWindow();
            string prompt = LocalizedText.Format($"确定删除流程组“{group.Name}”及其中的 {group.ProcessMetas.Count} 个步骤吗？");
            if (MessageBox.Show(owner, prompt, "ColorVision", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;

            if (!TryRemoveGroup(group, out string error))
                MessageBox.Show(owner, error, "ColorVision", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        internal bool TryRemoveGroup(ProcessGroup group, out string errorMessage)
        {
            if (ProcessGroups.Count <= 1 || !ReferenceEquals(ActiveGroup, group))
            {
                errorMessage = LocalizedText.Get(ProcessGroups.Count <= 1 ? "至少保留一个组" : "流程组已不存在，请关闭后重新选择。");
                return false;
            }

            int index = ActiveGroupIndex;
            var candidate = CreateProcessGroupsRoot();
            candidate.Groups.RemoveAt(index);
            candidate.ActiveGroupIndex = Math.Min(index, candidate.Groups.Count - 1);
            return TryApplyGroupChange(candidate, () =>
            {
                UnhookProcessMetasEvents();
                SelectedProcessMeta = null;
                ProcessGroups.RemoveAt(index);
                _ActiveGroupIndex = candidate.ActiveGroupIndex;
                ParserCopyStatus = string.Empty;
                OnPropertyChanged(nameof(ActiveGroupIndex));
                OnPropertyChanged(nameof(ActiveGroup));
                OnPropertyChanged(nameof(OpticalCalibrationLabel));
                OnPropertyChanged(nameof(ProcessMetas));
                HookProcessMetasEvents();
                ActiveGroupChanged?.Invoke(this, EventArgs.Empty);
            }, out errorMessage);
        }

        private void RenameGroup()
        {
            if (ActiveGroup == null) return;
            new ProcessGroupNameWindow(this, ActiveGroup)
            {
                Owner = Application.Current.GetActiveWindow()
            }.ShowDialog();
        }

        internal bool TryRenameGroup(ProcessGroup group, string name, out string errorMessage)
        {
            int groupIndex = ProcessGroups.IndexOf(group);
            if (groupIndex < 0)
            {
                errorMessage = LocalizedText.Get("流程组已不存在，请关闭后重新选择。");
                return false;
            }
            errorMessage = GetGroupNameError(name, group) ?? string.Empty;
            if (errorMessage.Length > 0)
                return false;

            string normalizedName = name.Trim();
            if (string.Equals(group.Name, normalizedName, StringComparison.Ordinal))
                return true;

            ProcessGroupsRoot candidate = CreateProcessGroupsRoot();
            candidate.Groups[groupIndex].Name = normalizedName;
            if (!SavePersistedGroups(candidate))
            {
                errorMessage = LocalizedText.Get("保存失败，请检查磁盘空间和写入权限后重试。");
                return false;
            }
            group.Name = normalizedName;
            return true;
        }

        private void DuplicateGroup()
        {
            if (ActiveGroup is not { } group) return;
            if (!TryDuplicateGroup(group, out string error))
                MessageBox.Show(Application.Current.GetActiveWindow(), error, "ColorVision", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        internal bool TryDuplicateGroup(ProcessGroup group, out string errorMessage)
        {
            var names = ProcessGroups.Select(g => g.Name.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return TryAddGroup(GetUniqueGroupName(group.Name + "_Copy", names), out errorMessage, group);
        }

        private void ImportLegacyRecipe()
        {
            string legacyDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ColorVision", "Config");
            string legacyFilePath = Path.Combine(legacyDirectory, "ARVRRecipe.json");
            var dialog = new OpenFileDialog
            {
                Title = LocalizedText.Get("导入旧版 Recipe 清单"),
                Filter = LegacyRecipeFilter,
                DefaultExt = "json",
                InitialDirectory = Directory.Exists(legacyDirectory) ? legacyDirectory : string.Empty,
                FileName = File.Exists(legacyFilePath) ? Path.GetFileName(legacyFilePath) : string.Empty
            };

            if (dialog.ShowDialog(Application.Current.GetActiveWindow()) != true)
                return;

            if (!LegacyRecipeImporter.TryReadFile(dialog.FileName, out var importResult, out string errorMessage))
            {
                MessageBox.Show(Application.Current.GetActiveWindow(), LocalizedText.Format($"导入旧版 Recipe 失败:\n{errorMessage}"), "ColorVision", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            string confirmation = $"识别到 {importResult.SourceCount} 项旧版 Recipe，其中 {importResult.SharedConfigs.Count} 项将应用到匹配的流程和解析实例";
            if (importResult.LuminanceConfigs.Count > 0)
                confirmation += $"，{importResult.LuminanceConfigs.Count} 项 RGB/W25 Recipe 将按 Key 应用到当前亮色度流程";
            confirmation += "。\n导入只覆盖对应 Recipe，不会修改流程组结构。是否继续？";

            if (MessageBox.Show(Application.Current.GetActiveWindow(), confirmation, "ColorVision", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;

            LegacyRecipeSnapshot snapshot;
            try
            {
                snapshot = CaptureLegacyRecipeSnapshot();
            }
            catch (Exception ex)
            {
                log.Error("准备导入旧版 Recipe 失败", ex);
                MessageBox.Show(Application.Current.GetActiveWindow(), LocalizedText.Format($"准备导入旧版 Recipe 失败:\n{ex.Message}"), "ColorVision", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            (int updatedProcessRecipes, int updatedLuminanceProcesses, List<string> unmatchedLuminanceKeys) importSummary;
            try
            {
                _suppressPersistence = true;
                try
                {
                    importSummary = ApplyLegacyRecipe(importResult);
                }
                finally
                {
                    _suppressPersistence = false;
                }

                if (!SavePersistedGroups())
                    throw new IOException($"保存 {GroupPersistFileName} 失败。");
            }
            catch (Exception ex)
            {
                log.Error("应用旧版 Recipe 失败", ex);
                string rollbackMessage;
                try
                {
                    RestoreLegacyRecipeSnapshot(snapshot);
                    rollbackMessage = "\n已恢复导入前的配置。";
                }
                catch (Exception rollbackException)
                {
                    log.Error("恢复旧版 Recipe 导入前配置失败", rollbackException);
                    rollbackMessage = $"\n恢复导入前配置也失败，请勿关闭程序并立即导出当前配置：{rollbackException.Message}";
                }

                MessageBox.Show(Application.Current.GetActiveWindow(), LocalizedText.Format($"应用旧版 Recipe 失败:\n{ex.Message}{rollbackMessage}"), "ColorVision", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            OnPropertyChanged(nameof(RecipeConfig));
            RecipeConfigImported?.Invoke(this, EventArgs.Empty);

            string message = $"旧版 Recipe 已导入：更新 {importSummary.updatedProcessRecipes} 个流程/解析 Recipe";
            if (importResult.LuminanceConfigs.Count > 0)
                message += $"、{importSummary.updatedLuminanceProcesses} 个亮色度流程项";
            message += "。";

            if (importSummary.unmatchedLuminanceKeys.Count > 0)
                message += $"\n未找到以下亮色度 Key，对应旧配置未应用：{string.Join(", ", importSummary.unmatchedLuminanceKeys)}。";

            if (importResult.UnsupportedTypeNames.Count > 0)
            {
                string unsupportedTypes = string.Join(", ", importResult.UnsupportedTypeNames
                    .Select(typeName => typeName.Split('.').Last())
                    .Distinct(StringComparer.Ordinal));
                message += $"\n当前版本不支持以下旧类型，已跳过：{unsupportedTypes}。";
            }

            MessageBox.Show(Application.Current.GetActiveWindow(), message, "ColorVision", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private sealed record LegacyRecipeSnapshot(
            Dictionary<Type, IRecipeConfig>? SharedConfigs,
            Dictionary<ProcessMeta, string> ProcessConfigs);

        private LegacyRecipeSnapshot CaptureLegacyRecipeSnapshot()
        {
            Dictionary<Type, IRecipeConfig>? sharedConfigs = RecipeConfig.Configs == null
                ? null
                : new Dictionary<Type, IRecipeConfig>(RecipeConfig.Configs);
            Dictionary<ProcessMeta, string> processConfigs = ProcessGroups
                .SelectMany(group => group.ProcessMetas)
                .Concat(ResultParserMetas)
                .Distinct()
                .ToDictionary(meta => meta, GetProcessConfigJson);
            return new LegacyRecipeSnapshot(sharedConfigs, processConfigs);
        }

        private void RestoreLegacyRecipeSnapshot(LegacyRecipeSnapshot snapshot)
        {
            RecipeConfig.Configs = snapshot.SharedConfigs == null
                ? null!
                : new Dictionary<Type, IRecipeConfig>(snapshot.SharedConfigs);

            UnhookProcessMetasEvents();
            UnhookResultParserEvents();
            try
            {
                foreach ((ProcessMeta meta, string configJson) in snapshot.ProcessConfigs)
                {
                    if (meta.Process != null && !string.IsNullOrWhiteSpace(configJson))
                        meta.Process.SetProcessConfig(configJson);
                    meta.ConfigJson = configJson;
                }
            }
            finally
            {
                HookProcessMetasEvents();
                HookResultParserEvents();
            }

            OnPropertyChanged(nameof(RecipeConfig));
            RecipeConfigImported?.Invoke(this, EventArgs.Empty);
        }

        internal (int UpdatedProcessRecipes, int UpdatedLuminanceProcesses, List<string> UnmatchedLuminanceKeys) ApplyLegacyRecipe(LegacyRecipeImportResult importResult)
        {
            RecipeConfig.Configs ??= new Dictionary<Type, IRecipeConfig>();
            foreach (var (type, config) in importResult.SharedConfigs)
                RecipeConfig.Configs[type] = config;

            int updatedProcessRecipes = 0;
            int updatedLuminanceProcesses = 0;
            var appliedLuminanceKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            UnhookProcessMetasEvents();
            UnhookResultParserEvents();
            try
            {
                IEnumerable<ProcessMeta> metas = ProcessGroups
                    .SelectMany(group => group.ProcessMetas)
                    .Concat(ResultParserMetas)
                    .Distinct();

                foreach (ProcessMeta meta in metas)
                {
                    if (ApplyImportedRecipe(meta, importResult.SharedConfigs))
                        updatedProcessRecipes++;

                    if (meta.Process is not LuminanceChromaticityProcess process)
                        continue;

                    string outputKey = process.Config.GetOutputKey();
                    if (!importResult.LuminanceConfigs.TryGetValue(outputKey, out var importedConfig))
                        continue;

                    process.Config.RecipeConfig = LegacyRecipeImporter.CloneLuminanceConfig(importedConfig);
                    meta.ConfigJson = JsonConvert.SerializeObject(process.Config);
                    appliedLuminanceKeys.Add(outputKey);
                    updatedLuminanceProcesses++;
                }
            }
            finally
            {
                HookProcessMetasEvents();
                HookResultParserEvents();
            }

            List<string> unmatchedLuminanceKeys = importResult.LuminanceConfigs.Keys
                .Where(key => !appliedLuminanceKeys.Contains(key))
                .OrderBy(key => key, StringComparer.OrdinalIgnoreCase)
                .ToList();
            return (updatedProcessRecipes, updatedLuminanceProcesses, unmatchedLuminanceKeys);
        }

        internal static bool ApplyImportedRecipe(ProcessMeta meta, IReadOnlyDictionary<Type, IRecipeConfig> importedConfigs)
        {
            IRecipeConfig? targetRecipe = meta.Process?.GetRecipeConfig();
            if (targetRecipe == null || !importedConfigs.TryGetValue(targetRecipe.GetType(), out IRecipeConfig? importedRecipe))
                return false;

            JsonConvert.PopulateObject(
                JsonConvert.SerializeObject(importedRecipe),
                targetRecipe,
                new JsonSerializerSettings
                {
                    ObjectCreationHandling = ObjectCreationHandling.Replace,
                    NullValueHandling = NullValueHandling.Ignore
                });
            meta.ConfigJson = GetProcessConfigJson(meta);
            return true;
        }

        private void ExportConfig()
        {
            try
            {
                var dialog = new SaveFileDialog
                {
                    Title = LocalizedText.Get("导出流程配置"),
                    Filter = ExportConfigFilter,
                    DefaultExt = "arvrprocess.json",
                    FileName = $"ARVRProcessConfig_{DateTime.Now:yyyyMMdd_HHmmss}.arvrprocess.json"
                };

                if (dialog.ShowDialog(Application.Current.GetActiveWindow()) != true)
                    return;

                var exportRoot = new ProcessManagerConfigPersist
                {
                    Version = 3,
                    ExportedAt = DateTime.Now,
                    ProcessGroups = CreateProcessGroupsRoot()
                };

                string json = JsonConvert.SerializeObject(exportRoot, ExportJsonSerializerSettings);
                File.WriteAllText(dialog.FileName, json);
                MessageBox.Show(Application.Current.GetActiveWindow(), LocalizedText.Format($"流程配置已导出到:\n{dialog.FileName}"), "ColorVision", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                log.Error("导出流程配置失败", ex);
                MessageBox.Show(Application.Current.GetActiveWindow(), LocalizedText.Format($"导出流程配置失败:\n{ex.Message}"), "ColorVision", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void ImportConfig()
        {
            var dialog = new OpenFileDialog
            {
                Title = LocalizedText.Get("导入流程配置"),
                Filter = ExportConfigFilter,
                DefaultExt = "arvrprocess.json"
            };

            if (dialog.ShowDialog(Application.Current.GetActiveWindow()) != true)
                return;

            if (!TryReadConfigFile(dialog.FileName, out var importedGroups, out var importedRecipe, out var warningMessage, out var errorMessage))
            {
                MessageBox.Show(Application.Current.GetActiveWindow(), LocalizedText.Format($"导入流程配置失败:\n{errorMessage}"), "ColorVision", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            int groupCount = importedGroups.Groups?.Count ?? 0;
            int parserCount = importedGroups.ResultParsers?.Count ?? 0;
            if (MessageBox.Show(Application.Current.GetActiveWindow(), LocalizedText.Format($"导入后将替换当前流程组和解析映射，共 {groupCount} 个组、{parserCount} 条解析映射。是否继续？"), "ColorVision", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;

            try
            {
                ApplyImportedGroups(importedGroups, importedRecipe);

                string message = $"流程配置已导入，共 {ProcessGroups.Count} 个组、{ResultParserMetas.Count} 条解析映射。";
                if (!string.IsNullOrWhiteSpace(warningMessage))
                    message += $"\n{warningMessage}";
                MessageBox.Show(Application.Current.GetActiveWindow(), message, "ColorVision", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                log.Error("应用导入流程配置失败", ex);
                MessageBox.Show(Application.Current.GetActiveWindow(), LocalizedText.Format($"应用导入流程配置失败:\n{ex.Message}"), "ColorVision", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        #endregion

        #region ProcessMeta Events

        private void HookProcessMetasEvents()
        {
            var metas = ActiveGroup?.ProcessMetas;
            if (metas == null) return;
            metas.CollectionChanged += ProcessMetas_CollectionChanged;
            foreach (var meta in metas)
            {
                meta.PropertyChanged += Meta_PropertyChanged;
            }
        }

        private void UnhookProcessMetasEvents()
        {
            var metas = ActiveGroup?.ProcessMetas;
            if (metas == null) return;
            metas.CollectionChanged -= ProcessMetas_CollectionChanged;
            foreach (var meta in metas)
            {
                meta.PropertyChanged -= Meta_PropertyChanged;
            }
        }

        private void HookResultParserEvents()
        {
            ResultParserMetas.CollectionChanged += ResultParserMetas_CollectionChanged;
            foreach (var meta in ResultParserMetas)
            {
                meta.PropertyChanged += Meta_PropertyChanged;
            }
        }

        private void UnhookResultParserEvents()
        {
            ResultParserMetas.CollectionChanged -= ResultParserMetas_CollectionChanged;
            foreach (var meta in ResultParserMetas)
            {
                meta.PropertyChanged -= Meta_PropertyChanged;
            }
        }

        #endregion

        private void LoadProcesses()
        {
            foreach (Type type in AssemblyHandler.GetInstance().GetImplementationTypes(typeof(IProcess)))
            {
                if (ProcessTypeCatalog.IsHistoryOnly(type))
                    continue;

                try
                {
                    if (Activator.CreateInstance(type) is IProcess process)
                    {
                        Processes.Add(process);
                    }
                }
                catch (Exception ex)
                {
                    log.Error(ex);
                }
            }
        }

        private void ProcessMetas_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            ProcessMetaCollectionChanged(e);
            ActiveProcessMetasChanged?.Invoke(this, EventArgs.Empty);
        }

        private void ResultParserMetas_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            ParserCopyStatus = string.Empty;
            ProcessMetaCollectionChanged(e);
        }

        private void ProcessMetaCollectionChanged(NotifyCollectionChangedEventArgs e)
        {
            if (e.Action != NotifyCollectionChangedAction.Move && e.NewItems != null)
            {
                foreach (ProcessMeta meta in e.NewItems)
                {
                    meta.PropertyChanged += Meta_PropertyChanged;
                }
            }
            if (e.Action != NotifyCollectionChangedAction.Move && e.OldItems != null)
            {
                foreach (ProcessMeta meta in e.OldItems)
                {
                    meta.PropertyChanged -= Meta_PropertyChanged;
                }
            }
            SavePersistedGroups();
        }

        private void Meta_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName is nameof(ProcessMeta.IsFlowTemplateMissing) or nameof(ProcessMeta.FlowTemplateError))
                return;

            SavePersistedGroups();

            if (sender is ProcessMeta meta
                && ProcessMetas.Contains(meta)
                && (string.IsNullOrEmpty(e.PropertyName)
                    || e.PropertyName == nameof(ProcessMeta.IsEnabled)
                    || e.PropertyName == nameof(ProcessMeta.Name)))
            {
                ActiveProcessMetasChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public void Edit() => ShowEditor(null);

        internal void EditConfiguration(ProcessMeta meta) => ShowEditor(meta);

        private void ShowEditor(ProcessMeta? selectedMeta)
        {
            ProcessManagerWindow processManagerWindow = new ProcessManagerWindow() { Owner = Application.Current.GetActiveWindow(), WindowStartupLocation = WindowStartupLocation.CenterOwner };
            processManagerWindow.DataContext = this;
            if (selectedMeta != null)
                processManagerWindow.Loaded += (_, _) => processManagerWindow.SelectProcessMeta(selectedMeta);
            processManagerWindow.ShowDialog();
        }

        internal IEnumerable<CustomMTFConfig> OtherMtfScreens(ProcessMeta? selected = null)
        {
            if (selected != null && !ProcessMetas.Contains(selected)) yield break;
            foreach (var step in ProcessMetas)
                if (step.IsEnabled && step != selected && step.Process is CustomMTFProcess mtf)
                    yield return mtf.Config;
        }

        private void AddMeta()
        {
            if (ActiveGroup == null) return;

            var dialog = new ProcessMetaEditWindow(
                templateModels,
                Processes,
                "新增流程项",
                isMetaNameTaken: name => HasDuplicateMetaName(name))
            {
                OtherMtfScreens = OtherMtfScreens(),
                Owner = Application.Current.GetActiveWindow(),
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };

            if (dialog.ShowDialog() != true) return;

            if (dialog.SelectedTemplate == null) return;

            if (HasDuplicateMetaName(dialog.MetaName))
            {
                MessageBox.Show(Application.Current.GetActiveWindow(), LocalizedText.Get("名称重复"), "ColorVision");
                return;
            }

            IProcess configuredProcess = CreateConfiguredProcess(dialog.SelectedProcess, out string configJson);
            var newMeta = new ProcessMeta
            {
                Name = dialog.MetaName,
                FlowTemplate = dialog.SelectedTemplate.Key,
                Process = configuredProcess,
                ConfigJson = configJson,
                IsEnabled = dialog.IsMetaEnabled
            };

            ProcessMetas.Add(newMeta);
            SelectedProcessMeta = newMeta;
        }

        private void DuplicateMeta()
        {
            ProcessMeta? source = SelectedProcessMeta;
            if (source == null)
                return;

            string copyName = GetUniqueMetaCopyName(ProcessMetas, source.Name);
            ProcessMeta copy = CloneProcessMeta(source, copyName);
            int sourceIndex = ProcessMetas.IndexOf(source);
            ProcessMetas.Insert(sourceIndex + 1, copy);
            SelectedProcessMeta = copy;
        }

        public ProcessMeta? FindProcessMetaBySocketCode(string socketCode) => ActiveGroup?.ProcessMetas
            .FirstOrDefault(meta => string.Equals(meta.SocketCode, socketCode, StringComparison.OrdinalIgnoreCase));

        private static ProcessMeta CloneProcessMeta(ProcessMeta source, string name)
        {
            string configJson = GetProcessConfigJson(source);
            IProcess? process = source.Process?.CreateInstance();
            if (process != null && !string.IsNullOrEmpty(configJson))
                process.SetProcessConfig(configJson);

            return new ProcessMeta
            {
                Name = name,
                FlowTemplate = source.FlowTemplate,
                SocketCode = source.SocketCode,
                Process = process,
                UnresolvedProcessTypeFullName = process == null ? source.ProcessTypeFullName : null,
                IsEnabled = source.IsEnabled,
                ConfigJson = configJson,
                PictureSwitchConfig = source.PictureSwitchConfig.Clone(),
                FlowCameraParameterOverrideConfig = source.FlowCameraParameterOverrideConfig.Clone()
            };
        }

        internal static string GetUniqueMetaCopyName(IEnumerable<ProcessMeta> processMetas, string sourceName)
        {
            string normalizedSourceName = string.IsNullOrWhiteSpace(sourceName) ? "Process" : sourceName.Trim();
            string baseName = $"{normalizedSourceName}_Copy";
            string name = baseName;
            int counter = 1;

            while (processMetas.Any(meta => meta.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                name = $"{baseName}_{counter++}";

            return name;
        }

        private void RemoveMeta()
        {
            if (SelectedProcessMeta is not { } step || ActiveGroup is not { } group) return;

            Window? owner = Application.Current.GetActiveWindow();
            string prompt = LocalizedText.Format($"确定从流程组“{group.Name}”中删除步骤“{step.Name}”吗？");
            if (MessageBox.Show(owner, prompt, "ColorVision", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;

            if (!TryRemoveStep(step, out string error))
                MessageBox.Show(owner, error, "ColorVision", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        internal bool TryRemoveStep(ProcessMeta step, out string errorMessage)
        {
            var steps = ProcessMetas;
            int index = steps.IndexOf(step);
            if (index < 0)
            {
                errorMessage = LocalizedText.Get("请选择一个处理项");
                return false;
            }

            var candidate = CreateProcessGroupsRoot();
            candidate.Groups[candidate.ActiveGroupIndex].Metas.RemoveAt(index);
            return TryApplyGroupChange(candidate, () =>
            {
                steps.RemoveAt(index);
                SelectedProcessMeta = steps.Count == 0 ? null : steps[Math.Min(index, steps.Count - 1)];
            }, out errorMessage);
        }

        private bool HasDuplicateMetaName(string name, ProcessMeta? ignoredMeta = null)
        {
            return ProcessMetas.Any(m => !ReferenceEquals(m, ignoredMeta) && string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
        }

        private void BeginStepEdit(ProcessMeta step)
        {
            if (!ProcessMetas.Contains(step)) return;
            SelectedProcessMeta = step;
            StepDraft = new ProcessStepDraft(step, this);
        }

        private void SaveStepEdit()
        {
            if (StepDraft is not { } draft || !ReferenceEquals(SelectedProcessMeta, draft.Step))
                return;

            ProcessMeta step = draft.Step;
            int index = ProcessMetas.IndexOf(step);
            if (index < 0) return;

            string name = draft.Name.Trim();
            if (name.Length == 0 || HasDuplicateMetaName(name, step))
            {
                draft.Error = LocalizedText.Get(name.Length == 0 ? "名称不能为空" : "名称重复");
                return;
            }

            if (!draft.HasChanges)
            {
                StepDraft = null;
                return;
            }

            // 与拖动排序一样，先写入完整候选配置。写入失败时保留原步骤和编辑内容。
            ProcessGroupsRoot candidate = CreateProcessGroupsRoot();
            ProcessMetaPersist edited = candidate.Groups[candidate.ActiveGroupIndex].Metas[index];
            edited.Name = name;
            edited.SocketCode = draft.SocketCode;
            if (draft.ChangesTemplate)
            {
                edited.FlowTemplate = draft.Template!.Key;
                edited.FlowCameraParameterOverrideConfig = new FlowCameraParameterOverrideConfig();
            }

            IProcess? process = null;
            if (draft.ChangesProcess)
            {
                process = CreateConfiguredProcess(draft.ProcessType!.Process, out string configJson);
                edited.ProcessTypeFullName = process.GetType().FullName!;
                edited.ConfigJson = configJson;
            }

            if (!TryApplyGroupChange(candidate, () =>
            {
                if (draft.ChangesTemplate)
                {
                    step.FlowCameraParameterOverrideConfig = edited.FlowCameraParameterOverrideConfig;
                    step.FlowTemplate = edited.FlowTemplate;
                }
                if (process != null)
                {
                    step.ConfigJson = edited.ConfigJson;
                    step.Process = process;
                }
                if (step.SocketCode != edited.SocketCode) step.SocketCode = edited.SocketCode;
                if (step.Name != name) step.Name = name;
                StepDraft = null;
            }, out string error))
            {
                draft.Error = error;
            }
        }

        private void UpdateMeta(ProcessMeta? meta, ProcessMetaEditTarget editTarget)
        {
            if (meta == null)
                return;

            SelectedProcessMeta = meta;
            StepDraft = null;

            var dialog = new ProcessMetaEditWindow(
                templateModels,
                Processes,
                editTarget switch
                {
                    ProcessMetaEditTarget.Template => $"修改流程模板 - {meta.Name}",
                    ProcessMetaEditTarget.Process => $"修改处理类型 - {meta.Name}",
                    _ => $"编辑流程项 - {meta.Name}"
                },
                meta.Name,
                meta.FlowTemplate,
                meta.Process,
                meta.IsEnabled,
                isEdit: true,
                editTarget: editTarget)
            {
                OtherMtfScreens = OtherMtfScreens(meta),
                Owner = Application.Current.GetActiveWindow(),
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };

            if (dialog.ShowDialog() != true) return;

            if (dialog.SelectedTemplate == null && editTarget != ProcessMetaEditTarget.Process) return;

            if (HasDuplicateMetaName(dialog.MetaName, meta))
            {
                MessageBox.Show(Application.Current.GetActiveWindow(), LocalizedText.Get("名称重复"), "ColorVision");
                return;
            }

            string flowTemplate = editTarget == ProcessMetaEditTarget.Process ? meta.FlowTemplate : dialog.SelectedTemplate!.Key;
            string configJson = string.Empty;
            IProcess? newProcessInstance = dialog.IsEditingProcessType
                ? CreateConfiguredProcess(dialog.SelectedProcess, out configJson) : null;
            if (!string.Equals(meta.FlowTemplate, flowTemplate, StringComparison.OrdinalIgnoreCase))
                meta.FlowCameraParameterOverrideConfig = new FlowCameraParameterOverrideConfig();

            meta.Name = dialog.MetaName;
            meta.FlowTemplate = flowTemplate;
            meta.IsEnabled = dialog.IsMetaEnabled;
            if (newProcessInstance != null)
            {
                meta.ConfigJson = configJson;
                meta.Process = newProcessInstance;
            }
        }

        private void OpenFlowTemplateEditor(ProcessMeta? meta)
        {
            if (meta == null)
                return;

            TemplateModel<FlowParam>? template = templateModels.FirstOrDefault(item =>
                string.Equals(item.Key, meta.FlowTemplate, StringComparison.OrdinalIgnoreCase));
            if (template == null)
            {
                MessageBox.Show(
                    Application.Current.GetActiveWindow(),
                    meta.FlowTemplateError,
                    "ColorVision",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            new FlowEngineToolWindow(template.Value)
            {
                Owner = Application.Current.GetActiveWindow(),
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            }.Show();
        }

        private void AddResultParser()
        {
            var dialog = new ProcessMetaEditWindow(
                templateModels,
                Processes,
                "新增解析映射",
                showMetaFields: false)
            {
                Owner = Application.Current.GetActiveWindow(),
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };

            if (dialog.ShowDialog() != true || dialog.SelectedTemplate == null)
                return;

            if (dialog.SelectedProcess == null)
                return;

            if (HasDuplicateResultParser(dialog.SelectedTemplate.Key))
            {
                MessageBox.Show(Application.Current.GetActiveWindow(), LocalizedText.Get("该流程模板已经配置了解析映射"), "ColorVision");
                return;
            }

            IProcess configuredProcess = CreateConfiguredProcess(dialog.SelectedProcess, out string configJson);
            var meta = new ProcessMeta
            {
                Name = dialog.SelectedTemplate.Key,
                FlowTemplate = dialog.SelectedTemplate.Key,
                Process = configuredProcess,
                ConfigJson = configJson
            };
            ResultParserMetas.Add(meta);
            SelectedResultParserMeta = meta;
        }

        private void CopyGroupParsers()
        {
            if (ActiveGroup is not { } group || IsEditingStep)
                return;

            var additions = CreateMissingResultParsers(group.ProcessMetas, ResultParserMetas).ToList();
            if (additions.Count == 0)
            {
                ParserCopyStatus = LocalizedText.Get("没有可新增的映射。已有映射会保留，空流程和不可用的处理类型会跳过。");
                return;
            }

            var candidate = CreateProcessGroupsRoot(RecipeConfig, ProcessGroups, ResultParserMetas.Concat(additions), ActiveGroupIndex);
            if (!TryApplyGroupChange(candidate, () =>
            {
                foreach (var mapping in additions)
                    ResultParserMetas.Add(mapping);
                SelectedResultParserMeta = additions[0];
            }, out string error, $"从当前组新增 {additions.Count} 条解析映射"))
            {
                ParserCopyStatus = error;
                return;
            }

            int skipped = group.ProcessMetas.Count - additions.Count;
            ParserCopyStatus = skipped == 0
                ? LocalizedText.Format($"已新增 {additions.Count} 条映射。")
                : LocalizedText.Format($"已新增 {additions.Count} 条映射，跳过 {skipped} 个重复或无可用解析的步骤。");
        }

        private void RemoveResultParser()
        {
            if (SelectedResultParserMeta is not { } selected) return;
            int index = ResultParserMetas.IndexOf(selected);
            if (index < 0) return;
            ResultParserMetas.RemoveAt(index);
            SelectedResultParserMeta = ResultParserMetas.Count == 0 ? null : ResultParserMetas[Math.Min(index, ResultParserMetas.Count - 1)];
        }

        private void UpdateResultParser()
        {
            if (SelectedResultParserMeta == null)
                return;

            var selectedMeta = SelectedResultParserMeta;
            var dialog = new ProcessMetaEditWindow(
                templateModels,
                Processes,
                $"编辑解析映射 - {selectedMeta.FlowTemplate}",
                flowTemplate: selectedMeta.FlowTemplate,
                process: selectedMeta.Process,
                showMetaFields: false,
                isEdit: true)
            {
                Owner = Application.Current.GetActiveWindow(),
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };

            if (dialog.ShowDialog() != true || dialog.SelectedTemplate == null)
                return;

            if (HasDuplicateResultParser(dialog.SelectedTemplate.Key, selectedMeta))
            {
                MessageBox.Show(Application.Current.GetActiveWindow(), LocalizedText.Get("该流程模板已经配置了解析映射"), "ColorVision");
                return;
            }

            string configJson = string.Empty;
            IProcess? newProcessInstance = dialog.IsEditingProcessType
                ? CreateConfiguredProcess(dialog.SelectedProcess, out configJson) : null;

            selectedMeta.Name = dialog.SelectedTemplate.Key;
            selectedMeta.FlowTemplate = dialog.SelectedTemplate.Key;
            if (newProcessInstance != null)
            {
                selectedMeta.ConfigJson = configJson;
                selectedMeta.Process = newProcessInstance;
            }
        }

        private bool HasDuplicateResultParser(string flowTemplate, ProcessMeta? ignoredMeta = null)
        {
            return ResultParserMetas.Any(meta =>
                !ReferenceEquals(meta, ignoredMeta)
                && string.Equals(meta.FlowTemplate, flowTemplate, StringComparison.OrdinalIgnoreCase));
        }

        public ProcessMeta? FindProcessMetaForTemplate(string flowTemplate)
        {
            return ProcessMetas.Concat(ResultParserMetas).FirstOrDefault(meta =>
                meta.HasConfiguredProcess && string.Equals(meta.FlowTemplate, flowTemplate, StringComparison.OrdinalIgnoreCase));
        }

        public ProcessMeta? FindUniqueProcessMetaForTemplate(string flowTemplate)
        {
            ProcessMeta[] matches = ProcessMetas
                .Where(meta => meta.Process != null
                    && string.Equals(meta.FlowTemplate, flowTemplate, StringComparison.OrdinalIgnoreCase))
                .Take(2)
                .ToArray();
            return matches.Length == 1 ? matches[0] : null;
        }

        public IEnumerable<ProcessMeta> GetResultProcessMappings()
        {
            return ProcessMetas.Concat(ResultParserMetas);
        }

        public IProcess CreateBlankProcess()
        {
            IProcess? template = Processes.FirstOrDefault(process => process is BlankProcess);
            return template?.CreateInstance() ?? new BlankProcess();
        }

        private IProcess CreateProcessInstanceOrBlank(IProcess? process)
        {
            return process?.CreateInstance() ?? CreateBlankProcess();
        }

        private IProcess CreateConfiguredProcess(IProcess? source, out string configJson)
        {
            IProcess process = CreateProcessInstanceOrBlank(source);
            object? config = source?.GetProcessConfig();
            configJson = config == null ? string.Empty : JsonConvert.SerializeObject(config);
            if (!string.IsNullOrEmpty(configJson))
            {
                process.SetProcessConfig(configJson);
            }

            return process;
        }

        private bool CanMoveUp()
        {
            var selectedMeta = SelectedProcessMeta;
            return selectedMeta != null && ProcessMetas.IndexOf(selectedMeta) > 0;
        }

        private void MoveUp()
        {
            if (!CanMoveUp()) return;
            var selectedMeta = SelectedProcessMeta;
            if (selectedMeta == null) return;
            int index = ProcessMetas.IndexOf(selectedMeta);
            ConfirmAndMoveMetaToIndex(selectedMeta, index - 1);
        }

        private bool CanMoveDown()
        {
            var selectedMeta = SelectedProcessMeta;
            return selectedMeta != null && ProcessMetas.IndexOf(selectedMeta) < ProcessMetas.Count - 1;
        }

        private void MoveDown()
        {
            if (!CanMoveDown()) return;
            var selectedMeta = SelectedProcessMeta;
            if (selectedMeta == null) return;
            int index = ProcessMetas.IndexOf(selectedMeta);
            ConfirmAndMoveMetaToIndex(selectedMeta, index + 1);
        }

        internal bool ConfirmAndMoveMetaToIndex(ProcessMeta meta, int destinationIndex)
        {
            Window? owner = Application.Current.GetActiveWindow();
            bool moved = MoveMetaToIndex(meta, destinationIndex,
                message => MessageBox.Show(owner, message, "ColorVision", MessageBoxButton.YesNo,
                    MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes,
                out string? errorMessage);
            if (errorMessage != null)
                MessageBox.Show(owner, errorMessage, "ColorVision", MessageBoxButton.OK, MessageBoxImage.Error);
            return moved;
        }

        internal bool MoveMetaToIndex(ProcessMeta meta, int destinationIndex, Func<string, bool> confirm, out string? errorMessage)
        {
            errorMessage = null;
            ProcessGroup? group = ActiveGroup;
            if (group == null)
                return false;

            var metas = group.ProcessMetas;
            int sourceIndex = metas.IndexOf(meta);
            if (sourceIndex < 0)
                return false;

            destinationIndex = Math.Clamp(destinationIndex, 0, metas.Count - 1);
            if (sourceIndex == destinationIndex)
                return false;

            ProcessMeta target = metas[destinationIndex];
            string message = LocalizedText.Format($"将流程组“{group.Name}”中的“{meta.Name}”从第 {sourceIndex + 1} 项移到第 {destinationIndex + 1} 项。是否保存新顺序？");
            if (!confirm(message) || !ReferenceEquals(ActiveGroup, group)
                || metas.IndexOf(meta) != sourceIndex || metas.IndexOf(target) != destinationIndex)
                return false;

            ProcessGroupsRoot candidate = CreateProcessGroupsRoot();
            List<ProcessMetaPersist> persistedMetas = candidate.Groups[candidate.ActiveGroupIndex].Metas;
            ProcessMetaPersist movedMeta = persistedMetas[sourceIndex];
            persistedMetas.RemoveAt(sourceIndex);
            persistedMetas.Insert(destinationIndex, movedMeta);
            string change = $"流程项 {JsonConvert.ToString(movedMeta.Name)} 从第 {sourceIndex + 1} 项移到第 {destinationIndex + 1} 项";
            if (!TryApplyGroupChange(candidate, () => metas.Move(sourceIndex, destinationIndex), out string saveError, change))
            {
                errorMessage = saveError;
                return false;
            }
            SelectedProcessMeta = meta;
            CommandManager.InvalidateRequerySuggested();
            return true;
        }

        #region Persistence

        private void LoadPersistedGroups()
        {
            bool saveAfterLoad = false;
            try
            {
                if (!Directory.Exists(PersistDirectory)) Directory.CreateDirectory(PersistDirectory);

                if (File.Exists(GroupPersistFilePath))
                {
                    saveAfterLoad = LoadFromGroupsFile(GroupPersistFilePath);
                }
                else if (File.Exists(LegacyGroupPersistFilePath) && IsArvrProGroupsFile(LegacyGroupPersistFilePath, Processes))
                {
                    log.Info($"检测到 ARVRPro 旧共享流程配置，迁移到 {GroupPersistFileName}");
                    LoadFromGroupsFile(LegacyGroupPersistFilePath);
                    saveAfterLoad = true;
                }
                else if (File.Exists(LegacyPersistFilePath) && IsArvrProLegacyMetasFile(LegacyPersistFilePath, Processes))
                {
                    MigrateFromOldFormat(LegacyPersistFilePath);
                    saveAfterLoad = true;
                }
                else if (File.Exists(LegacyGroupPersistFilePath) || File.Exists(LegacyPersistFilePath))
                {
                    log.Warn($"检测到无法确认属于 ARVRPro 的旧共享流程配置，已保留原文件并跳过迁移。新配置将保存到 {GroupPersistFileName}");
                }
            }
            catch (Exception ex)
            {
                log.Error($"加载{GroupPersistFileName}失败", ex);
                ProcessGroups.Clear();
                OpticalCalibrations = [];
                RecipeConfig = new RecipeConfig();
            }

            if (ProcessGroups.Count == 0)
            {
                ProcessGroups.Add(new ProcessGroup { Name = "Default" });
                _ActiveGroupIndex = 0;
            }

            OnPropertyChanged(nameof(ActiveGroupIndex));
            OnPropertyChanged(nameof(ActiveGroup));
            OnPropertyChanged(nameof(ProcessMetas));
            HookProcessMetasEvents();
            HookResultParserEvents();

            _persistedActiveGroupName = ActiveGroup?.Name;
            if (saveAfterLoad)
                SavePersistedGroups();
        }

        private bool LoadFromGroupsFile(string filePath)
        {
            string json = File.ReadAllText(filePath);
            var root = JsonConvert.DeserializeObject<ProcessGroupsRoot>(json, ExportJsonSerializerSettings);
            if (root == null || root.Groups == null || root.Groups.Count == 0)
            {
                ProcessGroups.Add(new ProcessGroup { Name = "Default" });
                _ActiveGroupIndex = 0;
                return false;
            }

            RecipeConfig = root.RecipeConfig ?? new RecipeConfig();
            OpticalCalibrations = root.OpticalCalibrations ?? [];
            bool upgraded = false;

            foreach (var gp in root.Groups)
            {
                var group = new ProcessGroup { Name = gp.Name, OpticalCalibrationId = gp.OpticalCalibrationId, OpticalCalibrationEnabled = gp.OpticalCalibrationEnabled };
                foreach (var item in gp.Metas)
                {
                    var meta = DeserializeProcessMeta(item, out bool changed);
                    upgraded |= changed;
                    group.ProcessMetas.Add(meta);
                }
                ProcessGroups.Add(group);
            }

            foreach (var item in root.ResultParsers ?? new List<ProcessMetaPersist>())
            {
                ResultParserMetas.Add(DeserializeProcessMeta(item, out bool changed));
                upgraded |= changed;
            }

            bool migrated = root.Version < 3;
            if (migrated)
                SeedResultParsersFromGroups();

            _ActiveGroupIndex = Math.Max(0, Math.Min(root.ActiveGroupIndex, ProcessGroups.Count - 1));
            return migrated || upgraded;
        }

        private void MigrateFromOldFormat(string filePath)
        {
            log.Info($"检测到 ARVRPro 旧格式 {LegacyPersistFileName}，自动迁移到 {GroupPersistFileName}");
            string json = File.ReadAllText(filePath);
            var list = JsonConvert.DeserializeObject<List<ProcessMetaPersist>>(json) ?? new List<ProcessMetaPersist>();

            var defaultGroup = new ProcessGroup { Name = "Default" };
            foreach (var item in list)
            {
                var meta = DeserializeProcessMeta(item, out _);
                defaultGroup.ProcessMetas.Add(meta);
            }
            ProcessGroups.Add(defaultGroup);
            _ActiveGroupIndex = 0;
            SeedResultParsersFromGroups();
        }

        private static bool IsArvrProGroupsFile(string filePath, IEnumerable<IProcess> processes)
        {
            try
            {
                if (JToken.Parse(File.ReadAllText(filePath)) is not JObject root)
                    return false;

                string? rootType = root.Value<string>("$type");
                if (rootType?.Contains("ProjectARVRPro.Process.ProcessGroupsRoot", StringComparison.Ordinal) == true)
                    return true;

                if (root.Property(nameof(ProcessGroupsRoot.ResultParsers)) != null || root.Property(nameof(ProcessGroupsRoot.RecipeConfig)) != null)
                    return true;

                foreach (JObject meta in EnumeratePersistedMetas(root[nameof(ProcessGroupsRoot.Groups)]))
                {
                    if (meta.Property("SocketCode") != null)
                        return false;
                    if (meta.Property("InterStepAction") != null
                        || meta.Property(nameof(ProcessMetaPersist.PictureSwitchConfig)) != null
                        || meta.Property(nameof(ProcessMetaPersist.FlowCameraParameterOverrideConfig)) != null
                        || IsKnownProcessType(meta.Value<string>(nameof(ProcessMetaPersist.ProcessTypeFullName)), processes))
                    {
                        return true;
                    }
                }

                return false;
            }
            catch (Exception ex)
            {
                log.Warn($"无法识别旧共享流程配置 {filePath}: {ex.Message}");
                return false;
            }
        }

        private static bool IsArvrProLegacyMetasFile(string filePath, IEnumerable<IProcess> processes)
        {
            try
            {
                if (JToken.Parse(File.ReadAllText(filePath)) is not JArray metas || metas.Count == 0)
                    return false;

                foreach (JObject meta in metas.OfType<JObject>())
                {
                    if (meta.Property("SocketCode") != null)
                        return false;
                    if (meta.Property("InterStepAction") != null
                        || meta.Property(nameof(ProcessMetaPersist.PictureSwitchConfig)) != null
                        || meta.Property(nameof(ProcessMetaPersist.FlowCameraParameterOverrideConfig)) != null
                        || IsKnownProcessType(meta.Value<string>(nameof(ProcessMetaPersist.ProcessTypeFullName)), processes))
                    {
                        return true;
                    }
                }

                return false;
            }
            catch (Exception ex)
            {
                log.Warn($"无法识别旧共享流程配置 {filePath}: {ex.Message}");
                return false;
            }
        }

        private static bool IsKnownProcessType(string? processTypeFullName, IEnumerable<IProcess> processes)
        {
            if (string.IsNullOrWhiteSpace(processTypeFullName))
                return false;

            return processTypeFullName.StartsWith("ProjectARVRPro.", StringComparison.Ordinal)
                || processes.Any(process => string.Equals(process.GetType().FullName, processTypeFullName, StringComparison.Ordinal));
        }

        private static IEnumerable<JObject> EnumeratePersistedMetas(JToken? groupsToken)
        {
            JArray? groups = UnwrapArray(groupsToken);
            if (groups == null)
                yield break;

            foreach (JObject group in groups.OfType<JObject>())
            {
                JArray? metas = UnwrapArray(group[nameof(ProcessGroupPersist.Metas)]);
                if (metas == null)
                    continue;

                foreach (JObject meta in metas.OfType<JObject>())
                    yield return meta;
            }
        }

        private static JArray? UnwrapArray(JToken? token)
        {
            return token as JArray ?? token?["$values"] as JArray;
        }

        private void SeedResultParsersFromGroups()
        {
            foreach (var mapping in CreateMissingResultParsers(ProcessGroups.SelectMany(g => g.ProcessMetas), ResultParserMetas))
                ResultParserMetas.Add(mapping);
        }

        // 解析映射只带处理类型及实例参数。按模板取首个可用方案，不带入切图、相机覆盖或 Socket 指令。
        private static IEnumerable<ProcessMeta> CreateMissingResultParsers(IEnumerable<ProcessMeta> sources, IEnumerable<ProcessMeta> existing)
        {
            var mappedTemplates = existing.Select(meta => meta.FlowTemplate).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (ProcessMeta source in sources)
            {
                if (string.IsNullOrWhiteSpace(source.FlowTemplate)
                    || ProcessTypeCatalog.IsBlankProcess(source.Process)
                    || !mappedTemplates.Add(source.FlowTemplate))
                    continue;

                IProcess? process = source.Process?.CreateInstance();
                string configJson = GetProcessConfigJson(source);
                if (process != null && !string.IsNullOrWhiteSpace(configJson))
                    process.SetProcessConfig(configJson);

                yield return new ProcessMeta
                {
                    Name = source.FlowTemplate,
                    FlowTemplate = source.FlowTemplate,
                    Process = process,
                    ConfigJson = configJson
                };
            }
        }

        private static bool UpgradeKeyedProcess(ProcessMetaPersist item)
        {
            bool distortion = item.ProcessTypeFullName == typeof(DistortionDynamicProcess).FullName;
            bool center = item.ProcessTypeFullName == typeof(OpticCenterDynamicProcess).FullName;
            bool chessboard = item.ProcessTypeFullName == typeof(ChessboardDynamicProcess).FullName;
            if (!distortion && !center && !chessboard)
                return false;

            var config = string.IsNullOrWhiteSpace(item.ConfigJson) ? new JObject() : JsonConvert.DeserializeObject<JObject>(item.ConfigJson) ?? new JObject();
            if (chessboard)
            {
                string? key = config.Value<string>("Key");
                config["Key"] = KeyedTestResultDictionary.NormalizeKey(
                    string.IsNullOrWhiteSpace(key) ? config.Value<string>("Name") : key, ChessboardProcessConfig.DefaultKey);
                config["Unit"] ??= "%";
                config["ShowConfig"] ??= "F3";
                item.ProcessTypeFullName = typeof(ChessboardProcess).FullName!;
            }
            else
            {
                string defaultKey = distortion ? DistortionProcessConfig.DefaultKey : OpticCenterProcessConfig.DefaultKey;
                config["Key"] = KeyedTestResultDictionary.NormalizeKey(config.Value<string>("Name") ?? config.Value<string>("Key"), defaultKey);
                if (distortion) config.Remove("PointSource");
                config["Unit"] ??= distortion ? "%" : "degree";
                config["ShowConfig"] ??= distortion ? "F5" : "F4";
                item.ProcessTypeFullName = distortion ? typeof(DistortionProcess).FullName! : typeof(OpticCenterProcess).FullName!;
            }
            config.Remove("Name");
            config.Remove("$type");
            item.ConfigJson = config.ToString(Formatting.None);
            return true;
        }

        private ProcessMeta DeserializeProcessMeta(ProcessMetaPersist item, out bool upgraded)
        {
            upgraded = UpgradeKeyedProcess(item);
            bool isRetiredDragGhost = item.ProcessTypeFullName == typeof(DragGhostProcess).FullName;
            IProcess templateProc = Processes.FirstOrDefault(p => p.GetType().FullName == item.ProcessTypeFullName);
            if (templateProc == null && !isRetiredDragGhost)
            {
                try
                {
                    var t = AppDomain.CurrentDomain.GetAssemblies().SelectMany(a => a.GetTypes()).FirstOrDefault(x => x.FullName == item.ProcessTypeFullName && typeof(IProcess).IsAssignableFrom(x));
                    if (t != null)
                    {
                        templateProc = Activator.CreateInstance(t) as IProcess;
                        if (templateProc != null && !Processes.Any(p => p.GetType().FullName == templateProc.GetType().FullName))
                            Processes.Add(templateProc);
                    }
                }
                catch (Exception ex)
                {
                    log.Warn($"无法实例化进程类型 {item.ProcessTypeFullName}: {ex.Message}");
                }
            }

            if (templateProc == null && !isRetiredDragGhost)
            {
                templateProc = FindUniqueProcessTemplateByClassName(item.ProcessTypeFullName);
                if (templateProc != null)
                    log.Info($"流程类型命名空间已更新: {item.ProcessTypeFullName} -> {templateProc.GetType().FullName}");
            }

            IProcess proc = templateProc?.CreateInstance();

            ProcessMeta meta = new ProcessMeta()
            {
                Name = item.Name,
                FlowTemplate = item.FlowTemplate,
                SocketCode = item.SocketCode,
                Process = proc,
                UnresolvedProcessTypeFullName = proc == null ? item.ProcessTypeFullName : null,
                IsEnabled = item.IsEnabled,
                ConfigJson = item.ConfigJson,
                PictureSwitchConfig = item.PictureSwitchConfig ?? new PictureSwitchConfig(),
                FlowCameraParameterOverrideConfig = item.FlowCameraParameterOverrideConfig ?? new FlowCameraParameterOverrideConfig()
            };

            meta.ApplyConfig();
            return meta;
        }

        private IProcess? FindUniqueProcessTemplateByClassName(string processTypeFullName)
        {
            if (string.IsNullOrWhiteSpace(processTypeFullName))
                return null;

            int separatorIndex = processTypeFullName.LastIndexOf('.');
            string className = processTypeFullName[(separatorIndex + 1)..];
            IProcess[] matches = Processes
                .Where(process => string.Equals(process.GetType().Name, className, StringComparison.Ordinal))
                .Take(2)
                .ToArray();

            return matches.Length == 1 ? matches[0] : null;
        }

        // 提交一次完整配置后才更新绑定对象，避免属性和集合通知再次写入中间状态。
        private bool TryApplyGroupChange(ProcessGroupsRoot candidate, Action apply, out string errorMessage, string? change = null)
        {
            if (!SavePersistedGroups(candidate, change))
            {
                errorMessage = LocalizedText.Get("保存失败，请检查磁盘空间和写入权限后重试。");
                return false;
            }

            bool wasSuppressed = _suppressPersistence;
            _suppressPersistence = true;
            try
            {
                apply();
            }
            finally
            {
                _suppressPersistence = wasSuppressed;
            }
            errorMessage = string.Empty;
            return true;
        }

        private bool SavePersistedGroups()
        {
            if (_suppressPersistence)
                return true;

            return SavePersistedGroups(CreateProcessGroupsRoot());
        }

        private static void WriteProcessGroups(ProcessGroupsRoot root)
        {
            if (!Directory.Exists(PersistDirectory)) Directory.CreateDirectory(PersistDirectory);

            WriteAtomically(GroupPersistFilePath, writer =>
            {
                JsonSerializer serializer = JsonSerializer.CreateDefault(ExportJsonSerializerSettings);
                using var jsonWriter = new JsonTextWriter(writer)
                {
                    Formatting = serializer.Formatting,
                    CloseOutput = false,
                };
                serializer.Serialize(jsonWriter, root);
            });
        }

        private bool SavePersistedGroups(ProcessGroupsRoot root, string? change = null)
        {
            try
            {
                WriteProcessGroups(root);
            }
            catch (Exception ex)
            {
                log.Error($"保存{GroupPersistFileName}失败", ex);
                return false;
            }

            ProcessGroupPersist? activeGroup = root.Groups.ElementAtOrDefault(root.ActiveGroupIndex);
            string changeDetails = change == null ? string.Empty : $"，{change}";
            log.Info($"已保存 ARVRPro 流程配置 [{GroupPersistFileName}]，当前组 {JsonConvert.ToString(activeGroup?.Name)}{changeDetails}");
            string? previousGroup = _persistedActiveGroupName;
            _persistedActiveGroupName = activeGroup?.Name;
            ProjectConfigurationLog.Saved(station: null, _persistedActiveGroupName, nameof(ActiveGroup), previousGroup, _persistedActiveGroupName);
            return true;
        }

        public void SaveProcessGroups()
        {
            SavePersistedGroups();
        }

        internal bool TrySaveProcessGroups()
        {
            return SavePersistedGroups();
        }

        private static void WriteAtomically(string filePath, Action<TextWriter> write)
        {
            string? directory = Path.GetDirectoryName(filePath);
            if (string.IsNullOrWhiteSpace(directory))
                throw new ArgumentException("保存路径必须包含目录。", nameof(filePath));

            Directory.CreateDirectory(directory);
            string temporaryPath = Path.Combine(directory, $".{Path.GetFileName(filePath)}.{Guid.NewGuid():N}.tmp");
            try
            {
                using (var stream = new FileStream(
                    temporaryPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 32 * 1024,
                    FileOptions.WriteThrough))
                using (var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), 4096, leaveOpen: true))
                {
                    write(writer);
                    writer.Flush();
                    stream.Flush(flushToDisk: true);
                }

                if (File.Exists(filePath))
                    File.Replace(temporaryPath, filePath, filePath + ".bak", ignoreMetadataErrors: true);
                else
                    File.Move(temporaryPath, filePath);
            }
            finally
            {
                if (File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
            }
        }

        private ProcessGroupsRoot CreateProcessGroupsRoot()
        {
            return CreateProcessGroupsRoot(RecipeConfig, ProcessGroups, ResultParserMetas, _ActiveGroupIndex);
        }

        private ProcessGroupsRoot CreateProcessGroupsRoot(
            RecipeConfig recipeConfig,
            IEnumerable<ProcessGroup> processGroups,
            IEnumerable<ProcessMeta> resultParsers,
            int activeGroupIndex)
        {
            return new ProcessGroupsRoot
            {
                Version = 3,
                ActiveGroupIndex = activeGroupIndex,
                RecipeConfig = recipeConfig,
                OpticalCalibrations = [.. OpticalCalibrations],
                Groups = processGroups.Select(g => new ProcessGroupPersist
                {
                    Name = g.Name,
                    OpticalCalibrationId = g.OpticalCalibrationId,
                    OpticalCalibrationEnabled = g.OpticalCalibrationEnabled,
                    Metas = g.ProcessMetas.Select(CreateProcessMetaPersist).ToList()
                }).ToList(),
                ResultParsers = resultParsers.Select(CreateProcessMetaPersist).ToList()
            };
        }

        private static ProcessMetaPersist CreateProcessMetaPersist(ProcessMeta meta)
        {
            return new ProcessMetaPersist
            {
                Name = meta.Name,
                FlowTemplate = meta.FlowTemplate,
                SocketCode = meta.SocketCode,
                ProcessTypeFullName = meta.ProcessTypeFullName,
                IsEnabled = meta.IsEnabled,
                ConfigJson = GetProcessConfigJson(meta),
                PictureSwitchConfig = meta.PictureSwitchConfig.Clone(),
                FlowCameraParameterOverrideConfig = meta.FlowCameraParameterOverrideConfig.Clone()
            };
        }

        private static string GetProcessConfigJson(ProcessMeta meta)
        {
            var config = meta.Process?.GetProcessConfig();
            return config == null ? meta.ConfigJson : JsonConvert.SerializeObject(config);
        }

        private static bool TryReadConfigFile(string filePath, out ProcessGroupsRoot groupsRoot, out RecipeConfig? recipeConfig, out string warningMessage, out string errorMessage)
        {
            groupsRoot = new ProcessGroupsRoot();
            recipeConfig = null;
            warningMessage = string.Empty;
            errorMessage = string.Empty;

            try
            {
                string json = File.ReadAllText(filePath);
                if (string.IsNullOrWhiteSpace(json))
                {
                    errorMessage = "配置文件为空。";
                    return false;
                }

                var token = JToken.Parse(json);

                if (token is JObject packageObject && packageObject[nameof(ProcessManagerConfigPersist.ProcessGroups)] != null)
                {
                    groupsRoot = packageObject[nameof(ProcessManagerConfigPersist.ProcessGroups)]?.ToObject<ProcessGroupsRoot>(JsonSerializer.Create(ExportJsonSerializerSettings)) ?? new ProcessGroupsRoot();
                    recipeConfig = groupsRoot.RecipeConfig;

                    return ValidateImportedGroups(groupsRoot, out errorMessage);
                }

                if (token is JObject groupsObject && groupsObject[nameof(ProcessGroupsRoot.Groups)] != null)
                {
                    groupsRoot = groupsObject.ToObject<ProcessGroupsRoot>(JsonSerializer.Create(ExportJsonSerializerSettings)) ?? new ProcessGroupsRoot();
                    recipeConfig = groupsRoot.RecipeConfig;
                    return ValidateImportedGroups(groupsRoot, out errorMessage);
                }

                if (token is JArray legacyMetas)
                {
                    var metas = legacyMetas.ToObject<List<ProcessMetaPersist>>() ?? new List<ProcessMetaPersist>();
                    groupsRoot = new ProcessGroupsRoot
                    {
                        Version = 2,
                        ActiveGroupIndex = 0,
                        Groups = new List<ProcessGroupPersist>
                        {
                            new()
                            {
                                Name = "Default",
                                Metas = metas
                            }
                        }
                    };
                    return ValidateImportedGroups(groupsRoot, out errorMessage);
                }

                errorMessage = "不支持的配置文件格式。";
                return false;
            }
            catch (Exception ex)
            {
                log.Error("读取流程配置文件失败", ex);
                errorMessage = ex.Message;
                return false;
            }
        }

        private static bool ValidateImportedGroups(ProcessGroupsRoot groupsRoot, out string errorMessage)
        {
            errorMessage = string.Empty;

            if (groupsRoot.Groups == null || groupsRoot.Groups.Count == 0)
            {
                errorMessage = "配置文件中没有流程组。";
                return false;
            }

            return ValidateOpticalCalibrations(groupsRoot, out errorMessage);
        }

        private static bool ValidateOpticalCalibrations(ProcessGroupsRoot root, out string errorMessage)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var profile in root.OpticalCalibrations ?? [])
            {
                if (profile == null || profile.GetError() is not null)
                {
                    errorMessage = profile?.GetError() ?? "光机标定为空。";
                    return false;
                }
                if (!ids.Add(profile.Id) || !names.Add(profile.Name.Trim()))
                {
                    errorMessage = $"光机标定“{profile.Name}”的名称或编号重复。";
                    return false;
                }
            }
            foreach (var group in root.Groups)
            {
                if (group is { OpticalCalibrationEnabled: true, OpticalCalibrationId: null } ||
                    group?.OpticalCalibrationId is { } id && !ids.Contains(id))
                {
                    errorMessage = $"流程组“{group.Name}”引用的光机标定不存在。";
                    return false;
                }
            }
            errorMessage = string.Empty;
            return true;
        }

        internal void ApplyImportedGroups(ProcessGroupsRoot importedGroups, RecipeConfig? importedRecipe)
        {
            if (!ValidateOpticalCalibrations(importedGroups, out string error))
                throw new InvalidDataException(error);
            var importedProcessGroups = new List<ProcessGroup>();
            var importedResultParsers = new List<ProcessMeta>();
            var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var groupPersist in importedGroups.Groups)
            {
                if (groupPersist == null)
                    continue;

                var group = new ProcessGroup
                {
                    Name = GetUniqueGroupName(groupPersist.Name, usedNames),
                    OpticalCalibrationId = groupPersist.OpticalCalibrationId,
                    OpticalCalibrationEnabled = groupPersist.OpticalCalibrationEnabled
                };

                foreach (var metaPersist in groupPersist.Metas ?? new List<ProcessMetaPersist>())
                {
                    if (metaPersist == null)
                        continue;

                    group.ProcessMetas.Add(DeserializeProcessMeta(metaPersist, out _));
                }

                importedProcessGroups.Add(group);
            }

            foreach (var metaPersist in importedGroups.ResultParsers ?? new List<ProcessMetaPersist>())
            {
                if (metaPersist != null)
                    importedResultParsers.Add(DeserializeProcessMeta(metaPersist, out _));
            }

            if (importedGroups.Version < 3)
            {
                importedResultParsers.AddRange(CreateMissingResultParsers(importedProcessGroups.SelectMany(g => g.ProcessMetas), importedResultParsers));
            }

            if (importedProcessGroups.Count == 0)
            {
                importedProcessGroups.Add(new ProcessGroup { Name = "Default" });
            }

            int importedActiveGroupIndex = importedProcessGroups.Count == 0
                ? 0
                : Math.Max(0, Math.Min(importedGroups.ActiveGroupIndex, importedProcessGroups.Count - 1));
            RecipeConfig candidateRecipeConfig = importedRecipe ?? RecipeConfig;
            ProcessGroupsRoot candidateRoot = CreateProcessGroupsRoot(
                candidateRecipeConfig,
                importedProcessGroups,
                importedResultParsers,
                importedActiveGroupIndex);
            candidateRoot.OpticalCalibrations = importedGroups.OpticalCalibrations?.Select(profile => profile.Clone()).ToList() ?? [];
            if (!SavePersistedGroups(candidateRoot))
                throw new IOException($"保存导入的 {GroupPersistFileName} 失败，当前配置未被替换。");

            UnhookProcessMetasEvents();
            UnhookResultParserEvents();
            SelectedProcessMeta = null;
            SelectedResultParserMeta = null;
            ProcessGroups.Clear();
            ResultParserMetas.Clear();

            foreach (var group in importedProcessGroups)
            {
                ProcessGroups.Add(group);
            }

            foreach (ProcessMeta meta in importedResultParsers)
            {
                ResultParserMetas.Add(meta);
            }

            _ActiveGroupIndex = importedActiveGroupIndex;
            OpticalCalibrations = candidateRoot.OpticalCalibrations;
            OnPropertyChanged(nameof(OpticalCalibrationLabel));
            ParserCopyStatus = string.Empty;
            RecipeConfig = candidateRecipeConfig;

            OnPropertyChanged(nameof(RecipeConfig));
            OnPropertyChanged(nameof(ProcessGroups));
            OnPropertyChanged(nameof(ActiveGroupIndex));
            OnPropertyChanged(nameof(ActiveGroup));
            OnPropertyChanged(nameof(ProcessMetas));
            HookProcessMetasEvents();
            HookResultParserEvents();
            ActiveGroupChanged?.Invoke(this, EventArgs.Empty);
            CommandManager.InvalidateRequerySuggested();
        }

        private static string GetUniqueGroupName(string name, HashSet<string> usedNames)
        {
            string baseName = string.IsNullOrWhiteSpace(name) ? "Default" : name.Trim();
            string uniqueName = baseName;
            int counter = 1;

            while (!usedNames.Add(uniqueName))
            {
                uniqueName = $"{baseName}_{counter++}";
            }

            return uniqueName;
        }

        #endregion

        internal static int GetEnabledStepIndex(IReadOnlyList<ProcessMeta> processMetas, int processIndex)
        {
            if (processIndex < 0 || processIndex >= processMetas.Count || !processMetas[processIndex].IsEnabled)
                return -1;

            int enabledStepIndex = 0;
            for (int i = 0; i < processIndex; i++)
            {
                if (processMetas[i].IsEnabled)
                    enabledStepIndex++;
            }

            return enabledStepIndex;
        }

    }
}
