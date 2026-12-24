using ColorVision.Algorithms;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.ImageRegistration;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.ImagingCorrection;
using ColorVision.ImageEditor.Tooling;
using ColorVision.UI;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using static ColorVision.ImageEditor.DisplayText;

namespace ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;

/// <summary>Corrections have explicit, typed presets and document-local reference files.</summary>
internal sealed class WorkbenchCorrectionEditor : WorkbenchToolEditor
{
    private static string ImageFilter => Get("图像文件|*.bmp;*.gif;*.ico;*.jpg;*.jpeg;*.png;*.tif;*.tiff;*.webp|所有文件|*.*");
    private const string PresetFilter = "ColorVision JSON (*.json)|*.json";
    private readonly EditorContext _editor;
    private readonly string _fileName;
    private readonly TextBlock _preset = new() { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _error = new() { Visibility = Visibility.Collapsed, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(5, 0, 5, 5) };
    private readonly ContentControl _form = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly WorkbenchFileRow? _moving;
    private IAlgorithmParameters _parameters;
    private string? _presetId;
    private JsonElement _saved;

    internal static WorkbenchCorrectionEditor? Create(EditorContext editor, AnalysisAction action)
    {
        if (action.Provider is not AlgorithmsContextMenu menu || menu.GetCorrectionDescriptor(action.Id) is not { } correction) return null;
        var (descriptor, presetName) = correction;
        var parameters = (IAlgorithmParameters)descriptor.ParameterSchema.Defaults.Deserialize(descriptor.ParameterType, AlgorithmJson.Options)!;
        return new WorkbenchCorrectionEditor(editor, parameters, presetName);
    }

    private WorkbenchCorrectionEditor(EditorContext editor, IAlgorithmParameters parameters, string fileName)
    {
        _editor = editor;
        _parameters = parameters;
        _fileName = fileName;
        var presets = new DockPanel { Margin = new Thickness(5, 0, 5, 6), AllowDrop = true };
        var load = new Button { Content = Get("加载预设"), Margin = new Thickness(0, 0, 5, 0) };
        var save = new Button { Content = Get("保存预设"), Margin = new Thickness(0, 0, 6, 0) };
        load.Click += (_, _) => TryPreset(ChoosePreset);
        save.Click += (_, _) => TryPreset(SavePreset);
        presets.Drop += (_, e) =>
        {
            if (e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: 1 } paths) return;
            e.Handled = true;
            TryPreset(() => LoadPreset(paths[0]));
        };
        presets.Children.Add(load);
        presets.Children.Add(save);
        presets.Children.Add(_preset);
        Children.Add(presets);
        _error.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");
        Children.Add(_error);
        if (parameters is ImageRegistrationParameters)
        {
            _moving = new WorkbenchFileRow(Get("待配准图像"), ImageFilter, _ => { });
            Children.Add(_moving);
        }
        Children.Add(_form);
        SetParameters(parameters, null);
        _form.AddHandler(LostFocusEvent, new RoutedEventHandler(UpdatePreset), true);
        _form.AddHandler(Selector.SelectionChangedEvent, new SelectionChangedEventHandler(UpdatePreset), true);
        _form.AddHandler(ToggleButton.CheckedEvent, new RoutedEventHandler(UpdatePreset), true);
        _form.AddHandler(ToggleButton.UncheckedEvent, new RoutedEventHandler(UpdatePreset), true);
    }

    internal override bool ReplacesImage => _parameters is not ImageRegistrationParameters;
    internal override string Scope => ReplacesImage
        ? Get("应用会替换当前图像并清除旧测量结果，原文件不变。")
        : Get("当前图像作为参考，仅查看配准结果。请先选择待配准图像。");

    internal override bool TryResetParameters()
    {
        if (_moving == null) return false;
        // The second image is a run input, independent of the registration preset.
        _error.Visibility = Visibility.Collapsed;
        SetParameters(new ImageRegistrationParameters(), null);
        return true;
    }

    internal override void ValidateInput()
    {
        if (_moving != null && string.IsNullOrWhiteSpace(_moving.FilePath))
            throw new InvalidOperationException(Scope);
        if (_moving != null && !File.Exists(_moving.FilePath))
            throw new FileNotFoundException(Format($"找不到文件：{_moving.FilePath}"), _moving.FilePath);
        ValidateParameters();
    }

    private static bool HasError(DependencyObject element) => Validation.GetHasError(element)
        || LogicalTreeHelper.GetChildren(element).OfType<DependencyObject>().Any(HasError);

    private void ValidateParameters()
    {
        if (HasError(_form)) throw new InvalidOperationException(Get("请检查标红的参数。"));
        var validation = _parameters.Validate();
        if (!validation.IsValid) throw new InvalidDataException(string.Join(Environment.NewLine, validation.Issues.Select(issue => issue.Message)));
    }

