using ColorVision.Algorithms;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.Presentation;
using OpenCvSharp;
using System;
using System.Threading;
using System.Windows.Media.Imaging;

namespace ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;

/// <summary>Only the transient drawing is reduced. Tone arithmetic uses the original sample depth.</summary>
internal static class WorkbenchTonePreview
{
    internal const int PixelBudget = 1600 * 1000;

    internal static AlgorithmImageBuffer Sample(AlgorithmImageBuffer source)
    {
        double scale = Math.Sqrt(PixelBudget / ((double)source.Width * source.Height));
        int width = Math.Max(1, (int)(source.Width * scale));
        int height = Math.Max(1, (int)(source.Height * scale));
        using var input = AlgorithmImageInterop.BorrowReadOnly(source);
        using var resized = new Mat();
        Cv2.Resize(input.Mat, resized, new Size(width, height), 0, 0, InterpolationFlags.Area);
        return AlgorithmImageInterop.FromMat(resized);
    }

    internal static BitmapSource Render(AlgorithmImageBuffer sample, BasicAdjustmentParameters parameters, CancellationToken token)
    {
        using var input = AlgorithmImageInterop.BorrowReadOnly(sample);
        using var adjusted = new Mat();
        ImageToneProcessor.Adjust(input.Mat, adjusted, parameters, token);
        token.ThrowIfCancellationRequested();
        var proxy = ImageAlgorithmInputFactory.CopyToBitmap(adjusted.Data, checked((int)adjusted.Step()),
            adjusted.Cols, adjusted.Rows, AlgorithmImageInterop.ToImageFormat(adjusted.Type()), 96, 96);
        proxy.Freeze();
        return ImageRenderProxy.TryCreate(proxy) ?? proxy;
    }
}
