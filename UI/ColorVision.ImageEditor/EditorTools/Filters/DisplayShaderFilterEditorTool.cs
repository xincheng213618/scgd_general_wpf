using ColorVision.Common.MVVM;
using ColorVision.Common.Utilities;
using ColorVision.ImageEditor.Properties;
using ColorVision.ImageEditor.Settings;
using ColorVision.ImageEditor.Tooling;
using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace ColorVision.ImageEditor.EditorTools.Filters
{
    public sealed class DisplayShaderFilterEditorTool : ViewModelBase, IEditorCustomControlTool, IDisposable
    {
        private static bool s_environmentNoticeShown;
        private readonly EditorContext _context;
        private readonly string _saveDebounceKey = $"{nameof(DisplayShaderFilterEditorTool)}_{Guid.NewGuid():N}";
        private DisplayShaderFilterState? _persistenceState;
        private Action? _saveAction;
        private bool _isApplyingPersistenceState;
        private bool _disposed;
        private int _persistenceGeneration;
        private DisplayShaderFilterToolControl? _toolControl;
        private Settings.ImageViewSettingsWindow? _window;

        public DisplayShaderFilterEditorTool(EditorContext context)
        {
            _context = context ?? throw new ArgumentNullException(nameof(context));
            State = context.ProcessingContext.DisplayEffects.Shader.State;
            OpenSettingsCommand = new RelayCommand(_ => OpenSettings());
            State.PropertyChanged += State_PropertyChanged;
            RefreshPixelOverlay();
        }

        public DisplayShaderFilterState State { get; }
        public ICommand OpenSettingsCommand { get; }
        public event EventHandler? StateChanged;
        public bool HasExternalPersistence => _persistenceState != null;

        public void RestoreDefaults() => _context.ProcessingContext.DisplayEffects.Shader.RestoreDefaults();
        public void SaveAsDefault() => _context.ProcessingContext.DisplayEffects.Shader.SaveAsDefault();

        public ToolBarLocal ToolBarLocal => ToolBarLocal.Right;
        public string? GuidId => nameof(DisplayShaderFilterEditorTool);
        public int Order => 35;
        public object? Icon => null;
        public ICommand? Command => null;

        public FrameworkElement CreateToolControl()
        {
            if (_toolControl != null) return _toolControl;

            _toolControl = new DisplayShaderFilterToolControl
            {
                DataContext = this
            };
            _toolControl.EffectToggle.ContextMenu = new ContextMenu
            {
                Items =
                {
                    ImageToolMenu.CreateModeMenu(SettingsText.ChannelMode, () => State.ChannelMode, mode => State.ChannelMode = mode, SettingsText.FilterMode),
                    ImageToolMenu.CreateToggle(SettingsText.Invert, State, nameof(DisplayShaderFilterState.Invert)),
                    ImageToolMenu.CreateModeMenu(SettingsText.ThresholdMode, () => State.ThresholdMode, mode => State.ThresholdMode = mode, SettingsText.FilterMode),
                    ImageToolMenu.CreateModeMenu(SettingsText.PseudoColorMode, () => State.PseudoColorMode, mode => State.PseudoColorMode = mode, SettingsText.FilterMode),
                    new Separator(),
                    new MenuItem { Header = Resources.ImageView_ContextSettings, Command = OpenSettingsCommand }
                }
            };
            return _toolControl;
        }

        private void State_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (!_isApplyingPersistenceState)
            {
                StateChanged?.Invoke(this, EventArgs.Empty);
                ScheduleSavePersistence();
            }

            if (e.PropertyName == nameof(DisplayShaderFilterState.IsEnabled))
            {
                if (State.IsEnabled)
                {
                    ShowEnvironmentNotice(false);
                }

                RefreshPixelOverlay();
            }
        }

        private void RefreshPixelOverlay()
        {
            _context.ImageView.SchedulePixelValueOverlayRefresh();
        }

        public void OpenSettingsWindow()
        {
            if (!DisplayShaderFilterEnvironment.Current.CanUseShaderFilter)
            {
                ShowEnvironmentNotice(true);
                return;
            }

            ShowEnvironmentNotice(false);

            if (_window != null)
            {
                _window.Activate();
                return;
            }

            _window = new Settings.ImageViewSettingsWindow(_context.ImageView, Settings.ImageSettingsCategories.Filters)
            {
                Owner = Application.Current.GetActiveWindow(),
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };
            _window.Closed += (_, _) =>
            {
                _window = null;
            };
            _window.Show();
        }

        private void OpenSettings()
        {
            OpenSettingsWindow();
        }

        public void AttachPersistence(DisplayShaderFilterState state, Action? saveAction)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            DebounceTimer.Cancel(_saveDebounceKey);
            _persistenceGeneration++;
            var target = state ?? DisplayShaderFilterDefaultConfig.Current.State;
            if (_persistenceState == null) _context.ProcessingContext.DisplayEffects.Shader.AttachPersistenceOwner();
            _persistenceState = target;
            _saveAction = saveAction ?? DisplayShaderFilterDefaultConfig.SaveCurrent;
            _isApplyingPersistenceState = true;
            try
            {
                State.CopyFrom(_persistenceState);
                RefreshPixelOverlay();
            }
            finally
            {
                _isApplyingPersistenceState = false;
            }
        }

        private void ScheduleSavePersistence()
        {
            if (_persistenceState == null || _disposed) return;
            int generation = _persistenceGeneration;
            DebounceTimer.AddOrResetTimerDispatcher(_saveDebounceKey, 600, () =>
            {
                if (!_disposed && generation == _persistenceGeneration) Save();
            });
        }

        public void Save()
        {
            if (!_disposed) SavePersistence();
        }

        private void SavePersistence()
        {
            if (_persistenceState == null) return;
            DebounceTimer.Cancel(_saveDebounceKey);
            _persistenceState.CopyFrom(State);
            _saveAction?.Invoke();
        }

        private static void ShowEnvironmentNotice(bool force)
        {
            DisplayShaderFilterEnvironment environment = DisplayShaderFilterEnvironment.Current;
            if (!force && (!environment.ShouldShowNotice || s_environmentNoticeShown))
            {
                return;
            }

            s_environmentNoticeShown = true;
            MessageBox.Show(
                Application.Current.GetActiveWindow(),
                environment.CreateNoticeText(),
                "Shader Filter Environment",
                MessageBoxButton.OK,
                environment.CanUseShaderFilter ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }

        public void Dispose()
        {
            if (_disposed) return;
            // A window close or a save callback can dispose its host again.
            _disposed = true;
            try
            {
                _window?.Close();
                SavePersistence();
            }
            finally
            {
                if (_persistenceState != null) _context.ProcessingContext.DisplayEffects.Shader.DetachPersistenceOwner();
                _persistenceState = null;
                _saveAction = null;
                _persistenceGeneration++;
                DebounceTimer.Cancel(_saveDebounceKey);
                State.PropertyChanged -= State_PropertyChanged;
                GC.SuppressFinalize(this);
            }
        }
    }
}
