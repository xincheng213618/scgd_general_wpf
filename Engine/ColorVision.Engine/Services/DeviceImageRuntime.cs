using ColorVision.Engine.Services.Devices.Algorithm;
using ColorVision.Engine.Services.Devices.Calibration;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.ImageEditor.Algorithms;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace ColorVision.Engine.Services;

internal static class DeviceImageRuntime
{
    internal static Lazy<Task> Preparation { get; } = new(ImageAlgorithmPlatform.PrepareAsync);

    // Inspect registration flags only. Accessing Device.View would instantiate a WPF editor.
    internal static bool HasVisibleView(IEnumerable<DeviceService> devices) => devices.Any(device =>
        device is DeviceCamera { ViewRegistration.IsVisible: true }
            or DeviceCalibration { ViewRegistration.IsVisible: true }
            or DeviceAlgorithm { ViewRegistration.IsVisible: true });
}
