using ColorVision.Algorithms;
using ColorVision.Core;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.SFR;
using ColorVision.UI;
using System;
using System.ComponentModel;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;

/// <summary>A single invocation. Coordinates belong to the captured image, never to the current zoom level.</summary>
internal sealed record WorkbenchRun(SelectResult? Selection, AnalysisWorkbenchReport Report,
    Action<AlgorithmResult, Func<AlgorithmResult, Window>> Present)
{
    internal RoiRect? Rectangle => Selection is { ShapeType: SelectShapeType.Rectangle } selected ? PixelRectangle(selected) : null;

    internal static RoiRect PixelRectangle(SelectResult selection)
    {
        if (selection.SourceScope is not { HasPixels: true } scope || selection.Rect.IsEmpty ||
            selection.Rect.Width <= 0 || selection.Rect.Height <= 0)
            throw new InvalidOperationException(DisplayText.Get("请在图像内选择有效的区域。"));
        var roi = SfrAnalysisRunner.PixelRoi(selection.Rect, scope);
        // Several native adapters interpret a zero-sized rectangle as a request for the whole image.
        if (roi.Width <= 0 || roi.Height <= 0)
            throw new InvalidOperationException(DisplayText.Get("请在图像内选择有效的区域。"));
        return roi;
    }
}

/// <summary>Document-bound editors with auxiliary images, presets or custom parameter formats.</summary>
internal abstract class WorkbenchToolEditor : StackPanel, IDisposable
{
    internal virtual string? Scope => null;
    internal virtual bool ReplacesImage => false;
    internal virtual bool SupportsRectangle => false;
    internal virtual void ValidateInput() { }
    internal virtual bool TryResetParameters() => false;
    internal static FrameworkElement ParameterForm(object draft, Func<string, bool>? include = null, bool showHeader = false)
    {
        // RGB registration always compares R and B to G. Keep Channel in saved parameters for compatibility.
        if (draft is RgbRegistrationParameters) include ??= name => name != nameof(RgbRegistrationParameters.Channel);
        var fields = include != null || draft is DisplayMetrologyParameters or WhiteFrameChromaticAberrationParameters
            ? new FieldFilter(include) : null;
        return PropertyEditorHelper.GenPropertyEditorControl(draft, metadataProvider: fields, advancedOptions: new PropertyEditorAdvancedOptions(_ => false)
        {
            ShowFirstCategoryHeader = showHeader,
            PropertyLabelWidth = draft is WorkbenchToneEditor ? 96 : draft is BmwSfrRoiSettings ? 125 : 110,
            WrapPropertyLabels = true
        });
    }

    private sealed class FieldFilter(Func<string, bool>? include) : IPropertyEditorMetadataProvider
    {
        public bool IsPropertyManaged(PropertyInfo propertyInfo) => true;
        public bool IsBrowsable(PropertyInfo propertyInfo) => include?.Invoke(propertyInfo.Name) ?? true;
        public Type? GetEditorType(PropertyInfo propertyInfo) => null;
        public string? GetDisplayName(PropertyInfo propertyInfo) => null;
        public string? GetDescription(PropertyInfo propertyInfo) => null;
        public string? GetCategory(PropertyInfo propertyInfo) => propertyInfo.GetCustomAttribute<CategoryAttribute>() is { } category
            ? DisplayText.Get(category.Category) : null;
    }

    internal abstract Task RunAsync(WorkbenchRun run);
    private Window? _details;

    protected Action Details(EditorContext editor, ImageSelectionScope scope, Func<Window> create)
    {
        _details?.Close();
        return () =>
        {
            if (!TransientRoiSelectionSession.IsSourceScopeCurrent(editor.ProcessingContext, scope)) return;
            if (_details != null)
            {
                if (_details.WindowState == WindowState.Minimized) _details.WindowState = WindowState.Normal;
                _details.Activate();
                return;
            }
            // WPF can promote the first created window to MainWindow before it has an owner.
            var owner = AlgorithmAnalysisWindowOwner.From(editor.OwnerWindow).Current;
            Window window = create();
            window.Owner = owner;
            window.Closed += (_, _) => _details = null;
            window.Show();
            _details = window;
        };
    }

    public virtual void Dispose() => _details?.Close();
}
