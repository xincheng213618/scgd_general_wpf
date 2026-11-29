using ColorVision.Engine.Services.PhyCameras.Calibration.Creation;
using ColorVision.Engine.Services.PhyCameras.Calibration.Editing;
using ColorVision.Engine.Services.Types;
using ColorVision.UI.Authorizations;
using cvColorVision;
using System.IO;
using System.Numerics;

namespace ColorVision.UI.Tests;

[Collection(AuthorizationStateTestGroup.CollectionName)]
public sealed class CalibrationBinaryDocumentTests : IDisposable
{
    private readonly Authorization previousAuthorization = Authorization.Instance;
    public CalibrationBinaryDocumentTests() => Authorization.Instance = new Authorization { PermissionMode = PermissionMode.Administrator };
    public void Dispose() => Authorization.Instance = previousAuthorization;

    [Theory]
    [InlineData(ServiceTypes.DSNU, CalibrationType.DSNU)]
    [InlineData(ServiceTypes.Uniformity, CalibrationType.Uniformity)]
    public void GeneratedV1MapsReadWithMatchingDimensionsAndExactRoundTrip(ServiceTypes service, CalibrationType native)
    {
        using var stream = new MemoryStream();
        CalibrationMapCreation.WriteMap(stream, new(2, 2, 16, 3, Enumerable.Range(1, 12).Select(i => (double)i).ToArray(), 1), native, 1);
        byte[] bytes = stream.ToArray();
        var document = CalibrationBinaryDocument.Parse(service, bytes);
        Assert.Equal(1, document.Version); Assert.Equal(2u, document.Width); Assert.Equal(2u, document.Height);
        Assert.Equal(3u, document.Channels); Assert.Equal(16u, document.SourceBits); Assert.Equal(12, document.ValueCount);
        Assert.Equal(bytes, document.BuildBytes());
        Assert.Throws<InvalidOperationException>(() => document.SetValue(0, 4));
    }

