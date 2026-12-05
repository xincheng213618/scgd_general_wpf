using FlowEngineLib.Algorithm;
using OpenCvSharp;
using System;
using System.Buffers;
using System.Threading.Tasks;

namespace ColorVision.Engine.Services.Devices.Camera.Local
{
    /// <summary>
    /// Applies the workflow image orientation directly to the primary unmanaged
    /// frame buffer. Spatial calibration must run before this transform.
    /// </summary>
    internal static class LocalFrameMirrorService
    {
        private const int ParallelCieMinimumBytes = 64 * 1024 * 1024;

        public static void ApplyPending(LocalFlowFrame frame)
        {
            ArgumentNullException.ThrowIfNull(frame);
            frame.ApplyPendingFlip(FlipPrimaryInPlace);
        }

        public static void FlipPrimaryInPlace(
            LocalFlowFrameLease lease,
            LocalFrameBufferKind bufferKind,
            CVImageFlipMode flipMode)
        {
            ArgumentNullException.ThrowIfNull(lease);
            ValidateFlipMode(flipMode);
            if (flipMode == CVImageFlipMode.None) return;

            if (bufferKind == LocalFrameBufferKind.CvCie)
            {
                if (!lease.HasCie) throw new InvalidOperationException("The primary CIE buffer is missing.");
                int cieChannels = GetCieChannelCount(
                    lease.CieLength,
                    lease.Metadata.Width,
                    lease.Metadata.Height);
                FlipPlanarCie(
                    lease.CiePointer,
                    lease.CieLength,
                    lease.Metadata.Width,
                    lease.Metadata.Height,
                    cieChannels,
                    flipMode);
                return;
            }

            if (!lease.HasRaw) throw new InvalidOperationException("The primary RAW buffer is missing.");
            FlipRaw(
                lease.RawPointer,
                lease.RawLength,
                lease.Metadata.Width,
                lease.Metadata.Height,
                lease.Metadata.SourceBpp,
                lease.Metadata.Channels,
                flipMode);
        }

        internal static unsafe void FlipRaw(
            IntPtr pointer,
            int byteLength,
            int width,
            int height,
            int bitsPerChannel,
            int channels,
            CVImageFlipMode flipMode,
            IntPtr destination = default)
        {
            if (pointer == IntPtr.Zero) throw new ArgumentException("RAW pointer is null.", nameof(pointer));
            if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width), "Image dimensions must be positive.");
            MatType type = (bitsPerChannel, channels) switch
            {
                (8, 1) => MatType.CV_8UC1,
                (8, 3) => MatType.CV_8UC3,
                (16, 1) => MatType.CV_16UC1,
                (16, 3) => MatType.CV_16UC3,
                _ => throw new NotSupportedException($"Mirror supports 8/16-bit, 1/3-channel RAW; actual layout is {bitsPerChannel}-bit, {channels} channels."),
            };
            int requiredLength = checked(width * height * channels * (bitsPerChannel / 8));
            if (byteLength < requiredLength)
            {
                throw new ArgumentException($"RAW buffer is too small: required {requiredLength}, actual {byteLength}.", nameof(byteLength));
            }

            bool copyToDestination = destination != IntPtr.Zero && destination != pointer;
            if (copyToDestination)
            {
                FlipRawBands(pointer, destination, width, height, requiredLength / height, type, flipMode);
            }
            else
            {
                using Mat image = Mat.FromPixelData(height, width, type, pointer);
                Cv2.Flip(image, image, ToOpenCvFlipMode(flipMode));
            }

