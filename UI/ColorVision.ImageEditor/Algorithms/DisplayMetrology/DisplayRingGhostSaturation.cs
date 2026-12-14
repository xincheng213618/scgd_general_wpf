// Author: xincheng
// SPDX-License-Identifier: LicenseRef-ColorVision-Algorithm

using ColorVision.Algorithms;
using OpenCvSharp;
using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Threading;

namespace ColorVision.ImageEditor.Algorithms;

public sealed partial class DisplayMetrologyProvider
{
    // The buffer records storage depth, not ADC depth. Left-aligned 8/10/12/14-bit
    // samples clip at 65280/65472/65520/65532. Keep one 8-bit code width of headroom
    // (less than 0.4% of Gray16 full scale) as a conservative warning threshold;
    // this does not infer effective depth or saturation from image maxima.
    private const ushort RingGhostNearFullScale16 = ushort.MaxValue - byte.MaxValue;

    private static string? GetPrimaryRingSaturationWarning(AlgorithmImageBuffer image, int channel, RotatedRect ellipse,
        RingBand band, double step, CancellationToken token)
    {
        if (image.Format.IsFloatingPoint()) return null;
        int channels = image.Format.Channels(), bytes = image.Format.BytesPerPixel() / channels;
        return CheckRawPrimaryRing(image.Data.Span, image.Width, image.Height, image.Stride, bytes, channels, false,
            channels == 1 ? 0 : channel, 1, ellipse, band.Left * step, band.Right * step, token);
    }

    /// <summary>Checks acquisition codes within the calibrated measurement annulus, in RAW pixel coordinates.</summary>
    public static string? CheckRawPrimaryRing(ReadOnlySpan<byte> raw, int width, int height, int bitsPerChannel,
        int channels, bool planarRgb, RotatedRect ellipse, double innerRadius, double outerRadius, CancellationToken token)
    {
        if (bitsPerChannel is not (8 or 16) || channels is not (1 or 3) || width <= 0 || height <= 0)
            throw new ArgumentException("Unsupported acquisition pixel format or dimensions.");
        int bytes = bitsPerChannel / 8;
        int stride = checked(width * bytes * (planarRgb ? 1 : channels));
        if (raw.Length < checked(width * height * channels * bytes))
            throw new ArgumentException("Acquisition buffer is shorter than its dimensions.", nameof(raw));
        return CheckRawPrimaryRing(raw, width, height, stride, bytes, channels, planarRgb, 0, channels,
            ellipse, innerRadius, outerRadius, token);
    }

    private static string? CheckRawPrimaryRing(ReadOnlySpan<byte> data, int width, int height, int stride, int bytes,
        int channels, bool planar, int firstChannel, int channelsToCheck, RotatedRect ellipse,
        double innerRadial, double outerRadial, CancellationToken token)
    {
        int fullScale = bytes == 1 ? byte.MaxValue : ushort.MaxValue;
        int warningThreshold = bytes == 2 ? RingGhostNearFullScale16 : fullScale;
        int pixelBytes = planar ? bytes : channels * bytes;
        int channelStride = planar ? checked(stride * height) : bytes;
        double angle = ellipse.Angle * Math.PI / 180, cos = Math.Cos(angle), sin = Math.Sin(angle);
        double reference = (ellipse.Size.Width + ellipse.Size.Height) / 4;
        double halfWidth = ellipse.Size.Width / 2, halfHeight = ellipse.Size.Height / 2;
        double ringArea = Math.PI * (outerRadial * outerRadial - innerRadial * innerRadial)
            * (halfWidth * halfHeight) / Math.Max(1e-6, reference * reference);
        // Ignore isolated sensor hot pixels (< 0.05% of primary ring area, minimum 8 pixels).
        int minimumClippedPixels = Math.Max(8, (int)Math.Ceiling(ringArea * 0.0005));
        double extent = Math.Max(halfWidth, halfHeight) * outerRadial / reference + 2;
        int startX = Math.Max(0, (int)(ellipse.Center.X - extent));
        int endX = (int)Math.Ceiling(Math.Min(width, ellipse.Center.X + extent));
        int fullScaleCount = 0, nearFullScaleCount = 0;
        for (int y = Math.Max(0, (int)(ellipse.Center.Y - extent)); y < Math.Min(height, ellipse.Center.Y + extent); y++)
        {
            token.ThrowIfCancellationRequested();
            int rowStart = y * stride + startX * pixelBytes, rowBytes = (endX - startX) * pixelBytes;
            bool rowMayClip = false;
            int planes = planar ? channelsToCheck : 1;
            for (int plane = 0; plane < planes && !rowMayClip; plane++)
            {
                var row = data.Slice(rowStart + plane * channelStride, rowBytes);
                rowMayClip = bytes == 1 ? row.Contains(byte.MaxValue) : !BitConverter.IsLittleEndian
                    || MemoryMarshal.Cast<byte, ushort>(row).ContainsAnyInRange(RingGhostNearFullScale16, ushort.MaxValue);
            }
            if (!rowMayClip) continue;

            for (int x = startX, offset = rowStart + firstChannel * channelStride; x < endX; x++, offset += pixelBytes)
            {
                // Read before DecodeExponent so changing the known signal encoding
                // cannot hide a near-full-scale acquisition value.
                int value = 0;
                for (int ch = 0; ch < channelsToCheck; ch++)
                {
                    int sample = offset + ch * channelStride;
                    int code = bytes == 1 ? data[sample] : BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(sample, 2));
                    value = Math.Max(value, code);
                }
                if (value < warningThreshold) continue;
                double dx = x - ellipse.Center.X, dy = y - ellipse.Center.Y;
                double u = (dx * cos + dy * sin) / halfWidth, v = (-dx * sin + dy * cos) / halfHeight;
                double radial = Math.Sqrt(u * u + v * v) * reference;
                if (radial < innerRadial || radial > outerRadial) continue;
                nearFullScaleCount++;
                if (value >= fullScale && ++fullScaleCount >= minimumClippedPixels)
                    return "主像测量环存在存储满量程像素，亮度比仅供参考。";
            }
        }
        return nearFullScaleCount >= minimumClippedPixels
            ? "主像测量环存在接近 16 位存储满量程的像素（65280～65534），疑似饱和，亮度比仅供参考。"
            : null;
    }
}
