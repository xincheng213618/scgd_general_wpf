using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.Devices.Camera.Local;
using cvColorVision;
using FlowEngineLib.Algorithm;
using System.Runtime.InteropServices;

namespace ColorVision.UI.Tests;

public sealed class LocalFrameMirrorTests
{
    [Fact]
    public void ApplyPendingFlipsOnlyPrimaryCieAndIsIdempotent()
    {
        LocalFrameMetadata metadata = new()
        {
            Width = 3,
            Height = 2,
            SourceBpp = 16,
            Channels = 3,
            PrimaryBufferKind = LocalFrameBufferKind.CvCie,
            FlipMode = CVImageFlipMode.Y,
            IsMirrorReady = true
        };
        using LocalFlowFrame frame = LocalFlowFrame.Allocate(metadata, 3 * 2 * 3 * sizeof(short), 3 * 2 * 3 * sizeof(float));
        short[] raw = Enumerable.Range(1, 18).Select(value => (short)value).ToArray();
        float[] cie = Enumerable.Range(1, 18).Select(value => (float)value).ToArray();
        using (LocalFlowFrameLease lease = frame.Acquire())
        {
            Marshal.Copy(raw, 0, lease.RawPointer, raw.Length);
            Marshal.Copy(cie, 0, lease.CiePointer, cie.Length);
        }

        LocalFrameMirrorService.ApplyPending(frame);
        LocalFrameMirrorService.ApplyPending(frame);

        using LocalFlowFrameLease result = frame.Acquire();
        Assert.Equal(raw, ReadInt16(result.RawPointer, raw.Length));
        Assert.Equal(
            new float[]
            {
                3, 2, 1, 6, 5, 4,
                9, 8, 7, 12, 11, 10,
                15, 14, 13, 18, 17, 16
            },
            ReadSingle(result.CiePointer, cie.Length));
        Assert.True(frame.IsFlipApplied);
        Assert.True(frame.IsCieFlipApplied);
        Assert.False(frame.IsRawFlipApplied);
    }

    [Theory]
    [InlineData(CVImageFlipMode.X, 3)]
    [InlineData(CVImageFlipMode.Y, 1)]
    [InlineData(CVImageFlipMode.Y, 3)]
    [InlineData(CVImageFlipMode.XY, 3)]
    public void ApplyPendingFlipsLargeCieBitForBit(CVImageFlipMode flipMode, int planes)
    {
        const int width = 2049;
        int height = planes == 1 ? 8193 : 2731;
        const int rowBytes = width * sizeof(float);
        const short rawSample = 12345;
        LocalFrameMetadata metadata = new()
        {
            Width = width,
            Height = height,
            SourceBpp = 16,
            Channels = planes,
            PrimaryBufferKind = LocalFrameBufferKind.CvCie,
            FlipMode = flipMode,
            IsMirrorReady = true
        };
        using LocalFlowFrame frame = LocalFlowFrame.Allocate(metadata, sizeof(short), rowBytes * height * planes);
        int[] rowBuffer = new int[width];
        using (LocalFlowFrameLease input = frame.Acquire())
        {
            Marshal.WriteInt16(input.RawPointer, rawSample);
            for (int plane = 0; plane < planes; plane++)
            {
                for (int row = 0; row < height; row++)
                {
                    for (int col = 0; col < width; col++) rowBuffer[col] = PixelBits(plane, row, col, height);
                    Marshal.Copy(rowBuffer, 0, input.CiePointer + (plane * height + row) * rowBytes, width);
                }
            }
        }

        LocalFrameMirrorService.ApplyPending(frame);

        using LocalFlowFrameLease result = frame.Acquire();
        Assert.Equal(rawSample, Marshal.ReadInt16(result.RawPointer));
        Assert.True(result.IsCieFlipApplied);
        bool flipRows = flipMode is CVImageFlipMode.X or CVImageFlipMode.XY;
        bool flipColumns = flipMode is CVImageFlipMode.Y or CVImageFlipMode.XY;
        for (int plane = 0; plane < planes; plane++)
        {
            for (int row = 0; row < height; row++)
            {
                Marshal.Copy(result.CiePointer + (plane * height + row) * rowBytes, rowBuffer, 0, width);
                int sourceRow = flipRows ? height - 1 - row : row;
                for (int col = 0; col < width; col++)
                {
                    int sourceColumn = flipColumns ? width - 1 - col : col;
                    int expected = PixelBits(plane, sourceRow, sourceColumn, height);
                    if (rowBuffer[col] != expected) Assert.Equal(expected, rowBuffer[col]);
                }
            }
        }

        static int PixelBits(int plane, int row, int column, int height) => column switch
        {
            0 => int.MinValue, // Negative zero
            1 => 0x7FC00000 + plane * height + row, // NaN with a row-dependent payload
            _ => (plane * height + row) * width + column
        };
    }