    internal override Task RunAsync(WorkbenchRun run)
    {
        // Reference loading is asynchronous. Keep its input and the invocation's parameter JSON identical.
        JsonElement snapshot = AlgorithmJson.ToElement(_parameters);
        var parameters = (IAlgorithmParameters)snapshot.Deserialize(_parameters.GetType(), AlgorithmJson.Options)!;
        string? id = MatchingPreset(snapshot);
        var image = _editor.ProcessingContext;
        if (parameters is ImageRegistrationParameters registration)
            return ImageRegistrationEditorTool.ExecuteAsync(image, _moving!.FilePath, registration, id, run.Present);
        return CorrectionApplication.RunAsync(image, parameters, id);
    }

    private void SetParameters(IAlgorithmParameters parameters, string? presetId)
    {
        var fields = new StackPanel();
        HashSet<string> shown = [];
        if (parameters is GeometricTransformParameters geo)
        {
            string[] matrix = [nameof(geo.M11), nameof(geo.M12), nameof(geo.M13), nameof(geo.M21), nameof(geo.M22), nameof(geo.M23),
                nameof(geo.M31), nameof(geo.M32), nameof(geo.M33)];
            shown.UnionWith(matrix);
            AddFields([nameof(geo.Kind)]);
            var grid = new UniformGrid { Rows = 3, Columns = 3, Margin = new Thickness(3, 0, 3, 4) };
            foreach (string field in matrix)
            {
                var cell = PropertyEditorHelper.CreateSmallTextBox(PropertyEditorHelper.CreateTwoWayBinding(geo, field));
                cell.MinWidth = 0;
                cell.ToolTip = field;
                AutomationProperties.SetName(cell, field);
                cell.Margin = new Thickness(2);
                cell.PreviewKeyDown += PropertyEditorHelper.TextBox_PreviewKeyDown;
                grid.Children.Add(cell);
            }
            fields.Children.Add(new TextBlock { Text = Get("变换矩阵"), Margin = new Thickness(5, 0, 5, 3),
                ToolTip = Get("矩阵按源像素中心 → 目标像素中心定义。可编辑参数，或加载已保存的 V1 preset。") });
            fields.Children.Add(grid);
            AddFields([nameof(geo.Canvas)]);
            AddFields([nameof(geo.OutputWidth), nameof(geo.OutputHeight)],
                () => geo.Canvas == GeometricTransformCanvas.ExplicitSize || geo.OutputWidth < 0 || geo.OutputHeight < 0);
            AddFields([nameof(geo.FitPaddingPixels)], () => geo.Canvas == GeometricTransformCanvas.FitTransformedBounds);
            AddFields([nameof(geo.Interpolation)]);
        }
        else if (parameters is ImagingCorrectionParameters correction)
        {
            shown = [nameof(correction.EnableDarkFrame), nameof(correction.DarkFramePath), nameof(correction.EnableFlatField),
                nameof(correction.FlatFieldPath), nameof(correction.EnableShading), nameof(correction.ShadingReferencePath),
                nameof(correction.EnableBadPixelCorrection), nameof(correction.BadPixelMapPath)];
            AddReference(Get("暗场"), correction.EnableDarkFrame, correction.DarkFramePath,
                on => correction.EnableDarkFrame = on, path => correction.DarkFramePath = path);
            AddReference(Get("平场"), correction.EnableFlatField, correction.FlatFieldPath,
                on => correction.EnableFlatField = on, path => correction.FlatFieldPath = path);
            AddReference(Get("亮度参考"), correction.EnableShading, correction.ShadingReferencePath,
                on => correction.EnableShading = on, path => correction.ShadingReferencePath = path);
            AddReference(Get("坏点图"), correction.EnableBadPixelCorrection, correction.BadPixelMapPath,
                on => correction.EnableBadPixelCorrection = on, path => correction.BadPixelMapPath = path);
            fields.Children.Add(new TextBlock { Text = Get("参考图像尺寸和格式须与当前图像一致，坏点图使用 Gray8。"),
                TextWrapping = TextWrapping.Wrap, Opacity = 0.75, Margin = new Thickness(5, 3, 5, 6) });
            AddFields([nameof(correction.InvalidReferencePolicy)]);
            AddFields([nameof(correction.InvalidReferenceFillNormalized)], () => correction.InvalidReferencePolicy == InvalidReferencePixelPolicy.FillConstant);
            AddFields([nameof(correction.OutputRangePolicy)]);
        }
        else if (parameters is LensDistortionCorrectionParameters lens)
        {
            AddFields([nameof(lens.FxPixels), nameof(lens.FyPixels), nameof(lens.PrincipalPointMode)]);
            AddFields([nameof(lens.PrincipalPointX), nameof(lens.PrincipalPointY)], () => lens.PrincipalPointMode == LensDistortionPrincipalPointMode.Explicit);
            AddFields([nameof(lens.K1), nameof(lens.K2), nameof(lens.P1), nameof(lens.P2), nameof(lens.K3)], showHeader: true);
        }
        else if (parameters is ImageRegistrationParameters registration)
        {
            AddFields([nameof(registration.Method)]);
            AddFields([nameof(registration.UseHannWindow), nameof(registration.MinimumPhaseResponse), nameof(registration.MaximumTranslationPixels)],
                () => registration.Method == ImageRegistrationMethod.PhaseCorrelation);
            AddFields([nameof(registration.MaximumFeatures), nameof(registration.LoweRatio), nameof(registration.MinimumMatchCount)],
                () => registration.Method == ImageRegistrationMethod.OrbHomography);
        }

        fields.Children.Add(new Expander { Header = Get("高级参数"), Margin = new Thickness(0, 4, 0, 0),
            Content = Form(name => !shown.Contains(name), showHeader: true) });
        _parameters = parameters;
        _form.Content = fields;
        RememberPreset(presetId);

        void AddFields(string[] names, Func<bool>? visible = null, bool showHeader = false)
        {
            shown.UnionWith(names);
            var form = Form(names.Contains, showHeader);
            fields.Children.Add(form);
            if (visible == null) return;
            // Collapsing keeps entered values intact. Leave invalid edits visible for correction.
            void Update() => form.Visibility = visible() || HasError(form) || parameters.Validate().Issues.Any(issue => names.Contains(issue.Path))
                ? Visibility.Visible : Visibility.Collapsed;
            Update();
            fields.AddHandler(Selector.SelectionChangedEvent, new SelectionChangedEventHandler((_, _) => Update()), true);
        }

        FrameworkElement Form(Func<string, bool> include, bool showHeader) =>
            ParameterForm(parameters, include, showHeader);

        void AddReference(string label, bool enabled, string initialPath, Action<bool> toggle, Action<string> store)
        {
            var check = new CheckBox { Content = label, IsChecked = enabled, VerticalAlignment = VerticalAlignment.Center };
            check.Checked += (_, _) => toggle(true);
            check.Unchecked += (_, _) => toggle(false);
            fields.Children.Add(new WorkbenchFileRow(label, ImageFilter, path =>
            {
                store(path);
                check.IsChecked = path.Length != 0;
                RefreshPreset();
            }, optional: true, initialPath, check));
        }
    }

