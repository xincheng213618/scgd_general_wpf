using OpenCvSharp;
using System;
using System.Collections.Generic;

namespace ColorVision.FrameDifferenceDemo;

internal enum DifferenceMode { Off, Rolling, Fixed }

internal sealed record DifferenceSettings(DifferenceMode Mode, int Gap, int Gain, int Threshold, bool Heatmap, int ReferenceId);

// One instance per input stream. All Mats stay on the processing thread.
internal sealed class FrameDifference : IDisposable
{
    private readonly Queue<Mat> _history = new();
    private Mat _gray = new();
    private readonly Mat _delta = new();
    private readonly Mat _colors = new(256, 1, MatType.CV_8UC3);
    private DifferenceSettings? _paletteSettings;
    private DifferenceMode _mode;
    private int _referenceId;

    public bool Render(Mat bgr, Mat output, DifferenceSettings settings)
    {
        if (settings.Mode != _mode || settings.ReferenceId != _referenceId
            || (_history.TryPeek(out Mat? previous) && previous.Size() != bgr.Size()))
        {
            ClearHistory();
            _referenceId = settings.ReferenceId;
            _mode = settings.Mode;
        }
        if (_mode == DifferenceMode.Off) return false;

        Cv2.CvtColor(bgr, _gray, ColorConversionCodes.BGR2GRAY);
        int gap = _mode == DifferenceMode.Fixed ? 1 : Math.Clamp(settings.Gap, 1, 30);
        while (_history.Count > gap) _history.Dequeue().Dispose();
        bool ready = _history.Count == gap;
        if (ready)
        {
            Cv2.Absdiff(_gray, _history.Peek(), _delta);
            if (_paletteSettings != settings) UpdatePalette(settings);
            Cv2.ApplyColorMap(_delta, output, _colors);
        }
        else
        {
            output.Create(bgr.Rows, bgr.Cols, MatType.CV_8UC3);
            output.SetTo(Scalar.All(0));
        }

        if (!ready || _mode == DifferenceMode.Rolling)
        {
            Mat next = ready ? _history.Dequeue() : new Mat();
            _history.Enqueue(_gray);
            _gray = next;
        }
        return ready;
    }

    // Each possible 8-bit difference maps directly to a display pixel in one pass.
    private void UpdatePalette(DifferenceSettings settings)
    {
        ReadOnlySpan<Vec3b> stops = [new(0, 0, 0), new(149, 62, 23), new(214, 201, 27),
            new(183, 244, 118), new(72, 209, 255), new(219, 251, 255)];
        for (int i = 0; i < 256; i++)
        {
            byte value = i <= settings.Threshold ? (byte)0 : (byte)Math.Min(i * settings.Gain, 255);
            int j = Math.Min(value / 51, stops.Length - 2);
            double t = (value - j * 51) / 51.0;
            Vec3b a = stops[j], b = stops[j + 1];
            byte Mix(int x, int y) => (byte)Math.Round(x + (y - x) * t);
            _colors.Set(i, 0, settings.Heatmap
                ? new Vec3b(Mix(a.Item0, b.Item0), Mix(a.Item1, b.Item1), Mix(a.Item2, b.Item2))
                : new Vec3b(value, value, value));
        }
        _paletteSettings = settings;
    }

    private void ClearHistory()
    {
        while (_history.TryDequeue(out Mat? frame)) frame.Dispose();
    }

    public void Dispose()
    {
        ClearHistory();
        _gray.Dispose();
        _delta.Dispose();
        _colors.Dispose();
    }
}
