using OpenCvSharp;
using System;
using System.IO;

namespace Conoscope.Core
{
    internal static class ConoscopeReferenceMatSerializer
    {
        private const int CurrentVersion = 1;

        public static void Save(string filePath, Mat source)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(filePath))!);
            ConoscopeAtomicFile.WriteStream(filePath, stream => Write(stream, source));
        }

        internal static void Write(Stream stream, Mat source)
        {
            if (source.Channels() != 1 || source.Dims != 2)
                throw new ArgumentException(Properties.Resources.InvalidReferencePlane, nameof(source));
            if (source.Type() != MatType.CV_32FC1)
            {
                using Mat converted = new();
                source.ConvertTo(converted, MatType.CV_32FC1);
                WriteMat(stream, converted);
                return;
            }

            WriteMat(stream, source);
        }

        public static unsafe Mat Load(string filePath)
        {
            using FileStream stream = File.OpenRead(filePath);
            using BinaryReader reader = new(stream);

            int version = reader.ReadInt32();
            if (version != CurrentVersion)
            {
                throw new InvalidDataException($"Unsupported reference mat version: {version}");
            }

            int rows = reader.ReadInt32();
            int cols = reader.ReadInt32();
            MatType matType = (MatType)reader.ReadInt32();
            int length = reader.ReadInt32();
            ArgumentOutOfRangeException.ThrowIfNegative(length, "count");

            if (rows <= 0 || cols <= 0 || matType != MatType.CV_32FC1)
                throw new InvalidDataException("Expected a single-channel float reference plane.");

            // Validate before allocating native memory. A v1 reader accepts a larger
            // declared length if EOF follows the complete matrix.
            long pixels = (long)rows * cols;
            long availableLength = Math.Min(length, stream.Length - stream.Position);
            if (pixels > int.MaxValue / sizeof(float) || pixels * sizeof(float) != availableLength)
                throw new InvalidDataException("Reference mat payload length mismatch.");

            int expectedLength = (int)availableLength;
            Mat mat = new(rows, cols, matType);
            try
            {
                void* destination = (void*)mat.Data;
                ArgumentNullException.ThrowIfNull(destination);

                stream.ReadExactly(new Span<byte>(destination, expectedLength));
                return mat;
            }
            catch
            {
                mat.Dispose();
                throw;
            }
        }

        private static unsafe void WriteMat(Stream stream, Mat source)
        {
            int length = checked((int)(source.Total() * source.ElemSize()));
            if (length == 0)
                throw new ArgumentNullException(nameof(source));

            using BinaryWriter writer = new(stream, System.Text.Encoding.UTF8, leaveOpen: true);
            writer.Write(CurrentVersion);
            int rows = source.Rows;
            int cols = source.Cols;
            writer.Write(rows);
            writer.Write(cols);
            writer.Write((int)source.Type());
            writer.Write(length);

            if (source.IsContinuous())
            {
                stream.Write(new ReadOnlySpan<byte>((void*)source.Data, length));
            }
            else
            {
                int rowBytes = checked((int)(cols * source.ElemSize()));
                for (int row = 0; row < rows; row++)
                    stream.Write(new ReadOnlySpan<byte>((void*)source.Ptr(row), rowBytes));
            }
            GC.KeepAlive(source);
        }
    }
}