    private void TryPreset(Action action)
    {
        try
        {
            _error.Visibility = Visibility.Collapsed;
            action();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _error.Text = error.Message;
            _error.Visibility = Visibility.Visible;
        }
    }

    private void ChoosePreset()
    {
        var dialog = new OpenFileDialog { Filter = PresetFilter, CheckFileExists = true, RestoreDirectory = true };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) LoadPreset(dialog.FileName);
    }

    private void LoadPreset(string path)
    {
        string json = File.ReadAllText(path, Encoding.UTF8);
        var catalog = _editor.ProcessingContext.AlgorithmRuntime.Catalog;
        (string Id, IAlgorithmParameters Parameters) preset = _parameters switch
        {
            GeometricTransformParameters => GeometricTransformPresetSerializer.Deserialize(catalog, json),
            LensDistortionCorrectionParameters => LensDistortionCorrectionPresetSerializer.Deserialize(catalog, json),
            ImageRegistrationParameters => ImageRegistrationPresetSerializer.Deserialize(catalog, json),
            ImagingCorrectionParameters => ImagingCorrectionPresetSerializer.Deserialize(catalog, json),
            _ => throw new InvalidOperationException()
        };
        SetParameters(preset.Parameters, preset.Id);
    }

    private void SavePreset()
    {
        ValidateParameters();
        string? preset = MatchingPreset(AlgorithmJson.ToElement(_parameters));
        if (preset?.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) preset = null;
        var dialog = new SaveFileDialog { Filter = PresetFilter, FileName = $"{preset ?? _fileName}.json",
            AddExtension = true, OverwritePrompt = false, RestoreDirectory = true };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        var catalog = _editor.ProcessingContext.AlgorithmRuntime.Catalog;
        string id = Path.GetFileNameWithoutExtension(dialog.FileName);
        string json = _parameters switch
        {
            GeometricTransformParameters value => GeometricTransformPresetSerializer.Serialize(catalog, id, value),
            LensDistortionCorrectionParameters value => LensDistortionCorrectionPresetSerializer.Serialize(catalog, id, value),
            ImageRegistrationParameters value => ImageRegistrationPresetSerializer.Serialize(catalog, id, value),
            ImagingCorrectionParameters value => ImagingCorrectionPresetSerializer.Serialize(catalog, id, value),
            _ => throw new InvalidOperationException()
        };
        using (var stream = File.Open(dialog.FileName, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var writer = new StreamWriter(stream, new UTF8Encoding(false))) writer.Write(json);
        RememberPreset(id);
    }

    private void RememberPreset(string? id)
    {
        _presetId = id;
        _saved = AlgorithmJson.ToElement(_parameters);
        RefreshPreset();
    }

    private string? MatchingPreset(JsonElement parameters) =>
        _presetId != null && JsonElement.DeepEquals(parameters, _saved) ? _presetId : null;

    private void UpdatePreset(object sender, RoutedEventArgs e) => RefreshPreset();

    private void RefreshPreset()
    {
        string? name = _presetId != null && !HasError(_form) && _parameters.Validate().IsValid
            ? MatchingPreset(AlgorithmJson.ToElement(_parameters)) : null;
        _preset.Text = name ?? Get("(未命名)");
        _preset.ToolTip = _preset.Text;
    }
}
