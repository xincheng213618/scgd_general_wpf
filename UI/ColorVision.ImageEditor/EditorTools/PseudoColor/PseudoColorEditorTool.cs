#pragma warning disable CA1816
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ColorVision.Common.MVVM;
using ColorVision.ImageEditor.Presentation;
using ColorVision.ImageEditor.Presentation.PseudoColor;
using ColorVision.ImageEditor.Properties;
using ColorVision.ImageEditor.Settings;
using ColorVision.ImageEditor.Tooling;

namespace ColorVision.ImageEditor.EditorTools.PseudoColor
{
    public class PseudoColorEditorTool : IEditorCustomControlTool, IDisposable
    {
        private readonly EditorContext _context;
        private readonly ImageDisplayEffects _effects;
        private PseudoColorToolControl? _toolControl;

        public PseudoColorEditorTool(EditorContext editorContext)
        {
            _context = editorContext;
            _effects = editorContext.ProcessingContext.DisplayEffects;
        }

        public ToolBarLocal ToolBarLocal => ToolBarLocal.Right;
        public EmptyViewBehavior EmptyViewBehavior => EmptyViewBehavior.Hidden;
        public string? GuidId => nameof(PseudoColorEditorTool);
        public int Order => 40;
        public object? Icon => null;
        public ICommand? Command => null;
        internal PseudoColorState State => _effects.PseudoColor;

        public void ConfigureForImage() => _effects.ConfigureForImage();
        public void Invalidate() => _effects.Invalidate();
        public void Reset() => _effects.ResetForSourceChange();

        public FrameworkElement CreateToolControl()
        {
            if (_toolControl != null) return _toolControl;

            _toolControl = new PseudoColorToolControl
            {
                DataContext = State,
            };
            _toolControl.EffectToggle.ToolTip = SettingsText.PseudoColor;
            _toolControl.EffectToggle.ContextMenu = new ContextMenu
            {
                Items =
                {
                    ImageToolMenu.CreateToggle(SettingsText.PseudoAutoRange, State, nameof(PseudoColorState.IsAutoSetRange)),
                    ImageToolMenu.CreateModeMenu(Resources.ColormapTypes, () => State.ColormapTypes, mode => State.ColormapTypes = mode,
                        mode => mode.ToString()["COLORMAP_".Length..].Replace('_', ' ')),
                    new Separator(),
                    new MenuItem
                    {
                        Header = Resources.ImageView_ContextSettings,
                        Command = new RelayCommand(_ => _context.OpenSettingsWindow(ImageSettingsCategories.PseudoColor))
                    }
                }
            };
            return _toolControl;
        }

        public void Dispose()
        {
            if (_toolControl != null) _toolControl.DataContext = null;
            _toolControl = null;
        }
    }
}
