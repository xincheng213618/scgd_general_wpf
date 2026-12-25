using ColorVision.Common.MVVM;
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
        private bool _disposed;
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
            ImageToolMenu.Attach(_toolControl.EffectToggle, () =>
            [
                ImageToolMenu.CreateModeMenu(SettingsText.ChannelMode, () => State.ChannelMode, mode => State.ChannelMode = mode, SettingsText.FilterMode),
                ImageToolMenu.CreateToggle(SettingsText.Invert, State, nameof(DisplayShaderFilterState.Invert)),
                ImageToolMenu.CreateModeMenu(SettingsText.ThresholdMode, () => State.ThresholdMode, mode => State.ThresholdMode = mode, SettingsText.FilterMode),
                ImageToolMenu.CreateModeMenu(SettingsText.PseudoColorMode, () => State.PseudoColorMode, mode => State.PseudoColorMode = mode, SettingsText.FilterMode),
                new Separator(),
                new MenuItem
                {
                    Header = DisplayText.Get("灰度增益曲线…"),
                    Command = new RelayCommand(_ => _context.ProcessingContext.DisplayEffects.GrayGain.Edit(
                        _context.SelectionVisual.PrimarySelectedVisual as IDrawingVisual), _ => _context.DrawCanvas.HasImage)
                },
                new MenuItem { Header = Resources.ImageView_ContextSettings, Command = OpenSettingsCommand }
            ]);
            return _toolControl;
        }

        private void State_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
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
            _disposed = true;
            State.PropertyChanged -= State_PropertyChanged;
            _window?.Close();
            GC.SuppressFinalize(this);
        }
    }
}
