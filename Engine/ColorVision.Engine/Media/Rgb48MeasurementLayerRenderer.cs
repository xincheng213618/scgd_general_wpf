using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.Engine.Media;

/// <summary>Renders an owned packed RGB48 snapshot without constructing a RAW or floating-point frame.</summary>
internal static class Rgb48MeasurementLayerRenderer
{
    private const int BytesPerPixel = 3 * sizeof(ushort);
    private const int StripeBytes = 512 * 1024;
    private const double SafeFactor = float.MaxValue / (4.0 * ushort.MaxValue);
    private static readonly Vector512<byte> RedIndices = ChannelIndices(0);
    private static readonly Vector512<byte> GreenIndices = ChannelIndices(1);
    private static readonly Vector512<byte> BlueIndices = ChannelIndices(2);

    internal static bool IsSupported => Avx512F.IsSupported && Avx512Vbmi.IsSupported && Avx2.IsSupported;

    internal static unsafe WriteableBitmap? TryRender(BitmapSource source, (double Red, double Green, double Blue) factors, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int width = source.PixelWidth, height = source.PixelHeight;
        // The full renderer reports non-finite samples with their pixel index.
        if (width > StripeBytes / BytesPerPixel || !(Math.Abs(factors.Red) <= SafeFactor)
            || !(Math.Abs(factors.Green) <= SafeFactor) || !(Math.Abs(factors.Blue) <= SafeFactor))
            return null;

        int sourceStride = width * BytesPerPixel;
        int rowsPerStripe = Math.Min(height, StripeBytes / sourceStride);
        int stripes = (height - 1) / rowsPerStripe + 1;
        int workers = Math.Min(Math.Min(16, Math.Max(1, Environment.ProcessorCount / 2)), stripes);
        var ranges = new (float Minimum, float Maximum)[workers];
        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = workers,
            CancellationToken = token,
            TaskScheduler = TaskScheduler.Default,
        };
        RunPass(IntPtr.Zero, 0, 0, 0);

        double minimum = double.PositiveInfinity, maximum = double.NegativeInfinity;
        foreach (var range in ranges)
        {
            minimum = Math.Min(minimum, range.Minimum);
            maximum = Math.Max(maximum, range.Maximum);
        }

        return MediaHelper.CreateFrozenDisplayBitmap(width, height, PixelFormats.Gray8,
            (target, stride) => RunPass(target, stride, minimum, maximum - minimum), token);

