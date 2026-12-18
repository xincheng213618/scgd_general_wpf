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
    private int _persistenceOwners;

    internal ImageShaderPresentation(ImagePresentation presentation)
    {
        _presentation = presentation;
        State = new DisplayShaderFilterState();
        State.CopyFrom(DisplayShaderFilterDefaultConfig.Current.State);
        State.PropertyChanged += OnStateChanged;
        Apply();
    }

    public DisplayShaderFilterState State { get; }

    internal bool HasExternalPersistence => _persistenceOwners != 0;

    // A toolbar slot can be replaced while an external owner is still saving this view's state.
    internal void AttachPersistenceOwner() => _persistenceOwners++;
    internal void DetachPersistenceOwner() => _persistenceOwners--;

    internal void RestoreDefaults() => DisplayShaderFilterDefaultConfig.Current.ApplyTo(State);

    internal void SaveAsDefault()
    {
        var defaults = DisplayShaderFilterDefaultConfig.Current;
        defaults.UpdateFrom(State);
        Settings.ImageSettingsPersistence.Save(defaults);
    }

    private void OnStateChanged(object? sender, PropertyChangedEventArgs e) => Apply();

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
        State.PropertyChanged -= OnStateChanged;
        Detach();
    }
}
