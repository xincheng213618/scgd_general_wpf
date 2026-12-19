using ColorVision.Core;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.Algorithms.Evidence;
using ColorVision.ImageEditor.EditorTools.Algorithms;
using ColorVision.UI;
using Microsoft.Win32;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace ProjectARVRPro.AlgorithmEvidence;

public partial class AlgorithmEvidenceWindow
{
    private readonly IReadOnlyList<ImageEvidenceAlgorithm>? _customAlgorithms;
    private readonly string? _serviceLibrary;
    private readonly Dictionary<string, bool> _selections = [];
    private RgbCrossRegistrationParameters _crossParameters = new();
    private readonly GridDistortionOptions _distortionOptions = new();
    private readonly EvidenceSearchRegion _crossRegion = new();
    private EvidenceCategory Category => AlgorithmCategory.SelectedValue is EvidenceCategory category ? category : EvidenceCategory.LuminousArea;
    private AlgorithmChoice[] Choices => (AlgorithmChoice[])AlgorithmsList.ItemsSource;

    private void ConfigureAlgorithms()
    {
        IReadOnlyList<ImageEvidenceAlgorithm> algorithms = _customAlgorithms ?? (Category switch
        {
            EvidenceCategory.RgbCross => [RgbCrossEvidenceAlgorithm.Create(_crossParameters, _crossRegion.ToRoi())],
            EvidenceCategory.Distortion => [GridDistortionEvidenceAlgorithms.CreateLocal(_distortionOptions), ServerDistortionEvidenceAlgorithm.Create("", "{}", "")],
            _ => [.. LuminousAreaEvidenceAlgorithms.Create(), ServerAaLuminousEvidenceAlgorithm.Create("", "{}", "")]
        });
        bool builtIn = _customAlgorithms == null;
        bool serviceAvailable = _serviceLibrary != null;
        AlgorithmsList.ItemsSource = algorithms.Select(algorithm =>
        {
            bool service = builtIn && algorithm.Id is ServerAaLuminousEvidenceAlgorithm.Id or ServerDistortionEvidenceAlgorithm.Id;
            bool available = !service || serviceAvailable;
            string name = ShortName(algorithm.Id, algorithm.Name);
            return new AlgorithmChoice(algorithm, available ? name : DisplayText.Format($"{name}（未安装）"),
                service ? _serviceLibrary ?? DisplayText.Get("未找到本机主服务的算法插件。仍可运行本地算法。") : algorithm.Name,
                available, available && _selections.GetValueOrDefault(algorithm.Id, true), selected =>
                {
                    _selections[algorithm.Id] = selected;
                    InvalidateResults();
                });
        }).ToArray();
        ParametersButton.Visibility = builtIn ? Visibility.Visible : Visibility.Collapsed;
        ServerAaPanel.Visibility = builtIn && Category == EvidenceCategory.LuminousArea ? Visibility.Visible : Visibility.Collapsed;
        ServerDistortionPanel.Visibility = builtIn && Category == EvidenceCategory.Distortion ? Visibility.Visible : Visibility.Collapsed;
        ServerAaPanel.IsEnabled = ServerDistortionPanel.IsEnabled = serviceAvailable;
        PatternPanel.Visibility = builtIn && Category != EvidenceCategory.LuminousArea ? Visibility.Visible : Visibility.Collapsed;
        CrossRegionButton.Visibility = Category == EvidenceCategory.RgbCross ? Visibility.Visible : Visibility.Collapsed;
        ParameterHint.Text = Category switch
        {
            EvidenceCategory.RgbCross => DisplayText.Get("本次参数仅用于实证，不修改流程；需要复现历史结果时请核对原始参数和搜索区域。"),
            _ when !serviceAvailable => DisplayText.Get("未找到本机主服务的算法插件。仍可运行本地算法。"),
            EvidenceCategory.Distortion => DisplayText.Get("参考参数不代表历史流程参数；新旧畸变口径请分别核对，不直接按数值相减判定优劣。"),
            _ => DisplayText.Get("参考参数不代表历史流程参数。可选择当前 AA 模板或加载 JSON；只用于本次比对。")
        };
        RefreshPatternDetails();
    }

