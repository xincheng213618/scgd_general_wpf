using ColorVision.ImageEditor.Presentation.PseudoColor;
using ColorVision.UI;
using System;
using System.ComponentModel;

namespace ColorVision.Engine.Services.Devices.Camera;

internal sealed class CameraPseudoColorRangePreference : IDisposable
{
    private readonly PseudoColorState _state;
    private readonly DisplayCameraConfig _config;
    private readonly Action _save;

    public CameraPseudoColorRangePreference(PseudoColorState state, DisplayCameraConfig config, Action? save = null)
    {
        _state = state;
        _config = config;
        _save = save ?? (static () => ConfigHandler.GetInstance().Save<DisplayConfigManager>());

        ApplyPreference();
        _state.PropertyChanged += State_PropertyChanged;
        _config.PropertyChanged += Config_PropertyChanged;
    }

    private void State_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(PseudoColorState.IsAutoSetRange) || _config.PseudoColorAutoRange == _state.IsAutoSetRange)
            return;

        _config.PseudoColorAutoRange = _state.IsAutoSetRange;
        _save();
    }

    private void Config_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DisplayCameraConfig.PseudoColorAutoRange))
            ApplyPreference();
    }

    private void ApplyPreference()
    {
        if (_state.IsAutoSetRange != _config.PseudoColorAutoRange)
            _state.IsAutoSetRange = _config.PseudoColorAutoRange;
    }

    public void Dispose()
    {
        _state.PropertyChanged -= State_PropertyChanged;
        _config.PropertyChanged -= Config_PropertyChanged;
    }
}
