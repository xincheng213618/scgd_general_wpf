using System;
using System.Windows;
using System.Windows.Controls;

namespace ColorVision.Engine.Services.Devices;

internal sealed class DeviceCalculationGrid : Grid
{
    public DeviceCalculationGrid()
    {
        HorizontalAlignment = HorizontalAlignment.Left;
    }

    protected override Size MeasureOverride(Size constraint)
    {
        // Below the preferred minimum, shrink the input columns instead of clipping the form.
        double width = Math.Min(constraint.Width, Math.Clamp(constraint.Width * 0.8, 248, 320));
        Size desired = base.MeasureOverride(new Size(width, constraint.Height));
        return new Size(width, desired.Height);
    }
}
