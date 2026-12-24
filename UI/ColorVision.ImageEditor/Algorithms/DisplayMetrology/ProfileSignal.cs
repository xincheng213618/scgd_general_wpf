// SPDX-License-Identifier: LicenseRef-ColorVision-Algorithm

using ColorVision.Algorithms;
using OpenCvSharp;
using System;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Threading;
using System.Threading.Tasks;

namespace ColorVision.ImageEditor.Algorithms;

public sealed partial class DisplayMetrologyProvider
{
    // Read the original G/gray plane or calibrated Y directly for line and block profiles.
    // Integer frames can be pooled for line localization before conversion.
    private sealed class ProfileSignal
    {
        private readonly AlgorithmImageBuffer _image;
        private readonly int _stride, _channels, _channel, _bytes;
        private readonly float[]? _decoded, _lookup;
        private readonly int _width;
        public bool IsLuminance { get; }

        public ProfileSignal(AlgorithmImageBuffer image, bool calibrated, Rect search, CancellationToken token)
        {
            _image = image;
            _channels = image.Format.Channels();
            _channel = _channels == 1 ? 0 : 1;
            _width = image.Width;
            _stride = image.Stride;
            _bytes = image.Format.BitsPerChannel() / 8;
            IsLuminance = calibrated;
            if (calibrated)
            {
                if (image.Format != AlgorithmImageFormat.Gray32Float)
                    throw new MeasurementException("invalid_luminance_input", "校准亮度输入需要单平面 32 位浮点 Y。");
                ValidateLuminance(token);
                return;
            }
            // Retain whole-frame finite-value and opacity validation even for a small search ROI.
            if (_channels == 4 || image.Format.IsFloatingPoint() || !BitConverter.IsLittleEndian)
                _decoded = ReadSignal(new(image), _channel, 1, token);
            else
                _lookup = CreateIntegerSignalDecoder(image.Format, 1, search.Width * search.Height);
        }

        private ReadOnlySpan<float> YRow(int y) =>
            MemoryMarshal.Cast<byte, float>(_image.Data.Span.Slice(y * _stride, _width * sizeof(float)));

        private void ValidateLuminance(CancellationToken token)
        {
            var limit = new Vector<float>(float.MaxValue);
            for (int y = 0; y < _image.Height; y++)
            {
                token.ThrowIfCancellationRequested();
                var row = YRow(y);
                int x = 0;
                for (; x <= row.Length - Vector<float>.Count; x += Vector<float>.Count)
                    if (!Vector.LessThanOrEqualAll(Vector.Abs(new Vector<float>(row[x..])), limit)) break;
                for (; x < row.Length; x++)
                    if (!float.IsFinite(row[x])) throw new MeasurementException("invalid_signal", $"像素 ({x},{y}) 的校正亮度 Y 非有限。");
            }
        }

        private bool UseRgb48 => _channels == 3 && _bytes == 2 && Sse41.IsSupported && Ssse3.IsSupported;

        private float Decode(int code) => _lookup != null ? _lookup[code]
            : (float)(code / (_bytes == 1 ? 255.0 : 65535.0));

        public double CodeInterval(double level)
        {
            if (_bytes == 4) return 0;
            int max = _bytes == 1 ? 255 : 65535;
            int code = Math.Min(max - 1, (int)(max * Math.Clamp(level, 0, 1)));
            return Decode(code + 1) - Decode(code);
        }

        public float At(int x, int y)
        {
            if (IsLuminance) return YRow(y)[x];
            if (_decoded != null) return _decoded[y * _width + x];
            int offset = y * _stride + (x * _channels + _channel) * _bytes;
            var data = _image.Data.Span;
            return Decode(_bytes == 1 ? data[offset] : BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]));
        }

        public float[] Pool(Rect search, int step, int width, int height, CancellationToken token)
        {
            var locator = new float[width * height];
            if (IsLuminance) Array.Fill(locator, float.NegativeInfinity);
            // Split only on complete output rows. A partial last tile and every input
            // column belong to exactly one worker, even when the ROI starts off-grid.
            int workers = Math.Min(4, Math.Min(Environment.ProcessorCount,
                Math.Min(height, (int)((long)search.Width * search.Height / (4 * 1024 * 1024)))));
            if (workers <= 1)
                PoolRows(search, step, width, locator, 0, search.Height, token);
            else
                Parallel.For(0, workers, new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = workers },
                    i => PoolRows(search, step, width, locator, height * i / workers * step,
                        Math.Min(search.Height, height * (i + 1) / workers * step), token));
            return locator;
        }

        private void PoolRows(Rect search, int step, int width, float[] locator, int first, int endRow, CancellationToken token)
        {
            var data = _image.Data.Span;
            var rgb48 = UseRgb48 ? new Rgb48TargetTile(new(_image), _channel, search) : default;
            var maxima = new ushort[search.Width];
            for (int y = first; y < endRow; y++)
            {
                token.ThrowIfCancellationRequested();
                int row = search.Top + y, dst = y / step * width;
                if (IsLuminance || _decoded != null)
                {
                    ReadOnlySpan<float> samples = IsLuminance ? YRow(row) : _decoded.AsSpan(row * _width, _width);
                    for (int i = 0, x = search.Left; i < width; i++)
                    {
                        int end = Math.Min(x + step, search.Right);
                        float peak = locator[dst + i];
                        for (; x < end; x++) peak = Math.Max(peak, samples[x]);
                        locator[dst + i] = peak;
                    }
                    continue;
                }

                if (UseRgb48) rgb48.AccumulateColumnMaxima(y, maxima);
                else
                {
                    var bytes = data.Slice(row * _stride + search.Left * _channels * _bytes, search.Width * _channels * _bytes);
                    if (_bytes == 1)
                    {
                        for (int x = 0, pos = _channel; x < maxima.Length; x++, pos += _channels)
                            maxima[x] = Math.Max(maxima[x], (ushort)bytes[pos]);
                    }
                    else
                    {
                        var words = MemoryMarshal.Cast<byte, ushort>(bytes);
                        for (int x = 0, pos = _channel; x < maxima.Length; x++, pos += _channels)
                            maxima[x] = Math.Max(maxima[x], words[pos]);
                    }
                }
                if ((y + 1) % step != 0 && y + 1 != search.Height) continue;
                for (int i = 0, x = 0; i < width; i++)
                {
                    int end = Math.Min(x + step, search.Width);
                    int peak = maxima[x++];
                    for (; x < end; x++) peak = Math.Max(peak, maxima[x]);
                    locator[dst + i] = Decode(peak);
                }
                Array.Clear(maxima);
            }
        }
    }
}
