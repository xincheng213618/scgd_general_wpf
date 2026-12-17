using ColorVision.Common.MVVM;
using ColorVision.ImageEditor.Draw.Special;
using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace ColorVision.ImageEditor.Cie
{
    public sealed class CieDiagramEditorTool : IEditorTool, IDisposable
    {
        private readonly EditorContext _context;
        private WindowCIE? _windowCie;
        private EventHandler<ImagePixelSample>? _pixelSampleChangedHandler;

        public CieDiagramEditorTool(EditorContext context)
        {
            _context = context;
            _context.Config.Cleared += Config_Cleared;
            Command = new RelayCommand(_ => OpenCieDiagram());
        }

        public ToolBarLocal ToolBarLocal => ToolBarLocal.Right;
        public bool SupportsEmptyView => true;

        public string? GuidId => EditorToolSlots.CieDiagram;

        public int Order => 0;

        public object? Icon => CreateIcon();

        public ICommand? Command { get; }

        private void OpenCieDiagram()
        {
            if (_windowCie == null)
            {
                _windowCie = new WindowCIE { Owner = Application.Current.GetActiveWindow() };

                _pixelSampleChangedHandler = (_, pixelSample) =>
                {
                    _windowCie?.ChangeSelect(pixelSample);
                };

                _context.MouseInfoProvider.PixelSampleChanged += _pixelSampleChangedHandler;

                _windowCie.Closed += WindowCie_Closed;
            }

            _windowCie.Show();
            _windowCie.Activate();
        }

        private void Config_Cleared(object? sender, EventArgs e)
        {
            Deactivate();
        }

        private void WindowCie_Closed(object? sender, EventArgs e)
        {
            if (_pixelSampleChangedHandler != null)
            {
                _context.MouseInfoProvider.PixelSampleChanged -= _pixelSampleChangedHandler;
            }

            if (_windowCie != null)
            {
                _windowCie.Closed -= WindowCie_Closed;
            }

            _pixelSampleChangedHandler = null;
            _windowCie = null;
        }

        public void Deactivate()
        {
            _windowCie?.Close();
        }

        public void Dispose()
        {
            _context.Config.Cleared -= Config_Cleared;
            Deactivate();
            GC.SuppressFinalize(this);
        }

        public static object CreateIcon()
        {
            var icon = new Canvas
            {
                Width = 17,
                Height = 17,
                Background = Brushes.Transparent,
                ToolTip = Properties.Resources.Cie_Title
            };
            AutomationProperties.SetName(icon, Properties.Resources.Cie_Title);

            var axes = new Path
            {
                Data = Geometry.Parse("M 1.75,2 V 15.25 H 15.5"),
                StrokeThickness = 1.2,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            };
            axes.SetResourceReference(Shape.StrokeProperty, "IconSolidColorBrush");
            icon.Children.Add(axes);
            icon.Children.Add(new Path
            {
                Data = Geometry.Parse("M 4.25,13 C 3.3,9.5 3.8,5 5.5,2.6 C 6.5,1.3 7.8,1.8 9.4,3.7 C 11.2,5.9 13.5,8.2 15.25,9.4 Z"),
                Fill = new LinearGradientBrush
                {
                    StartPoint = new Point(0.25, 0),
                    EndPoint = new Point(0.8, 1),
                    GradientStops =
                    {
                        new GradientStop(Color.FromRgb(67, 173, 110), 0),
                        new GradientStop(Color.FromRgb(72, 155, 197), 0.5),
                        new GradientStop(Color.FromRgb(200, 108, 142), 1)
                    }
                }
            });
            return icon;
        }
    }
}
