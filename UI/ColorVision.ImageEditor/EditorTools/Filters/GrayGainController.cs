using ColorVision.Common.Utilities;
using ColorVision.ImageEditor.Draw;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ColorVision.ImageEditor.EditorTools.Filters;

public sealed class GrayGainDrawingMenu(ImageProcessingContext context) : IDVContextMenu
{
    public Type ContextType => typeof(IDrawingVisual);

    public IEnumerable<MenuItem> GetContextMenuItems(object obj)
    {
        if (obj is not IDrawingVisual { BaseAttribute: RectangleProperties or CircleProperties } drawing) yield break;
        var gain = context.DisplayEffects.GrayGain;
        var item = new MenuItem { Header = DisplayText.Get("局部灰度增益…"), IsEnabled = context.ImageShow.HasImage };
        item.Click += (_, _) => gain.Edit(drawing);
        yield return item;
        if (!gain.IsActive) yield break;
        var clear = new MenuItem { Header = DisplayText.Get("清除灰度增益") };
        clear.Click += (_, _) => gain.Reset();
        yield return clear;
    }
}

// A gain curve belongs to a single image, not to the shared filter preferences.
internal sealed class GrayGainController(DrawCanvas canvas)
{
    private GrayGainCurve _curve = GrayGainCurve.Identity;
    private IDrawingVisual? _region;
    private GrayGainEffect? _effect;
    private GrayGainWindow? _dialog;

    internal bool IsActive => !_curve.IsIdentity;

    internal void Edit(IDrawingVisual? selection = null)
    {
        if (!canvas.HasImage || _dialog != null) return;
        if (!DisplayShaderFilterEnvironment.Current.CanUseShaderFilter)
        {
            MessageBox.Show(DisplayText.Get("当前环境不支持灰度增益所需的像素着色器。"));
            return;
        }
        IDrawingVisual? target = selection?.BaseAttribute is CircleProperties or RectangleProperties ? selection : _region;
        var saved = _curve;
        var savedRegion = _region;
        var dialog = new GrayGainWindow(saved, target, Apply) { Owner = Window.GetWindow(canvas) };
        _dialog = dialog;
        bool accepted = false;
        try
        {
            accepted = dialog.ShowDialog() == true;
        }
        finally
        {
            // A new source might have closed the dialog and cleared this session.
            if (_dialog == dialog)
            {
                _dialog = null;
                if (!accepted) Apply(saved, savedRegion);
            }
        }
    }

    internal void Apply(GrayGainCurve curve, IDrawingVisual? target)
    {
        if (curve.IsIdentity) target = null;
        if (target is Visual visual && !canvas.ContainsVisual(visual)) return;
        if (_region != target)
        {
            if (_region != null)
            {
                _region.BaseAttribute.PropertyChanged -= GeometryChanged;
                canvas.VisualsChanged -= VisualsChanged;
            }
            _region = target;
            if (_region != null)
            {
                _region.BaseAttribute.PropertyChanged += GeometryChanged;
                canvas.VisualsChanged += VisualsChanged;
            }
        }

        _curve = curve;
        if (curve.IsIdentity)
        {
            canvas.ImageEffect = null;
            _effect = null;
            return;
        }
        _effect ??= new GrayGainEffect();
        _effect.SetCurve(curve);
        RefreshRegion();
    }

    private void GeometryChanged(object? sender, PropertyChangedEventArgs e) => RefreshRegion();

    private void RefreshRegion()
    {
        canvas.ImageEffect = _effect != null && ImageUtils.TryGetImageSize(canvas.Source, out int w, out int h)
            && _effect.SetRegion(_region?.BaseAttribute as RegionProperties, w, h) ? _effect : null;
    }

    private void VisualsChanged(object? sender, VisualChangedEventArgs e)
    {
        if (e.ChangeType == VisualChangeType.Clear || e.ChangeType == VisualChangeType.Remove && e.Visual == _region as Visual)
            Reset();
    }

    internal void Reset()
    {
        var dialog = _dialog;
        _dialog = null;
        dialog?.Close();
        Apply(GrayGainCurve.Identity, null);
    }
}
