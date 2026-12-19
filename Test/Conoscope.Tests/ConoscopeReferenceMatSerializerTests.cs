using Conoscope.Core;
using OpenCvSharp;
using System.IO;

namespace Conoscope.Tests;

public sealed class ConoscopeReferenceMatSerializerTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SaveWritesOnlyTheRegionPixelsInLegacyFloatFormat(bool convertSource)
    {
        const int rows = 2;
        const int cols = 3;
        float[] values = convertSource
            ? [4, 755, 0, 65535, 70, 10]
            : [4.25f, BitConverter.Int32BitsToSingle(unchecked((int)0x80000000)), float.PositiveInfinity,
               float.NegativeInfinity, BitConverter.Int32BitsToSingle(0x7FC01234), float.Epsilon];
        string file = Path.GetTempFileName();
        try
        {
            using Mat canvas = new(rows + 2, cols + 5, convertSource ? MatType.CV_16UC1 : MatType.CV_32FC1, Scalar.All(120));
            using Mat region = new(canvas, new Rect(2, 1, cols, rows));
            Assert.False(region.IsContinuous());
            for (int row = 0; row < rows; row++)
            {
                for (int col = 0; col < cols; col++)
                {
                    float value = values[row * cols + col];
                    if (convertSource)
                        region.Set(row, col, (ushort)value);
                    else
                        region.Set(row, col, value);
                }
            }

            ConoscopeAtomicFile.WriteStream(file, stream => ConoscopeReferenceMatSerializer.Write(stream, region));

            using var expected = new MemoryStream();
            using (var writer = new BinaryWriter(expected))
            {
                writer.Write(1);
                writer.Write(rows);
                writer.Write(cols);
                writer.Write((int)MatType.CV_32FC1);
                writer.Write(values.Length * sizeof(float));
                foreach (float value in values)
                    writer.Write(value);
            }
            Assert.Equal(expected.ToArray(), File.ReadAllBytes(file));

            using Mat restored = ConoscopeReferenceMatSerializer.Load(file);
            Assert.Equal(MatType.CV_32FC1, restored.Type());
            for (int row = 0; row < rows; row++)
                for (int col = 0; col < cols; col++)
                    Assert.Equal(BitConverter.SingleToInt32Bits(values[row * cols + col]), BitConverter.SingleToInt32Bits(restored.At<float>(row, col)));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Theory]
    [InlineData(12, 16, false)]
    [InlineData(16, 12, false)]
    [InlineData(20, 16, true)]
    [InlineData(16, 20, true)]
    public void LoadPreservesLegacyPayloadLengthRules(int declaredBytes, int fileBytes, bool accepted)
    {
        string file = Path.GetTempFileName();
        try
        {
            using (var writer = new BinaryWriter(File.Create(file)))
            {
                writer.Write(1);
                writer.Write(2);
                writer.Write(2);
                writer.Write((int)MatType.CV_32FC1);
                writer.Write(declaredBytes);
                writer.Write(new byte[fileBytes]);
            }

            if (!accepted)
            {
                Assert.Throws<InvalidDataException>(() => ConoscopeReferenceMatSerializer.Load(file));
                return;
            }

            using Mat restored = ConoscopeReferenceMatSerializer.Load(file);
            Assert.Equal(2, restored.Rows);
            Assert.Equal(2, restored.Cols);
            Assert.Equal(0, restored.At<float>(1, 1));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void RejectingAColorImageLeavesThePreviousPlaneReadable()
    {
        string path = Path.GetTempFileName();
        try
        {
            using var plane = new Mat(2, 2, MatType.CV_32FC1, Scalar.All(3.5));
            ConoscopeAtomicFile.WriteStream(path, stream => ConoscopeReferenceMatSerializer.Write(stream, plane));
            using var rgb = new Mat(2, 2, MatType.CV_8UC3);
            Assert.Throws<ArgumentException>(() => ConoscopeAtomicFile.WriteStream(path, stream => ConoscopeReferenceMatSerializer.Write(stream, rgb)));
            using var restored = ConoscopeReferenceMatSerializer.Load(path);
            Assert.Equal(3.5f, restored.At<float>(0, 0));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void RejectsInvalidReferenceGeometryBeforeNativeAllocation()
    {
        string path = Path.GetTempFileName();
        try
        {
            foreach (var (rows, columns, type) in new[]
            {
                (int.MaxValue, int.MaxValue, MatType.CV_32FC1),
                (0, 3, MatType.CV_32FC1),
                (2, 3, MatType.CV_8UC3)
            })
            {
                using (var writer = new BinaryWriter(File.Create(path)))
                {
                    writer.Write(1);
                    writer.Write(rows);
                    writer.Write(columns);
                    writer.Write((int)type);
                    writer.Write(0);
                }
                Assert.Throws<InvalidDataException>(() => ConoscopeReferenceMatSerializer.Load(path));
            }
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ReferenceStoreOwnsRestoredPlanesAndSkipsInvalidEntries()
    {
        string file = Path.GetTempFileName(), invalid = Path.GetTempFileName();
        try
        {
            using Mat source = Mat.FromArray(new float[,] { { 2.5f, -0f }, { 6.25f, 12.5f } });
            ConoscopeAtomicFile.WriteStream(file, stream => ConoscopeReferenceMatSerializer.Write(stream, source));
            File.WriteAllBytes(invalid, [2, 0, 0, 0]);
            var config = new ConoscopeConfig
            {
                ColorDifferenceReferenceUMatPath = file,
                ContrastBlackReferenceYMatPath = invalid,
                ContrastWhiteReferenceYMatPath = file,
                ContrastWhiteReferenceDisplayName = "white reference"
            };
            using var store = new ConoscopeGlobalReferenceStore(config);

            Mat u = Assert.IsType<Mat>(store.ColorDifferenceReferenceUMat);
            Mat white = Assert.IsType<Mat>(store.GetContrastReferenceYMat(ContrastReferenceKind.White));
            Assert.Null(store.ColorDifferenceReferenceVMat);
            Assert.Null(store.GetContrastReferenceYMat(ContrastReferenceKind.Black));
            Assert.Equal("white reference", store.GetContrastReferenceFileName(ContrastReferenceKind.White));
            Assert.Equal(12.5f, u.At<float>(1, 1));
            Assert.Equal(BitConverter.SingleToInt32Bits(-0f), BitConverter.SingleToInt32Bits(white.At<float>(0, 1)));
            using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None)) { }

            store.Dispose();
            Assert.True(u.IsDisposed);
            Assert.True(white.IsDisposed);
        }
        finally
        {
            File.Delete(file);
            File.Delete(invalid);
        }
    }
}