    private static string ShortName(string id, string fallback) => id switch
    {
        "luminous.robust-v2" => "RobustV2",
        "luminous.legacy" => DisplayText.Get("经典兼容（阈值20）"),
        ServerAaLuminousEvidenceAlgorithm.Id => DisplayText.Get("服务端 AA"),
        RgbCrossEvidenceAlgorithm.Id => DisplayText.Get("十字 RGB 分离"),
        GridDistortionEvidenceAlgorithms.LocalId => DisplayText.Get("本地 GridV2"),
        ServerDistortionEvidenceAlgorithm.Id => DisplayText.Get("服务端旧版"),
        _ => fallback
    };

    private static string AlgorithmColor(string id) => id switch
    {
        "luminous.robust-v2" or GridDistortionEvidenceAlgorithms.LocalId => "#FFFF5252",
        "luminous.legacy" => "#FF00BFFF",
        ServerAaLuminousEvidenceAlgorithm.Id or ServerDistortionEvidenceAlgorithm.Id => "#FFFFC107",
        _ => "#FF7090BD"
    };

    private void Parameters_Click(object sender, RoutedEventArgs e)
    {
        bool expand = ParameterPanel.Visibility != Visibility.Visible;
        ParameterPanel.Visibility = expand ? Visibility.Visible : Visibility.Collapsed;
        ParametersButton.Content = DisplayText.Get(expand ? "收起参数" : "算法参数");
    }

