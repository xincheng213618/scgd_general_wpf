using ColorVision.Algorithms;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.ImageComparison;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.RoiStatistics;
using ColorVision.ImageEditor.Tooling;
using ColorVision.UI;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using static ColorVision.ImageEditor.DisplayText;

namespace ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;

/// <summary>The secondary input and its parameters form one draft. Paths are local to the current document.</summary>
internal sealed class WorkbenchImageInputEditor : WorkbenchToolEditor
{
    private readonly EditorContext _editor;
    private readonly AlgorithmDescriptor? _descriptor;
    private readonly ContentControl _fields = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private IAlgorithmParameters _parameters;
    private EyeboxScanParameters? _scanDefaults;
    private string[] _files = [];
    private readonly string _prompt;

    internal static WorkbenchImageInputEditor? Create(EditorContext editor, AnalysisAction action)
    {
        if (action.Provider is ImageComparisonContextMenu) return new(editor, null);
        if (action.Provider is AlgorithmsContextMenu menu && menu.GetWorkbenchDescriptor(action.Id) is { } descriptor &&
            (descriptor.Id == DisplayMetrologyIds.Eyebox || descriptor.Id == DisplayMetrologyIds.Binocular))
            return new(editor, descriptor);
        return null;
    }

    private WorkbenchImageInputEditor(EditorContext editor, AlgorithmDescriptor? descriptor)
    {
        _editor = editor;
        _descriptor = descriptor;
        bool scan = descriptor?.Id == DisplayMetrologyIds.Eyebox;
        _parameters = descriptor == null ? new ImageComparisonParameters() : DisplayMetrologyEditorTool.CreateParameters(descriptor);
        _prompt = scan ? Get("选择 Eyebox 扫描清单（行优先排列）")
            : descriptor == null ? Get("选择要与当前图像比较的图像") : Get("当前图像为左眼：选择右眼图像");
        var label = scan ? Get("扫描清单") : descriptor == null ? Get("对比图像") : Get("右眼图像");
        var filter = scan ? "JSON|*.json" : descriptor == null ? Get("图像文件|*.bmp;*.gif;*.ico;*.jpg;*.jpeg;*.png;*.tif;*.tiff;*.webp|所有文件|*.*")
            : Get("图像文件|*.png;*.tif;*.tiff;*.bmp");
        Children.Add(new WorkbenchFileRow(label, filter, SelectFile));
        Children.Add(_fields);
        if (!scan) _fields.Content = ParameterForm(_parameters);
    }

    internal override string? Scope => _descriptor?.Id == DisplayMetrologyIds.Eyebox ? _prompt : null;
    internal override bool SupportsRectangle => _descriptor?.SupportsRectangleRoi == true;

    private void SelectFile(string path)
    {
        if (_descriptor?.Id == DisplayMetrologyIds.Eyebox)
        {
            var manifest = DisplayMetrologyEditorTool.ReadManifest(path);
            _fields.Content = ParameterForm(manifest.Parameters);
            _parameters = manifest.Parameters;
            _scanDefaults = AlgorithmJson.Deserialize<EyeboxScanParameters>(AlgorithmJson.ToElement(manifest.Parameters));
            _files = manifest.Frames;
        }
        else _files = [path];
    }

    internal override bool TryResetParameters()
    {
        if (_descriptor?.Id == DisplayMetrologyIds.Eyebox && _scanDefaults == null) return true;
        _parameters = _scanDefaults != null ? AlgorithmJson.Deserialize<EyeboxScanParameters>(AlgorithmJson.ToElement(_scanDefaults)) :
            _descriptor == null ? new ImageComparisonParameters() : DisplayMetrologyEditorTool.CreateParameters(_descriptor);
        _fields.Content = ParameterForm(_parameters);
        return true;
    }

    internal override void ValidateInput()
    {
        if (_files.Length == 0) throw new InvalidOperationException(_prompt);
        if (_files.FirstOrDefault(path => !File.Exists(path)) is { } missing)
            throw new FileNotFoundException(Format($"找不到文件：{missing}"), missing);
        var validation = _parameters.Validate();
        if (!validation.IsValid) throw new InvalidOperationException(string.Join(Environment.NewLine, validation.Issues.Select(i => i.Message)));
    }

    internal override Task RunAsync(WorkbenchRun run)
    {
        var image = _editor.ProcessingContext;
        if (_parameters is ImageComparisonParameters comparison)
        {
            var selection = run.Selection;
            var roi = selection == null ? null : RoiStatisticsEditorTool.FromSelection(selection, image.ViewBitmapSource as BitmapSource);
            var snapshot = AlgorithmJson.Deserialize<ImageComparisonParameters>(AlgorithmJson.ToElement(comparison));
            return new ImageComparisonEditorTool(image, _editor.DrawEditorContext)
                .ExecuteAsync(_files[0], snapshot, roi, selection?.SourceScope, workbench: run.Present);
        }
        return new DisplayMetrologyEditorTool(image, _editor.DrawEditorContext)
            .ExecuteAsync(_descriptor!, _parameters, run.Selection?.Rect, run.Selection?.SourceScope, run.Present, _files);
    }
}