    [Theory]
    [InlineData(CVImageFlipMode.X, new short[] { 4, 5, 6, 1, 2, 3 })]
    [InlineData(CVImageFlipMode.Y, new short[] { 3, 2, 1, 6, 5, 4 })]
    [InlineData(CVImageFlipMode.XY, new short[] { 6, 5, 4, 3, 2, 1 })]
    public void ApplyPendingUsesExistingFlipModeSemantics(CVImageFlipMode flipMode, short[] expected)
    {
        LocalFrameMetadata metadata = new()
        {
            Width = 3,
            Height = 2,
            SourceBpp = 16,
            Channels = 1,
            PrimaryBufferKind = LocalFrameBufferKind.CvRaw,
            FlipMode = flipMode,
            IsMirrorReady = true
        };
        using LocalFlowFrame frame = LocalFlowFrame.Allocate(metadata, 3 * 2 * sizeof(short), 0);
        using (LocalFlowFrameLease lease = frame.Acquire())
        {
            Marshal.Copy(new short[] { 1, 2, 3, 4, 5, 6 }, 0, lease.RawPointer, 6);
        }

        LocalFrameMirrorService.ApplyPending(frame);

        using LocalFlowFrameLease result = frame.Acquire();
        Assert.Equal(expected, ReadInt16(result.RawPointer, expected.Length));
        Assert.True(frame.IsRawFlipApplied);
        Assert.False(frame.IsCieFlipApplied);
    }

    [Theory]
    [InlineData(CVImageFlipMode.X)]
    [InlineData(CVImageFlipMode.Y)]
    [InlineData(CVImageFlipMode.XY)]
    public void FlipRawWritesDistinctBandsAndPreservesTrailingBytes(CVImageFlipMode flipMode)
    {
        const int width = 7, height = 9, channels = 3, pixelBytes = channels * sizeof(ushort);
        int length = width * height * pixelBytes + 5;
        byte[] original = Enumerable.Range(0, length).Select(index => (byte)(index * 37 + 13)).ToArray();
        byte[] expected = (byte[])original.Clone();
        for (int row = 0; row < height; row++)
        {
            int sourceRow = flipMode is CVImageFlipMode.X or CVImageFlipMode.XY ? height - 1 - row : row;
            for (int column = 0; column < width; column++)
            {
                int sourceColumn = flipMode is CVImageFlipMode.Y or CVImageFlipMode.XY ? width - 1 - column : column;
                Array.Copy(original, (sourceRow * width + sourceColumn) * pixelBytes,
                    expected, (row * width + column) * pixelBytes, pixelBytes);
            }
        }
        LocalFrameMetadata metadata = new() { Width = width, Height = height, Channels = channels, SourceBpp = 16 };
        using LocalFlowFrame source = LocalFlowFrame.Allocate(metadata, length, 0);
        using LocalFlowFrame destination = LocalFlowFrame.Allocate(metadata, length + 2, 0);
        using LocalFlowFrameLease input = source.Acquire();
        using LocalFlowFrameLease output = destination.Acquire();
        Marshal.Copy(original, 0, input.RawPointer, length);
        Marshal.WriteByte(output.RawPointer, 0, 0xA5);
        Marshal.WriteByte(output.RawPointer, length + 1, 0xA5);

        LocalFrameMirrorService.FlipRaw(input.RawPointer, length, width, height, 16, channels,
            flipMode, output.RawPointer + 1);

        Assert.Equal(original, input.CopyRawToArray());
        byte[] result = output.CopyRawToArray();
        Assert.Equal(expected, result[1..^1]);
        Assert.Equal((byte)0xA5, result[0]);
        Assert.Equal((byte)0xA5, result[^1]);
    }

