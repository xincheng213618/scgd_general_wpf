using ColorVision.Engine.Services.Devices.Calibration;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.Devices.PG;
using ColorVision.Engine.Services.Devices.SMU;
using ColorVision.Engine.Services.Devices.Spectrum;
using System;
using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Data;

namespace ColorVision.Engine.Services;

internal sealed class DeviceCardConverter : IMultiValueConverter
{
    private sealed record Palette(string Foreground, string Background);
    private sealed record Card(string Title, string Hint, string Glyph, Palette Colors);

    private static readonly Palette Blue = new("#286AD2", "#EDF5FF");
    private static readonly Palette Teal = new("#087F7A", "#E7F6F3");
    private static readonly Palette Purple = new("#7555B7", "#F3EFFF");
    private static readonly Palette Orange = new("#B46224", "#FFF2E6");

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values is not [PropertyInfo command, string title, string hint]) return DependencyProperty.UnsetValue;

        // Short card labels leave the full command name and description available to tooltips and automation.
        return command.Name switch
        {
            nameof(DeviceService.EditCommand) => new Card(title, hint, "\uE713", Blue),
            nameof(DeviceCamera.OpenPhyCameraMangerCommand) when command.DeclaringType == typeof(DeviceCamera)
                => new Card(EngineLocalization.Get("DeviceCardLinkedCamera"), title, "\uE722", Blue),
            nameof(DeviceCalibration.OpenPhyCameraMangerCommand) => new Card(title, hint, "\uE722", Blue),
            nameof(DeviceCamera.EditPhyCameraConfigCommand)
                => new Card(EngineLocalization.Get("DeviceCardCameraParameters"), EngineLocalization.Get("DeviceCardCameraParametersHint"), "\uE9E9", Teal),
            nameof(DeviceCamera.ReleaseLocalCalibrationCacheCommand)
                => new Card(EngineLocalization.Get("DeviceCardCache"), EngineLocalization.Get("DeviceCardCacheHint"), "\uEDA2", Purple),
            nameof(DeviceCamera.UserCalibrationCommand) => new Card(title, EngineLocalization.Get("DeviceCardCalibrationHint"), "\uE790", Orange),
            nameof(DeviceCalibration.EditCalibrationCommand) => new Card(title, hint, "\uE790", Orange),
            nameof(DeviceSpectrum.OpenLocalSpectrumManagerCommand) => new Card(title, hint, "\uE9D9", Blue),
            nameof(DeviceSpectrum.OpenPhysicalSpectrumManagerCommand) => new Card(title, hint, "\uE772", Teal),
            nameof(DeviceSpectrum.GetSpectrSerialNumberCommand) => new Card(title, hint, "\uE721", Purple),
            nameof(DeviceSpectrum.OpenSpectrumDriverToolCommand) => new Card(title, hint, "\uE90F", Orange),
            nameof(DeviceSpectrum.OpenCalibrationGroupWindowCommand) => new Card(title, hint, "\uE8FD", Blue),
            nameof(DeviceSpectrum.ApplyCalibrationGroupCommand) => new Card(title, hint, "\uE73E", Teal),
            nameof(DeviceSpectrum.OpenSpectrumCorrectionCommand) => new Card(title, hint, "\uE790", Orange),
            nameof(DeviceSpectrum.SelfAdaptionInitDarkCommand) => new Card(title, hint, "\uE708", Purple),
            nameof(DeviceSpectrum.SelfAdaptionInitDarkSettingCommand) or nameof(DeviceSpectrum.EmissionSP100SettingCommand)
                => new Card(title, hint, "\uE9E9", Teal),
            nameof(DeviceSpectrum.OpenSpectrumLogCommand) => new Card(title, hint, "\uE9F9", Blue),
            nameof(DeviceSMU.OpenLocalSmuManagerCommand) => new Card(title, hint, "\uE945", Blue),
            nameof(DevicePG.EditPGTemplateCommand) or nameof(DeviceSMU.EditSMUTemplateCommand) => new Card(title, hint, "\uE8A5", Teal),
            _ => new Card(title, hint, "\uE8B7", Blue)
        };
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