    [Fact]
    public void LegacyMapAndLinearTablePreserveTheirOriginalFormat()
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(2u); writer.Write(3u);
        foreach (ushort value in new ushort[] { 0, 1, 2, 3, 4, 65535 }) writer.Write(value);
        var map = CalibrationBinaryDocument.Parse(ServiceTypes.DSNU, stream.ToArray());
        Assert.Equal(0, map.Version); Assert.Equal(65535, map.Maximum); Assert.Equal(stream.ToArray(), map.BuildBytes());
        stream.SetLength(0); stream.Position = 0;
        writer.Write(4u); foreach (float value in new[] { -1f, 0, 1, 2 }) writer.Write(value);
        byte[] original = stream.ToArray();
        var linear = CalibrationBinaryDocument.Parse(ServiceTypes.LineArity, original);
        linear.SetValue(2, -3.5f);
        byte[] saved = linear.BuildBytes();
        Assert.Equal(original.AsSpan(0, 12).ToArray(), saved.AsSpan(0, 12).ToArray());
        Assert.Equal(-3.5f, CalibrationBinaryDocument.Parse(ServiceTypes.LineArity, saved).GetValue(2));
        Assert.Throws<FormatException>(() => linear.SetValue(0, float.NaN));
    }

    [Fact]
    public void DsnuExtremaIncludeTheTailAfterFullVectors()
    {
        const int count = 69;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(1u);
        writer.Write((uint)count);
        for (int index = 0; index < count - 1; index++)
            writer.Write((ushort)(500 - index));
        writer.Write(ushort.MaxValue);

        CalibrationBinaryDocument map = CalibrationBinaryDocument.Parse(ServiceTypes.DSNU, stream.ToArray());

        Assert.Equal(count, map.ValueCount);
        Assert.Equal(433, map.Minimum);
        Assert.Equal(ushort.MaxValue, map.Maximum);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FloatMapPreservesSignedZeroExtremaAndReadsTheTail(bool legacy)
    {
        float[] coefficients = new float[Vector<float>.Count * 3 + 1];
        coefficients[0] = -0.0f;
        var zeroMap = CalibrationBinaryDocument.Parse(ServiceTypes.Uniformity, MakeFloatMap(coefficients, legacy));
        Assert.Equal(long.MinValue, BitConverter.DoubleToInt64Bits(zeroMap.Minimum));
        Assert.Equal(0, BitConverter.DoubleToInt64Bits(zeroMap.Maximum));

        coefficients[^2] = float.MinValue;
        coefficients[^1] = float.MaxValue;
        var map = CalibrationBinaryDocument.Parse(ServiceTypes.Uniformity, MakeFloatMap(coefficients, legacy));
        Assert.Equal((double)float.MinValue, map.Minimum);
        Assert.Equal((double)float.MaxValue, map.Maximum);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FloatMapReportsTheFirstNonfiniteValueInsideOrAfterAVector(bool invalidInTail)
    {
        int vectorWidth = Vector<float>.Count;
        float[] coefficients = new float[vectorWidth * 3 + 1];
        int firstInvalid = invalidInTail ? coefficients.Length - 1 : vectorWidth + 1;
        coefficients[firstInvalid] = float.NaN;
        if (!invalidInTail) coefficients[firstInvalid + 1] = float.PositiveInfinity;
        var error = Assert.Throws<FormatException>(() =>
            CalibrationBinaryDocument.Parse(ServiceTypes.Uniformity, MakeFloatMap(coefficients, legacy: false)));
        Assert.Equal($"第 {firstInvalid} 项必须是有限数值。", error.Message);
    }

    private static byte[] MakeFloatMap(float[] coefficients, bool legacy)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(1u);
        writer.Write((uint)coefficients.Length);
        if (!legacy)
        {
            writer.Write(32u);
            writer.Write(1u);
            writer.Write(16u);
        }
        foreach (float coefficient in coefficients)
            writer.Write(coefficient);
        return stream.ToArray();
    }

    [Fact]
    public void DefectCoordinateEditsPreserveUnknownTrailingBytes()
    {
        using var stream = new MemoryStream(); using var writer = new BinaryWriter(stream);
        writer.Write(1u); writer.Write(7u); writer.Write(11u); writer.Write(new byte[] { 3, 4, 5 });
        var document = CalibrationBinaryDocument.Parse(ServiceTypes.DefectPoint, stream.ToArray());
        Assert.Equal(new CalibrationDefectPoint(7, 11), document.GetPoint(0));
        document.SetPoint(0, new(2, 3)); document.AddPoint(new(5, 6));
        var saved = document.BuildBytes();
        Assert.Equal(new byte[] { 3, 4, 5 }, saved[^3..]);
        var loaded = CalibrationBinaryDocument.Parse(ServiceTypes.DefectPoint, saved);
        Assert.Equal(2, loaded.PointCount); Assert.Equal(new CalibrationDefectPoint(5, 6), loaded.GetPoint(1));
    }

    [Fact]
    public void TruncatedHeadersAndNonfiniteLinearValuesAreRejected()
    {
        Assert.Throws<FormatException>(() => CalibrationBinaryDocument.Parse(ServiceTypes.DefectPoint, new byte[] { 1, 0, 0, 0 }));
        Assert.Throws<FormatException>(() => CalibrationBinaryDocument.Parse(ServiceTypes.DSNU, new byte[20]));
        using var stream = new MemoryStream(); using var writer = new BinaryWriter(stream);
        writer.Write(4u); foreach (float value in new[] { 1f, float.PositiveInfinity, 2, 3 }) writer.Write(value);
        FormatException error = Assert.Throws<FormatException>(() =>
            CalibrationBinaryDocument.Parse(ServiceTypes.LineArity, stream.ToArray()));
        Assert.Equal("第 1 项必须是有限数值。", error.Message);
    }

    [Fact]
    public void BinaryReplacementKeepsOriginalBackupAndRejectsStaleSnapshotAndCollisions()
    {
        string directory = Path.Combine(Path.GetTempPath(), "ColorVisionBinaryCalibrationTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string source = Path.Combine(directory, "defect.dat"), copy = Path.Combine(directory, "copy.dat");
            byte[] original = { 0, 0, 0, 0, 77 }, edited = { 0, 0, 0, 0, 99 };
            File.WriteAllBytes(source, original);
            var snapshot = CalibrationBinaryFileStore.Load(source);
            var saved = CalibrationBinaryFileStore.Save(snapshot, edited);
            Assert.Equal(original, File.ReadAllBytes(saved.LastBackupPath!));
            Assert.Equal(edited, File.ReadAllBytes(source));
            Assert.Throws<IOException>(() => CalibrationBinaryFileStore.Save(snapshot, original));
            CalibrationBinaryFileStore.SaveAs(copy, edited, saved);
            Assert.Throws<IOException>(() => CalibrationBinaryFileStore.SaveAs(copy, original, saved));
            File.WriteAllBytes(source, original);
            Assert.Throws<IOException>(() => CalibrationBinaryFileStore.SaveAs(Path.Combine(directory, "new.dat"), edited, saved));
            Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
        }
        finally { Directory.Delete(directory, true); }
    }
}