            if (copyToDestination && byteLength > requiredLength)
            {
                // The image has no row padding. Preserve any bytes after its pixels.
                int tailBytes = byteLength - requiredLength;
                Buffer.MemoryCopy((byte*)pointer + requiredLength, (byte*)destination + requiredLength, tailBytes, tailBytes);
            }
        }

        private static unsafe void FlipRawBands(IntPtr source, IntPtr destination, int width, int height,
            int rowBytes, MatType type, CVImageFlipMode flipMode)
        {
            int workers = Math.Min(Math.Min(4, Environment.ProcessorCount), height);
            OpenCvSharp.FlipMode cvFlip = ToOpenCvFlipMode(flipMode);
            Parallel.For(0, workers, new ParallelOptions { TaskScheduler = TaskScheduler.Default }, worker =>
            {
                int first = (int)((long)worker * height / workers);
                int end = (int)((long)(worker + 1) * height / workers);
                if (flipMode == CVImageFlipMode.X)
                {
                    for (int row = first; row < end; row++)
                    {
                        ReadOnlySpan<byte> input = new((byte*)source + (height - 1 - row) * rowBytes, rowBytes);
                        Span<byte> output = new((byte*)destination + row * rowBytes, rowBytes);
                        input.CopyTo(output);
                    }
                    return;
                }

                // A both-axis flip reverses the band's rows as well as their pixels.
                int sourceRow = flipMode == CVImageFlipMode.XY ? height - end : first;
                int rows = end - first;
                using Mat inputBand = Mat.FromPixelData(rows, width, type, source + sourceRow * rowBytes);
                using Mat outputBand = Mat.FromPixelData(rows, width, type, destination + first * rowBytes);
                Cv2.Flip(inputBand, outputBand, cvFlip);
            });
        }

        internal static void FlipPlanarCie(
            IntPtr pointer,
            int byteLength,
            int width,
            int height,
            int channels,
            CVImageFlipMode flipMode)
        {
            if (pointer == IntPtr.Zero) throw new ArgumentException("CIE pointer is null.", nameof(pointer));
            if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width), "Image dimensions must be positive.");
            if (channels is not (1 or 3)) throw new NotSupportedException($"Mirror supports one- or three-plane CIE; actual planes: {channels}.");
            int rowBytes = checked(width * sizeof(float));
            int planeBytes = checked(rowBytes * height);
            int requiredLength = checked(planeBytes * channels);
            if (byteLength < requiredLength)
            {
                throw new ArgumentException($"CIE buffer is too small: required {requiredLength}, actual {byteLength}.", nameof(byteLength));
            }

            if (flipMode == CVImageFlipMode.X && requiredLength >= ParallelCieMinimumBytes
                && rowBytes is >= 1024 and <= 64 * 1024 && height >= 8 && Environment.ProcessorCount > 1)
            {
                FlipCieRows(pointer, rowBytes, height, channels);
                return;
            }

            if (requiredLength >= ParallelCieMinimumBytes && Environment.ProcessorCount > 1)
            {
                if (flipMode == CVImageFlipMode.XY && channels == 3)
                {
                    ReverseCiePlanes(pointer, planeBytes / sizeof(uint), channels);
                    return;
                }
                if (flipMode == CVImageFlipMode.Y && rowBytes is >= 1024 and <= 64 * 1024 && height >= 8)
                {
                    ReverseCieRows(pointer, width, height, channels);
                    return;
                }
            }

            OpenCvSharp.FlipMode openCvFlipMode = ToOpenCvFlipMode(flipMode);
            for (int channel = 0; channel < channels; channel++)
            {
                using Mat plane = Mat.FromPixelData(height, width, MatType.CV_32FC1, IntPtr.Add(pointer, checked(channel * planeBytes)));
                Cv2.Flip(plane, plane, openCvFlipMode);
            }
        }

        private static unsafe void FlipCieRows(IntPtr pointer, int rowBytes, int height, int channels)
        {
            int planeBytes = rowBytes * height;
            int pairsPerPlane = height / 2;
            int pairs = channels * pairsPerPlane;
            int workers = Math.Min(4, Environment.ProcessorCount);
            Parallel.For(0, workers, new ParallelOptions { TaskScheduler = TaskScheduler.Default }, worker =>
            {
                int begin = (int)((long)worker * pairs / workers);
                int end = (int)((long)(worker + 1) * pairs / workers);
                byte[] rented = ArrayPool<byte>.Shared.Rent(rowBytes);
                try
                {
                    Span<byte> temporary = rented.AsSpan(0, rowBytes);
                    for (int index = begin; index < end; index++)
                    {
                        int plane = Math.DivRem(index, pairsPerPlane, out int row);
                        byte* origin = (byte*)pointer + plane * planeBytes;
                        Span<byte> upper = new(origin + row * rowBytes, rowBytes);
                        Span<byte> lower = new(origin + (height - 1 - row) * rowBytes, rowBytes);
                        upper.CopyTo(temporary);
                        lower.CopyTo(upper);
                        temporary.CopyTo(lower);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            });
        }

        private static unsafe void ReverseCiePlanes(IntPtr pointer, int planeSamples, int channels)
        {
            // Reversing every word in a plane exchanges its rows and columns in one pass.
            Parallel.For(0, channels, new ParallelOptions { TaskScheduler = TaskScheduler.Default }, plane =>
                new Span<uint>((uint*)pointer + plane * planeSamples, planeSamples).Reverse());
        }

        private static unsafe void ReverseCieRows(IntPtr pointer, int width, int height, int channels)
        {
            int rows = height * channels;
            int workers = Math.Min(4, Environment.ProcessorCount);
            Parallel.For(0, workers, new ParallelOptions { TaskScheduler = TaskScheduler.Default }, worker =>
            {
                int first = (int)((long)worker * rows / workers);
                int end = (int)((long)(worker + 1) * rows / workers);
                for (int row = first; row < end; row++)
                    new Span<uint>((uint*)pointer + row * width, width).Reverse();
            });
        }

        private static int GetCieChannelCount(int byteLength, int width, int height)
        {
            int planeBytes = checked(width * height * sizeof(float));
            if (planeBytes == 0 || byteLength % planeBytes != 0)
            {
                throw new ArgumentException($"CIE buffer length {byteLength} does not match {width}x{height} float planes.", nameof(byteLength));
            }
            int channels = byteLength / planeBytes;
            return channels is 1 or 3
                ? channels
                : throw new NotSupportedException($"Mirror supports one- or three-plane CIE; actual planes: {channels}.");
        }

        internal static OpenCvSharp.FlipMode ToOpenCvFlipMode(CVImageFlipMode flipMode)
            => flipMode switch
            {
                CVImageFlipMode.X => OpenCvSharp.FlipMode.X,
                CVImageFlipMode.Y => OpenCvSharp.FlipMode.Y,
                CVImageFlipMode.XY => OpenCvSharp.FlipMode.XY,
                _ => throw new ArgumentOutOfRangeException(nameof(flipMode), flipMode, "Unsupported image mirror mode."),
            };

        public static void ValidateFlipMode(CVImageFlipMode flipMode)
        {
            if (flipMode is not (CVImageFlipMode.None or CVImageFlipMode.X or CVImageFlipMode.Y or CVImageFlipMode.XY))
            {
                throw new ArgumentOutOfRangeException(nameof(flipMode), flipMode, "Unsupported image mirror mode.");
            }
        }
    }
}