    private void Parameter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_initialized) InvalidateResults();
    }

    private void RefreshPatternDetails() => PatternDetails.Text = Category == EvidenceCategory.RgbCross
        ? DisplayText.Format($"{_crossParameters.Rows} × {_crossParameters.Columns}；边缘阈值 {_crossParameters.TargetThreshold:G}；搜索：{(_crossRegion.Enabled ? $"({_crossRegion.X}, {_crossRegion.Y}, {_crossRegion.Width}, {_crossRegion.Height})" : DisplayText.Get("整图"))}")
        : DisplayText.Format($"{_distortionOptions.ExpectedRows} × {_distortionOptions.ExpectedCols}；{DisplayText.Get(_distortionOptions.BrightTarget ? "亮点" : "暗点")}");

    private void ConfigurePattern_Click(object sender, RoutedEventArgs e)
    {
        if (Category == EvidenceCategory.RgbCross)
        {
            RgbCrossConfigurationWindow editor = new(RgbCrossConfigurationDraft.SerializeParameters(_crossParameters)) { Owner = this };
            if (editor.ShowDialog() != true || editor.ResultParameters is not { } parameters) return;
            _crossParameters = parameters;
        }
        else
        {
            PropertyEditorWindow editor = new(_distortionOptions, PropertyEditorEditMode.Transactional) { Owner = this };
            editor.Submitting += (_, args) =>
            {
                if (((GridDistortionOptions)editor.EditConfig).TryValidate(out string error)) return;
                args.Cancel = true; args.ErrorMessage = error;
            };
            editor.Submitted += (_, _) => OnPatternUpdated();
            editor.ShowDialog();
            return;
        }
        OnPatternUpdated();
    }

    private void ConfigureCrossRegion_Click(object sender, RoutedEventArgs e)
    {
        PropertyEditorWindow editor = new(_crossRegion, PropertyEditorEditMode.Transactional) { Owner = this };
        editor.Submitting += (_, args) =>
        {
            var value = (EvidenceSearchRegion)editor.EditConfig;
            if (!value.Enabled || value.X >= 0 && value.Y >= 0 && value.Width >= 32 && value.Height >= 32) return;
            args.Cancel = true; args.ErrorMessage = DisplayText.Get("搜索坐标不得为负，宽高至少为 32 像素。");
        };
        editor.Submitted += (_, _) => OnPatternUpdated();
        editor.ShowDialog();
    }

    private void OnPatternUpdated()
    {
        RefreshPatternDetails();
        InvalidateResults();
    }

    private ImageEvidenceAlgorithm SnapshotAlgorithm(ImageEvidenceAlgorithm algorithm) => algorithm.Id switch
    {
        ServerAaLuminousEvidenceAlgorithm.Id when ServerAaPanel.Visibility == Visibility.Visible =>
            ServerAaLuminousEvidenceAlgorithm.Create(_serviceLibrary!,
                ((AaEvidenceParameters)ServerAaParameters.SelectedItem).Json, ((AaEvidenceParameters)ServerAaParameters.SelectedItem).Name),
        RgbCrossEvidenceAlgorithm.Id when PatternPanel.Visibility == Visibility.Visible => RgbCrossEvidenceAlgorithm.Create(_crossParameters, _crossRegion.ToRoi()),
        GridDistortionEvidenceAlgorithms.LocalId when PatternPanel.Visibility == Visibility.Visible => GridDistortionEvidenceAlgorithms.CreateLocal(_distortionOptions),
        ServerDistortionEvidenceAlgorithm.Id when ServerDistortionPanel.Visibility == Visibility.Visible =>
            ServerDistortionEvidenceAlgorithm.Create(_serviceLibrary!,
                ((DistortionEvidenceParameters)ServerDistortionParameters.SelectedItem).Json, ((DistortionEvidenceParameters)ServerDistortionParameters.SelectedItem).Name),
        _ => algorithm
    };

    private void LoadServerAaParameters_Click(object sender, RoutedEventArgs e)
    {
        OpenFileDialog dialog = new() { Filter = DisplayText.Get("AA 参数 (*.json;*.txt)|*.json;*.txt|所有文件 (*.*)|*.*") };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            string json = File.ReadAllText(dialog.FileName);
            using JsonDocument document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException(DisplayText.Get("AA 参数必须是 JSON 对象。"));
            AaEvidenceParameters choice = new(DisplayText.Format($"文件 · {dialog.FileName}"), json);
            ServerAaParameters.ItemsSource = ((IReadOnlyList<AaEvidenceParameters>)ServerAaParameters.ItemsSource).Append(choice).ToArray();
            ServerAaParameters.SelectedItem = choice;
        }
        catch (Exception ex) { StatusText.Text = DisplayText.Format($"加载 AA 参数失败：{ex.Message}"); }
    }

    private void LoadServerDistortionParameters_Click(object sender, RoutedEventArgs e)
    {
        OpenFileDialog dialog = new() { Filter = DisplayText.Get("畸变参数 (*.json;*.txt)|*.json;*.txt|所有文件 (*.*)|*.*") };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            string json = File.ReadAllText(dialog.FileName);
            using JsonDocument document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException(DisplayText.Get("畸变参数必须是 JSON 对象。"));
            DistortionEvidenceParameters choice = new(DisplayText.Format($"文件 · {dialog.FileName}"), json);
            ServerDistortionParameters.ItemsSource = ((IReadOnlyList<DistortionEvidenceParameters>)ServerDistortionParameters.ItemsSource).Append(choice).ToArray();
            ServerDistortionParameters.SelectedItem = choice;
        }
        catch (Exception ex) { StatusText.Text = DisplayText.Format($"加载畸变参数失败：{ex.Message}"); }
    }

    private sealed class AlgorithmChoice(ImageEvidenceAlgorithm algorithm, string name, string hint, bool available, bool selected, Action<bool> onChange)
    {
        private bool _selected = selected;
        public ImageEvidenceAlgorithm Algorithm => algorithm;
        public string Name => name;
        public string Color => AlgorithmColor(algorithm.Id);
        public string Hint => hint;
        public bool Available => available;
        public bool Selected
        {
            get => _selected;
            set
            {
                if (!Available || _selected == value) return;
                _selected = value;
                onChange(value);
            }
        }
    }
}
