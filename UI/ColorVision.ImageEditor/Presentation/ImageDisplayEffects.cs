using ColorVision.ImageEditor.Abstractions;
using ColorVision.ImageEditor.EditorTools.Filters;
using ColorVision.ImageEditor.Presentation.PseudoColor;
using System;

namespace ColorVision.ImageEditor.Presentation
{
    /// <summary>
    /// Owns the display capabilities of one editor session independently of its tools.
    /// </summary>
    public sealed class ImageDisplayEffects : IDisposable
    {
        private readonly PseudoColorController _pseudoColorController;
        private bool _disposed;

        internal ImageDisplayEffects(ImageProcessingContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            PseudoColor = new PseudoColorState();
            _pseudoColorController = new PseudoColorController(context, PseudoColor);
            _pseudoColorController.RefreshPreview();
            Shader = new ImageShaderPresentation(context.Presentation);
            GrayGain = new GrayGainController(context.ImageShow);
        }

        public PseudoColorState PseudoColor { get; }
        public ImageShaderPresentation Shader { get; }
        internal GrayGainController GrayGain { get; }

        public bool TryCapturePseudoColorRequest(out PseudoColorFrameRequest request)
            => _pseudoColorController.TryCaptureFrameRequest(out request);

        internal void ConfigureForImage() => _pseudoColorController.ConfigureForImage();

        internal void RefreshForSelectedLayer() => _pseudoColorController.OnSelectedLayerChanged();

        internal bool TryRefreshOwnedStaticSelection(int channel) => _pseudoColorController.TryRefreshOwnedStaticSelection(channel);

        internal void RetirePreviewForStreamSelection() => _pseudoColorController.RetirePreviewForStreamSelection();

        internal void Invalidate() => _pseudoColorController.Invalidate();

        internal void ResetForSourceChange()
        {
            GrayGain.Reset();
            _pseudoColorController.Reset();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _pseudoColorController.Dispose();
            PseudoColor.UnbindPreferences();
            Shader.Dispose();
            GrayGain.Reset();
        }
    }
}
