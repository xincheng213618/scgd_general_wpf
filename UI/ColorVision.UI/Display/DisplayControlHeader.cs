using System.Windows;
using System.Windows.Controls;

namespace ColorVision.UI;

public sealed class DisplayControlHeader : Border
{
    public DisplayControlHeader()
    {
        SetResourceReference(StyleProperty, "CV.DeviceControl.Header");
    }

}
