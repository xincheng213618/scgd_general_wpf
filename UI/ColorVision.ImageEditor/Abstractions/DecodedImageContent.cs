using ColorVision.Algorithms;
using ColorVision.ImageEditor.Tif;
using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;

namespace ColorVision.ImageEditor.Abstractions
{
    /// <summary>The lossless decoded samples, independently of any normalized display proxy.</summary>
    public sealed record DecodedImageContent(BitmapSource Pixels, ColorVisionTiffParameters? Parameters, string FilePath)
    {
        internal BitmapSource? IndependentPixelSnapshot { get; init; }

        /// <summary>The decoder owns these immutable samples independently of the input stream.</summary>
        public bool HasIndependentPixelSnapshot => ReferenceEquals(Pixels, IndependentPixelSnapshot);
    }

    public interface IImageContentProvider
    {
        Task<IImageContentCapability?> PrepareAsync(EditorContext context, DecodedImageContent content, CancellationToken cancellationToken);
    }

    /// <summary>Supplies the original calibrated Y samples independently of this document's display layer.</summary>
    public interface IImageLuminanceSource
    {
        ValueTask<AlgorithmImageBuffer?> AcquireLuminanceAsync(double dpiX, double dpiY, CancellationToken cancellationToken);
        /// <summary>Checks the primary band against the same capture's sensor samples, when available.</summary>
        ValueTask<AlgorithmResult> CheckRingGhostSaturationAsync(AlgorithmResult result, CancellationToken cancellationToken);
    }

    public interface IImageContentCapability : IDisposable, IImageOpenEditorToolProvider, IImageOpenEditorToolLifecycle
    {
        /// <summary>Called after publication of the initial display source.</summary>
        void Activate();

        /// <summary>Synchronously detach this activation's resources. The returned cleanup may wait for readers
        /// and runs outside the document ownership lock. Reusable providers must capture only the retiring activation.</summary>
        Action DetachForRetirement(long contentVersion) => Dispose;
    }
}
