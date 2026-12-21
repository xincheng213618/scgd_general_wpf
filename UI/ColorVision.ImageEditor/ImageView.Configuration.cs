using ColorVision.ImageEditor.Settings;
using System;

namespace ColorVision.ImageEditor;

public partial class ImageView
{
    private string? _configurationCode;
    public ImageViewPreferences Preferences { get; } = new();

    /// <summary>A stable group supplied by the host. Without a code, profile changes stay in this view.</summary>
    public string? ConfigurationCode
    {
        get => _configurationCode;
        set
        {
            Dispatcher.VerifyAccess();
            string? code = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            if (_configurationCode == code) return;
            _configurationCode = code;
            RebindPreferences();
            OnPropertyChanged();
        }
    }

    public event EventHandler? ConfigurationCodeChanged;

    private void RebindPreferences()
    {
        Preferences.Rebind(_configurationCode);
        ConfigurationCodeChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ConfigurationsChanged(object? sender, EventArgs args)
    {
        if (!Dispatcher.CheckAccess())
        {
            if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(() => ConfigurationsChanged(sender, args));
            return;
        }
        if (_disposed != 0) return;
        _defaultDisplayConfig.PropertyChanged -= DefaultDisplayConfig_PropertyChanged;
        _defaultDisplayConfig = DefaultImageViewDisplayConfig.Current;
        _defaultDisplayConfig.PropertyChanged += DefaultDisplayConfig_PropertyChanged;
        OnPropertyChanged(nameof(MaxZoom));
        OnPropertyChanged(nameof(MinZoom));
        RebindPreferences();
    }
}
