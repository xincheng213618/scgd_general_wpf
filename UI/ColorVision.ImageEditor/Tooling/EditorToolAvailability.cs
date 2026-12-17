using System.Windows;
using System.Windows.Data;

namespace ColorVision.ImageEditor.Tooling;

/// <summary>
/// Only impose a restriction while the canvas is empty. The custom control remains the direct
/// toolbar item, including in overflow. SetCurrentValue on a TwoWay binding would edit its source.
/// </summary>
internal sealed class EditorToolAvailability(FrameworkElement control, EmptyViewBehavior behavior) : DependencyObject
{
    private static readonly DependencyProperty HasImageProperty = DependencyProperty.Register(
        "HasImage", typeof(bool), typeof(EditorToolAvailability),
        new PropertyMetadata(true, (d, e) => ((EditorToolAvailability)d).Update((bool)e.NewValue)));

    private static readonly Binding Disabled = new() { Source = false, Mode = BindingMode.OneWay };
    private static readonly Binding Collapsed = new() { Source = Visibility.Collapsed, Mode = BindingMode.OneWay };
    private BindingBase? _enabled;
    private BindingBase? _visible;

    internal void Attach(Binding hasImage) => BindingOperations.SetBinding(this, HasImageProperty, hasImage);
    internal void Detach() => BindingOperations.ClearBinding(this, HasImageProperty);

    private void Update(bool hasImage)
    {
        Apply(UIElement.IsEnabledProperty, Disabled, hasImage, ref _enabled);
        if (behavior == EmptyViewBehavior.Hidden)
            Apply(UIElement.VisibilityProperty, Collapsed, hasImage, ref _visible);
    }

    private void Apply(DependencyProperty property, Binding restriction, bool hasImage, ref BindingBase? original)
    {
        if (!hasImage)
        {
            original = BindingOperations.GetBindingBase(control, property);
            if (original != null || control.ReadLocalValue(property) == DependencyProperty.UnsetValue)
                control.SetBinding(property, restriction);
            else
                control.SetCurrentValue(property, restriction.Source);
        }
        else
        {
            // A plugin may have installed a different binding after attachment. Never clear it.
            if (BindingOperations.GetBindingBase(control, property) == restriction)
            {
                if (original != null) control.SetBinding(property, original);
                else BindingOperations.ClearBinding(control, property);
            }
            else if (DependencyPropertyHelper.GetValueSource(control, property).IsCurrent)
            {
                control.InvalidateProperty(property);
            }
            original = null;
        }
    }
}
