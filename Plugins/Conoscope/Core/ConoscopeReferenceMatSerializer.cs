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
            Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);

            if (source.Type() != MatType.CV_32FC1)
            {
                using Mat converted = new();
                source.ConvertTo(converted, MatType.CV_32FC1);
                WriteMat(filePath, converted);
                return;
            }

            WriteMat(filePath, source);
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

            Mat mat = new(rows, cols, matType);
            try
            {
                int expectedLength = checked((int)(mat.Total() * mat.ElemSize()));
                // A v1 reader accepts a larger declared length if EOF follows the complete matrix.
                long availableLength = Math.Min(length, stream.Length - stream.Position);
                if (availableLength != expectedLength)
                {
                    throw new InvalidDataException($"Reference mat payload length mismatch. Expected {expectedLength}, actual {availableLength}.");
                }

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

        private static unsafe void WriteMat(string filePath, Mat source)
        {
            int length = checked((int)(source.Total() * source.ElemSize()));
            if (length == 0)
                throw new ArgumentNullException(nameof(source));

            using FileStream stream = File.Create(filePath);
            using BinaryWriter writer = new(stream);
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