        void RunPass(IntPtr destination, int destinationStride, double low, double span)
        {
            bool findRange = destination == IntPtr.Zero;
            Parallel.For(0, workers, options, worker =>
            {
                int first = (int)((long)stripes * worker / workers);
                int end = (int)((long)stripes * (worker + 1) / workers);
                if (!findRange && span == 0)
                {
                    for (int stripe = first; stripe < end; stripe++)
                    {
                        token.ThrowIfCancellationRequested();
                        int top = stripe * rowsPerStripe;
                        int rows = Math.Min(rowsPerStripe, height - top);
                        for (int row = 0; row < rows; row++)
                            new Span<byte>((byte*)destination + (long)(top + row) * destinationStride, width).Clear();
                    }
                    return;
                }

                float localMinimum = float.PositiveInfinity, localMaximum = float.NegativeInfinity;
                byte[] scratch = ArrayPool<byte>.Shared.Rent(rowsPerStripe * sourceStride);
                try
                {
                    fixed (byte* packed = scratch)
                    {
                        for (int stripe = first; stripe < end; stripe++)
                        {
                            token.ThrowIfCancellationRequested();
                            int top = stripe * rowsPerStripe;
                            int rows = Math.Min(rowsPerStripe, height - top);
                            source.CopyPixels(new Int32Rect(0, top, width, rows), (IntPtr)packed, rows * sourceStride, sourceStride);
                            if (findRange || destinationStride == width)
                            {
                                byte* target = findRange ? null : (byte*)destination + (long)top * destinationStride;
                                var range = ProcessSamples((ushort*)packed, width * rows, target, factors, low, span);
                                localMinimum = Math.Min(localMinimum, range.Minimum);
                                localMaximum = Math.Max(localMaximum, range.Maximum);
                            }
                            else
                            {
                                for (int row = 0; row < rows; row++)
                                    ProcessSamples((ushort*)(packed + row * sourceStride), width,
                                        (byte*)destination + (long)(top + row) * destinationStride, factors, low, span);
                            }
                        }
                    }
                }
                finally { ArrayPool<byte>.Shared.Return(scratch); }

                if (findRange) ranges[worker] = (localMinimum, localMaximum);
            });
        }
    }

    private static Vector512<byte> ChannelIndices(int channel)
    {
        Span<byte> indices = stackalloc byte[Vector512<byte>.Count];
        for (int pixel = 0; pixel < 16; pixel++)
        {
            indices[2 * pixel] = (byte)(pixel * BytesPerPixel + channel * sizeof(ushort));
            indices[2 * pixel + 1] = (byte)(indices[2 * pixel] + 1);
        }
        indices[32..].Clear();
        return Vector512.LoadUnsafe(ref MemoryMarshal.GetReference(indices));
    }

    private static unsafe (float Minimum, float Maximum) ProcessSamples(ushort* pixels, int count, byte* destination,
        (double Red, double Green, double Blue) factors, double low, double range)
    {
        var r = Vector512.Create(factors.Red);
        var g = Vector512.Create(factors.Green);
        var b = Vector512.Create(factors.Blue);
        var minimum = Vector512.Create(low);
        var span = Vector512.Create(range);
        var vectorMinimum = Vector256.Create(float.PositiveInfinity);
        var vectorMaximum = Vector256.Create(float.NegativeInfinity);
        int index = 0;
        for (; index <= count - 16; index += 16, pixels += 48)
        {
            // Two exact loads cover sixteen RGB48 pixels. Permute the bytes of each channel into matching lanes.
            Vector512<byte> first = Avx512F.LoadVector512((byte*)pixels);
            Vector512<byte> last = Vector512.Create(Avx.LoadVector256((byte*)(pixels + 32)), Vector256<byte>.Zero);
            var red = Avx512Vbmi.PermuteVar64x8x2(first, RedIndices, last).GetLower().AsUInt16();
            var green = Avx512Vbmi.PermuteVar64x8x2(first, GreenIndices, last).GetLower().AsUInt16();
            var blue = Avx512Vbmi.PermuteVar64x8x2(first, BlueIndices, last).GetLower().AsUInt16();
            Vector256<float> lower = EvaluateMatrix(red.GetLower(), green.GetLower(), blue.GetLower(), r, g, b);
            Vector256<float> upper = EvaluateMatrix(red.GetUpper(), green.GetUpper(), blue.GetUpper(), r, g, b);
            if (destination == null)
            {
                vectorMinimum = Avx.Min(vectorMinimum, Avx.Min(lower, upper));
                vectorMaximum = Avx.Max(vectorMaximum, Avx.Max(lower, upper));
            }
            else
            {
                StoreGray(lower, destination + index, minimum, span);
                StoreGray(upper, destination + index + 8, minimum, span);
            }
        }

        float min = float.PositiveInfinity, max = float.NegativeInfinity;
        if (destination == null)
            for (int lane = 0; lane < Vector256<float>.Count; lane++)
            {
                min = Math.Min(min, vectorMinimum.GetElement(lane));
                max = Math.Max(max, vectorMaximum.GetElement(lane));
            }

        for (; index < count; index++, pixels += 3)
        {
            float value = (float)((factors.Red * pixels[0] + factors.Green * pixels[1]) + factors.Blue * pixels[2]);
            if (destination == null)
            {
                min = Math.Min(min, value);
                max = Math.Max(max, value);
            }
            else destination[index] = (byte)Math.Round(Math.Clamp((value - low) / range, 0, 1) * 255);
        }
        return (min, max);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> EvaluateMatrix(Vector128<ushort> red, Vector128<ushort> green, Vector128<ushort> blue,
        Vector512<double> r, Vector512<double> g, Vector512<double> b)
    {
        // Match the native matrix's binary64 products, left-to-right addition and single binary32 rounding.
        Vector512<double> redTerm = Avx512F.Multiply(r, Avx512F.ConvertToVector512Double(Avx2.ConvertToVector256Int32(red)));
        Vector512<double> greenTerm = Avx512F.Multiply(g, Avx512F.ConvertToVector512Double(Avx2.ConvertToVector256Int32(green)));
        Vector512<double> blueTerm = Avx512F.Multiply(b, Avx512F.ConvertToVector512Double(Avx2.ConvertToVector256Int32(blue)));
        return Avx512F.ConvertToVector256Single(Avx512F.Add(Avx512F.Add(redTerm, greenTerm), blueTerm));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void StoreGray(Vector256<float> values, byte* target, Vector512<double> minimum, Vector512<double> range)
    {
        Vector512<double> normalized = (Avx512F.ConvertToVector512Double(values) - minimum) / range;
        var clamped = Avx512F.Max(Vector512<double>.Zero, Avx512F.Min(normalized, Vector512.Create(1d)));
        var rounded = Avx512F.ConvertToVector256Int32WithTruncation(Avx512F.RoundScale(clamped * Vector512.Create(255d), 0));
        var shorts = Sse2.PackSignedSaturate(rounded.GetLower(), rounded.GetUpper());
        Unsafe.WriteUnaligned(target, Sse2.PackUnsignedSaturate(shorts, Vector128<short>.Zero).AsUInt64().ToScalar());
    }
}