    [Fact]
    public void ApplyPendingRejectsRawBeforeSpatialCalibration()
    {
        LocalFrameMetadata metadata = new()
        {
            Width = 2,
            Height = 1,
            SourceBpp = 16,
            Channels = 1,
            PrimaryBufferKind = LocalFrameBufferKind.CvRaw,
            FlipMode = CVImageFlipMode.Y,
            IsMirrorReady = false
        };
        using LocalFlowFrame frame = LocalFlowFrame.Allocate(metadata, 2 * sizeof(short), 0);
        using (LocalFlowFrameLease lease = frame.Acquire())
        {
            Marshal.Copy(new short[] { 1, 2 }, 0, lease.RawPointer, 2);
        }

        InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => LocalFrameMirrorService.ApplyPending(frame));

        Assert.Contains("spatial calibration", error.Message, StringComparison.OrdinalIgnoreCase);
        using LocalFlowFrameLease result = frame.Acquire();
        Assert.Equal(new short[] { 1, 2 }, ReadInt16(result.RawPointer, 2));
        Assert.False(frame.IsFlipApplied);
    }

    [Fact]
    public void FlipStateBelongsToFrameStorageInsteadOfReusableMetadata()
    {
        LocalFrameMetadata metadata = new()
        {
            Width = 2,
            Height = 1,
            SourceBpp = 16,
            Channels = 1,
            PrimaryBufferKind = LocalFrameBufferKind.CvRaw,
            FlipMode = CVImageFlipMode.Y,
            IsMirrorReady = true
        };
        using LocalFlowFrame first = LocalFlowFrame.Allocate(metadata, 2 * sizeof(short), 0);
        using LocalFlowFrame second = LocalFlowFrame.Allocate(metadata, 2 * sizeof(short), 0);
        using (LocalFlowFrameLease lease = first.Acquire())
        {
            Marshal.Copy(new short[] { 1, 2 }, 0, lease.RawPointer, 2);
        }
        using (LocalFlowFrameLease lease = second.Acquire())
        {
            Marshal.Copy(new short[] { 3, 4 }, 0, lease.RawPointer, 2);
        }

        LocalFrameMirrorService.ApplyPending(first);

        Assert.True(first.IsFlipApplied);
        Assert.False(second.IsFlipApplied);
        using LocalFlowFrameLease secondResult = second.Acquire();
        Assert.Equal(new short[] { 3, 4 }, ReadInt16(secondResult.RawPointer, 2));
    }

    [Fact]
    public void CalibrationUsesDatabaseExposureFallbackOnlyForAllZeroFileMetadata()
    {
        float[] fallback = { 12.5f, 25, 50 };

        Assert.Equal(fallback, LocalFrameCalibrationService.ResolveExposureForCalibration(new float[] { 0, 0, 0 }, fallback));
        Assert.Equal(new float[] { 10, 20, 30 }, LocalFrameCalibrationService.ResolveExposureForCalibration(new float[] { 10, 20, 30 }, fallback));
        Assert.Equal(new float[] { 0, 20, 30 }, LocalFrameCalibrationService.ResolveExposureForCalibration(new float[] { 0, 20, 30 }, fallback));
    }

    [Fact]
    public void PreparingColorCalibrationKeepsRawAndAddsOnlyCieData()
    {
        LocalFrameMetadata metadata = new()
        {
            Width = 2,
            Height = 1,
            SourceBpp = 16,
            Channels = 3,
            SourceFilePath = "source.cvraw",
            PrimaryBufferKind = LocalFrameBufferKind.CvRaw
        };
        using LocalFlowFrame frame = LocalFlowFrame.Allocate(metadata, 2 * 3 * sizeof(short), 0);
        IntPtr rawPointer;
        using (LocalFlowFrameLease before = frame.Acquire())
        {
            rawPointer = before.RawPointer;
        }

        frame.PrepareForCalibration("color", 2 * 3 * sizeof(float), hasBasicCalibration: false);

        using LocalFlowFrameLease after = frame.Acquire();
        Assert.Equal(rawPointer, after.RawPointer);
        Assert.Equal(2 * 3 * sizeof(short), after.RawLength);
        Assert.NotEqual(IntPtr.Zero, after.CiePointer);
        Assert.Equal(2 * 3 * sizeof(float), after.CieLength);
        Assert.Equal(LocalFrameBufferKind.CvCie, after.Metadata.PrimaryBufferKind);
        Assert.Equal("source.cvraw", after.Metadata.SourceFilePath);
    }

    [Theory]
    [InlineData("prepare")]
    [InlineData("apply")]
    [InlineData("mirror")]
    public void ChangingAForkedCieFrameLeavesTheOtherOwnersPixelsIntact(string operation)
    {
        const int length = 2 * sizeof(float);
        using LocalFlowFrame source = LocalFlowFrame.Allocate(new LocalFrameMetadata
        {
            Width = 2, Height = 1, Channels = 1, SourceBpp = 16, PrimaryBufferKind = LocalFrameBufferKind.CvCie,
            FlipMode = CVImageFlipMode.Y, IsMirrorReady = true,
        }, 0, length);
        using LocalFlowFrameLease original = source.Acquire();
        Marshal.Copy(new float[] { 1, 2 }, 0, original.CiePointer, 2);
        using LocalFlowFrame branch = source.ForkForResult();
        using (LocalFlowFrameLease shared = branch.Acquire())
            Assert.Equal(original.CiePointer, shared.CiePointer);

        switch (operation)
        {
            case "prepare":
                branch.PrepareForCalibration("color", length, hasBasicCalibration: false);
                using (LocalFlowFrameLease prepared = branch.Acquire())
                    Marshal.Copy(new float[] { 2, 1 }, 0, prepared.CiePointer, 2);
                break;
            case "apply":
                branch.ApplyCalibration("color", length, hasBasicCalibration: false, exposure: null, (_, destination) =>
                {
                    Marshal.Copy(new float[] { 2, 1 }, 0, destination, 2);
                    return default;
                });
                break;
            case "mirror":
                LocalFrameMirrorService.ApplyPending(branch);
                Assert.True(branch.IsCieFlipApplied);
                break;
        }

        using LocalFlowFrameLease changed = branch.Acquire();
        Assert.NotEqual(original.CiePointer, changed.CiePointer);
        Assert.Equal(new float[] { 1, 2 }, ReadSingle(original.CiePointer, 2));
        Assert.Equal(new float[] { 2, 1 }, ReadSingle(changed.CiePointer, 2));
        Assert.False(source.IsCieFlipApplied);
    }

    [Fact]
    public void ReleasingTheLastFrameReferencePreventsLateCieAllocation()
    {
        using LocalFlowFrame frame = LocalFlowFrame.Allocate(new LocalFrameMetadata(), 1, 0);
        frame.Dispose();
        Assert.Throws<ObjectDisposedException>(() => frame.ApplyCalibration("color", sizeof(float), false, null, (_, _) => default));
        Assert.False(frame.HasCie);
    }

    [Fact]
    public void InheritedFlipStatePreventsGeneratedCieFromBeingMirroredTwice()
    {
        LocalFrameMetadata metadata = new()
        {
            Width = 3,
            Height = 1,
            SourceBpp = 16,
            Channels = 1,
            PrimaryBufferKind = LocalFrameBufferKind.CvCie,
            FlipMode = CVImageFlipMode.Y,
            IsMirrorReady = true
        };
        using LocalFlowFrame frame = LocalFlowFrame.Allocate(metadata, 0, 3 * sizeof(float));
        float[] alreadyMirrored = new float[] { 3, 2, 1 };
        using (LocalFlowFrameLease lease = frame.Acquire())
        {
            Marshal.Copy(alreadyMirrored, 0, lease.CiePointer, alreadyMirrored.Length);
        }

        frame.MarkPrimaryBufferFlipApplied();
        LocalFrameMirrorService.ApplyPending(frame);

        using LocalFlowFrameLease result = frame.Acquire();
        Assert.Equal(alreadyMirrored, ReadSingle(result.CiePointer, alreadyMirrored.Length));
        Assert.True(frame.IsCieFlipApplied);
    }

    private static short[] ReadInt16(IntPtr pointer, int length)
    {
        short[] result = new short[length];
        Marshal.Copy(pointer, result, 0, result.Length);
        return result;
    }

    private static float[] ReadSingle(IntPtr pointer, int length)
    {
        float[] result = new float[length];
        Marshal.Copy(pointer, result, 0, result.Length);
        return result;
    }
}
