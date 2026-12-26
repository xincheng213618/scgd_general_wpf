using ColorVision.ImageEditor.EditorTools.Filters;
using System;
using System.ComponentModel;
using System.Windows.Media.Effects;

namespace ColorVision.ImageEditor.Presentation;

/// <summary>Owns the per-view shader capability independently of toolbar creation and disposal.</summary>
public sealed class ImageShaderPresentation : IDisposable
{
    private readonly ImagePresentation _presentation;
    private DisplayShaderFilterEffect? _effect;
    private Effect? _previousEffect;
    private bool _attached;
    private bool _disposed;
    private ImageView? _view;
    private DisplayShaderFilterOptions? _options;
    private bool _updating;

    internal ImageShaderPresentation(ImagePresentation presentation)
    {
        _presentation = presentation;
        State = new DisplayShaderFilterState();
        State.PropertyChanged += OnStateChanged;
    }

    public DisplayShaderFilterState State { get; }

    internal void BindPreferences(ImageView view)
    {
        _view = view;
        view.ConfigurationCodeChanged += BindOptions;
        BindOptions(view, EventArgs.Empty);
    }

    private void BindOptions(object? sender, EventArgs args)
    {
        if (_options != null) _options.PropertyChanged -= OptionsChanged;
        _options = _view!.Preferences.Profile<DisplayShaderFilterOptions>();
        _options.PropertyChanged += OptionsChanged;
        OptionsChanged(this, new PropertyChangedEventArgs(null));
    }

    private void OptionsChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (_updating) return;
        _updating = true;
        try { State.CopyOptionsFrom(_options!); }
        finally { _updating = false; }
        Apply();
    }

    private void OnStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_updating) return;
        if (e.PropertyName != nameof(State.IsEnabled))
        {
            _updating = true;
            try { _options?.CopyOptionsFrom(State); }
            finally { _updating = false; }
        }
        Apply();
    }

    private void Apply()
    {
        if (_disposed) return;
        if (!State.IsEnabled || !DisplayShaderFilterEnvironment.Current.CanUseShaderFilter)
        {
            Detach();
            return;
        }

        // Edits made while disabled are applied together on first enable or re-enable.
        _effect ??= new DisplayShaderFilterEffect();
        _effect.Apply(State);
        if (!_attached)
        {
            _previousEffect = _presentation.SceneEffect;
            _attached = true;
        }
        // Existing filters affect the complete scene, including annotations and snapshots.
        _presentation.SetSceneEffect(_effect);
    }

    private void Detach()
    {
        if (!_attached) return;
        if (_presentation.SceneEffect == _effect) _presentation.SetSceneEffect(_previousEffect);
        _previousEffect = null;
        _attached = false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_view != null) _view.ConfigurationCodeChanged -= BindOptions;
        if (_options != null) _options.PropertyChanged -= OptionsChanged;
        State.PropertyChanged -= OnStateChanged;
        Detach();
    }
}
