using ColorVision.Common.MVVM;
using ColorVision.Engine.Services.POI;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Cie;
using ColorVision.ImageEditor.Draw.Special;
using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;

namespace ColorVision.Engine.Media
{
    internal sealed class CvcieDiagramEditorTool : IDescribedEditorTool, IDisposable
    {
        private readonly EditorContext _context;
        private readonly CvcieProbeUpdates _updates;
        private readonly Func<CvcieMouseProbeOptions> _getProbeSettings;
        private WindowCIE? _windowCie;
        private EventHandler<ImagePixelSample>? _pixelSampleChangedHandler;

        public CvcieDiagramEditorTool(
            EditorContext context,
            Func<PoiMeasurementPoint, CancellationToken, ValueTask<CvcieProbeResult?>> calculatePoi,
            Func<CvcieMouseProbeOptions> getProbeSettings)
        {
            _context = context;
            _updates = new CvcieProbeUpdates(context.ImageView, calculatePoi, RenderSample);
            _getProbeSettings = getProbeSettings;
            Command = new RelayCommand(_ => OpenCieDiagram());
        }

        public ToolBarLocal ToolBarLocal => ToolBarLocal.Right;
        public bool SupportsEmptyView => true;

        public string? GuidId => EditorToolSlots.CieDiagram;
        public EditorToolDescriptor Descriptor { get; } = new("calibrated.cie1931", EditorToolSlots.CieDiagram) { AllowControlReuse = true };

        public int Order => 0;

        public object? Icon => CieDiagramEditorTool.CreateIcon();

        public ICommand? Command { get; }

        private void OpenCieDiagram()
        {
            if (_windowCie == null)
            {
                _windowCie = new WindowCIE { Owner = Application.Current.GetActiveWindow() };

                _pixelSampleChangedHandler = (_, pixelSample) => _updates.Update(pixelSample,
                    _getProbeSettings().CreateMeasurementPoint(pixelSample.PixelX, pixelSample.PixelY));

                _context.MouseInfoProvider.PixelSampleChanged += _pixelSampleChangedHandler;

                _windowCie.Closed += (_, _) =>
                {
                    _updates.Reset();
                    if (_pixelSampleChangedHandler != null)
                    {
                        _context.MouseInfoProvider.PixelSampleChanged -= _pixelSampleChangedHandler;
                    }
                    _pixelSampleChangedHandler = null;
                    _windowCie = null;
                };
            }

            _windowCie.Show();
            _windowCie.Activate();
        }

        private void RenderSample(ImagePixelSample pixelSample, PoiMeasurementPoint point, CvcieProbeResult result)
        {
            (int channels, PoiMeasurementResult measurement) = result;
            if (channels != 3)
            {
                _windowCie?.SetSelectedMarker(null);
                return;
            }

            _windowCie?.ChangeSelect(new CieXyz(measurement.X, measurement.Y, measurement.Z),
                $"POI ({pixelSample.PixelX}, {pixelSample.PixelY})", "CVCIE 原始 XYZ / POI");
        }

        public void Deactivate()
        {
            _windowCie?.Close();
        }

        public void Dispose()
        {
            Deactivate();
            GC.SuppressFinalize(this);
        }
    }
}
