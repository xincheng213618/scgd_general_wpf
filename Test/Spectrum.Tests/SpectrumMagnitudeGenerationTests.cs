#pragma warning disable CA1707
using ColorVision.Engine.Services.Devices.Spectrum;
using ColorVision.Engine.Services.Devices.Spectrum.Correction;
using cvColorVision;
using Spectrum.Calibration;
using Spectrum.Calibration.Correction;
using System.IO;
using EngineMagnitudeCalibrationFile = ColorVision.Engine.Services.Devices.Spectrum.Correction.MagnitudeCalibrationFile;
using MagnitudeCalibrationFile = Spectrum.Calibration.Correction.MagnitudeCalibrationFile;

namespace Spectrum.Tests;

public sealed class SpectrumMagnitudeGenerationTests
{
    [Fact]
    public void Generate_CorrectsShortWavelengthExtrapolationAndPreservesOtherCoefficients()
    {
        using var files = new CalibrationFiles();
        files.WriteWavelengths([390, 500, 610, 777]);
        File.WriteAllLines(files.Reference, ["NUM:5", "389\t3.12", "420\t3.43", "533\t4.27", "705\t5.1", "770\t2.6"]);
        MagnitudeCalibrationGenerator.Generate(13.125f, [.0625f, 8f, 1f, .03125f], [20.3f, 7f, 31.1f, 45.6f],
            files.Reference, files.Wavelength, files.Output, default);

        using var reader = new BinaryReader(File.OpenRead(files.Output));
        Assert.Equal(64040UL, reader.ReadUInt64());
        Assert.Equal(13.125f, reader.ReadSingle());
        Assert.Equal(683, reader.ReadInt32());
        Assert.Equal(4001UL, reader.ReadUInt64());
        for (int index = 0; index <= 4000; index++)
            Assert.Equal(index * .1 + 380, reader.ReadDouble());

        // At 380 nm both splines use their first-knot tangent.
        AssertCoefficient(0, .1293733448544595);

        // Values from the baseline CM_Emission_CreateMagiude with these same input files.
        AssertCoefficient(100, .1546952914796481);
        AssertCoefficient(1199, -525.3565922350302);
        AssertCoefficient(1201, 520.6608057050142);
        AssertCoefficient(4000, .04715938597968705);

        const int signedIndex = 1199;
        MagnitudeCalibrationFile pluginSource = MagnitudeCalibrationFile.Load(files.Output);
        double negativeCoefficient = pluginSource.Coefficients[signedIndex];
        Assert.True(negativeCoefficient < 0);
        MagnitudeCalibrationFile pluginCorrected = SpectrumCorrectionCalculator.CorrectBrightness(pluginSource, 2, 1);
        string pluginOutput = pluginCorrected.SaveNew(files.Output + ".plugin.dat");
        Assert.Equal(negativeCoefficient * 2, MagnitudeCalibrationFile.Load(pluginOutput).Coefficients[signedIndex]);

        EngineMagnitudeCalibrationFile engineSource = EngineMagnitudeCalibrationFile.Load(files.Output);
        Assert.Equal(negativeCoefficient, engineSource.Coefficients[signedIndex]);
        SpectrumCorrectionResult engineCorrection = SpectrumMagnitudeCorrector.CorrectBrightness(engineSource, 2, 1);
        string engineOutput = engineCorrection.CorrectedFile.SaveNew(files.Output + ".engine.dat");
        Assert.Equal(negativeCoefficient * 2, EngineMagnitudeCalibrationFile.Load(engineOutput).Coefficients[signedIndex]);
        Assert.Null(DeviceSpectrum.ValidateCorrectionMagnitudeFile(engineOutput));
        Assert.Equal(File.ReadAllBytes(pluginOutput), File.ReadAllBytes(engineOutput));

        string copy = SpectrumMagnitudeFile.Load(engineOutput).SaveNew(files.Output + ".copy.dat", out string sha256);
        byte[] bytes = File.ReadAllBytes(engineOutput);
        Assert.Equal(bytes, File.ReadAllBytes(copy));
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)), sha256);
        Assert.Throws<IOException>(() => pluginCorrected.SaveNew(copy));
        Assert.Throws<IOException>(() => engineSource.SaveNew(copy));
        Assert.Equal(bytes, File.ReadAllBytes(copy));
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(copy)!, "*.tmp"));

        void AssertCoefficient(int index, double expected)
        {
            reader.BaseStream.Position = 24 + (4001 + index) * sizeof(double);
            Assert.InRange(Math.Abs(reader.ReadDouble() - expected), 0, Math.Abs(expected) * 1e-11);
        }
    }

    [Fact]
    public void Generate_ExtrapolatesTwoWavelengthsLinearly()
    {
        using var files = new CalibrationFiles();
        files.WriteWavelengths([400, 700]);
        File.WriteAllLines(files.Reference, ["NUM:2", "390\t9", "770\t9"]);
        MagnitudeCalibrationGenerator.Generate(1, [], [20, 50], files.Reference, files.Wavelength, files.Output, default);

        MagnitudeCalibrationFile output = MagnitudeCalibrationFile.Load(files.Output);
        Assert.Equal(.5, output.Coefficients[0]);
        Assert.Equal(.45, output.Coefficients[200]);
    }

    [Fact]
    public async Task GenerateAmplitudeAsync_UsesValidPointsAndReplacesOutputAtUnicodePath()
    {
        using var files = new CalibrationFiles();
        files.WriteWavelengths([380, 780]);
        File.WriteAllLines(files.Reference, ["NUM:2", "380\t10", "780\t10"]);
        File.WriteAllText(files.Output, "previous contents");
        var manager = new SpectrometerManager
        {
            IntTime = 12.5f,
            WavelengthFile = files.Wavelength,
            CSFile = files.Reference,
            CaptureRaw = (IntPtr _, float _, int _, float[] destination, out int sampleCount) =>
            {
                destination[0] = destination[1] = 20;
                destination[2] = float.NaN;
                sampleCount = 2;
                return 1;
            },
        };
        typeof(SpectrometerManager).GetProperty(nameof(SpectrometerManager.Handle))!.SetValue(manager, new IntPtr(123));
        typeof(SpectrometerManager).GetProperty(nameof(SpectrometerManager.IsConnected))!.SetValue(manager, true);

        var preview = new AmplitudeCalibration(manager, manager.Session);
        Assert.Equal((1, 1), await preview.GenerateAsync(files.Output));

        MagnitudeCalibrationFile output = MagnitudeCalibrationFile.Load(files.Output);
        Assert.Equal(12.5f, output.ExposureTime);
        Assert.Equal(2, preview.Light.SampleCount);
        Assert.All(output.Coefficients, coefficient => Assert.Equal(.5, coefficient));
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(files.Output)!, "*.tmp"));
    }

    [Fact]
    public async Task GenerateAmplitudeAsync_NormalZeroCannotChangeAPinnedPreview()
    {
        using var files = new CalibrationFiles();
        files.WriteWavelengths([380, 780]);
        File.WriteAllLines(files.Reference, ["NUM:2", "380\t10", "780\t10"]);
        float sample = 5;
        var manager = new SpectrometerManager
        {
            IntTime = 12.5f,
            WavelengthFile = files.Wavelength,
            CSFile = files.Reference,
            CaptureRaw = (IntPtr _, float _, int _, float[] destination, out int count) =>
            {
                destination[0] = destination[1] = sample;
                count = 2;
                return 1;
            }
        };
        typeof(SpectrometerManager).GetProperty(nameof(SpectrometerManager.Handle))!.SetValue(manager, new IntPtr(123));
        typeof(SpectrometerManager).GetProperty(nameof(SpectrometerManager.IsConnected))!.SetValue(manager, true);

        var preview = new AmplitudeCalibration(manager, manager.Session);
        Assert.Equal(1, await preview.CaptureAsync(dark: true));
        sample = 25;
        Assert.Equal((1, 1), await preview.GenerateAsync(files.Output));
        byte[] first = File.ReadAllBytes(files.Output);
        Assert.All(MagnitudeCalibrationFile.Load(files.Output).Coefficients, x => Assert.Equal(.5, x));

        sample = 13;
        Assert.Equal(1, await manager.PerformDarkCalibrationAsync());
        sample = 25;
        Assert.Equal((1, 1), await preview.GenerateAsync(files.Output));
        Assert.Equal(first, File.ReadAllBytes(files.Output));
        Assert.Equal(13, manager.Session.Dark.Values[0]);
        Assert.Equal(5, preview.Dark.Values[0]);
    }

    [Fact]
    public void Generate_RejectsInvalidInputAndPreservesExistingOutput()
    {
        using var files = new CalibrationFiles();
        files.WriteWavelengths([380, 780], appendByte: true);
        File.WriteAllText(files.Output, "previous contents");
        File.WriteAllLines(files.Reference, ["NUM:2", "380\t10"]);

        Assert.False(SpectrumCalibrationFileValidator.ValidateWavelengthFile(files.Wavelength).IsValid);
        var invalidWavelength = Assert.Throws<InvalidDataException>(() => Generate());
        Assert.Contains("波长文件无效", invalidWavelength.Message);
        files.WriteWavelengths([380, 780]);
        var invalidSource = Assert.Throws<InvalidDataException>(() => Generate());
        Assert.Contains("标准光谱文件第 3 行无效", invalidSource.Message);
        Assert.Equal("previous contents", File.ReadAllText(files.Output));
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(files.Output)!, "*.tmp"));

        void Generate() => MagnitudeCalibrationGenerator.Generate(1, [], [10, 20],
            files.Reference, files.Wavelength, files.Output, default);
    }

    [Fact]
    public void SharedWriter_InvalidOrCancelledGenerationCannotReplaceAnExistingFile()
    {
        using var files = new CalibrationFiles();
        File.WriteAllText(files.Output, "keep");
        Assert.Throws<InvalidDataException>(() => SpectrumMagnitudeFile.SaveGenerated(files.Output, 1, [381, 380], [1, 2], default));
        Assert.Throws<InvalidDataException>(() => SpectrumMagnitudeFile.SaveGenerated(files.Output, 1, [380, 381], [1, double.NaN], default));
        Assert.Throws<InvalidDataException>(() => SpectrumMagnitudeFile.SaveGenerated(files.Output, 1, [380, 381], [1], default));
        Assert.Throws<InvalidDataException>(() => SpectrumMagnitudeFile.SaveGenerated(files.Output, 0, [380, 381], [1, 2], default));
        Assert.Throws<OperationCanceledException>(() => SpectrumMagnitudeFile.SaveGenerated(files.Output, 1, [380, 381], [1, 2], new(true)));
        Assert.Equal("keep", File.ReadAllText(files.Output));
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(files.Output)!, "*.tmp"));
    }

    [Theory]
    [InlineData("short-grid", "4001")]
    [InlineData("shift", "380.0")]
    [InlineData("exposure", "积分时间")]
    [InlineData("coefficient", "幅值系数")]
    [InlineData("header", "DataLength")]
    public void BothClientsRejectInvalidCorrectionWithoutClosingVerifiedStream(string fault, string message)
    {
        using var files = new CalibrationFiles();
        int count = fault == "short-grid" ? 2 : SpectrumCalibrationGrid.Count;
        double start = fault == "shift" ? 381d : 380d;
        using (var writer = new BinaryWriter(File.Create(files.Output)))
        {
            writer.Write(fault == "header" ? 0UL : (ulong)(24 + count * 16));
            writer.Write(fault == "exposure" ? float.NaN : 4f);
            writer.Write(683);
            writer.Write((ulong)count);
            for (int i = 0; i < count; i++) writer.Write(start + 0.1 * i);
            for (int i = 0; i < count; i++) writer.Write(fault == "coefficient" && i == count - 1 ? double.NaN : -1d);
        }

        using var locked = File.OpenRead(files.Output);
        Assert.Contains(message, SpectrumMagnitudeFile.ValidateCorrection(locked));
        Assert.True(locked.CanRead);
        Assert.Contains(message, DeviceSpectrum.ValidateCorrectionMagnitudeFile(files.Output));
        Assert.Equal(fault != "header", SpectrumCalibrationFileValidator.ValidateMaguideFile(files.Output).IsValid);
        if (fault is "short-grid" or "shift")
        {
            var file = MagnitudeCalibrationFile.Load(files.Output);
            var error = Assert.Throws<InvalidOperationException>(() => SpectrumCorrectionCalculator.CorrectBrightness(file, 2, 1));
            Assert.Contains(message, error.Message);
        }
        else
        {
            Assert.Throws<InvalidDataException>(() => MagnitudeCalibrationFile.Load(files.Output));
        }
    }

    private sealed class CalibrationFiles : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("cv-spectrum-幅值-");
        internal string Wavelength => Path.Combine(directory.FullName, "波长.dat");
        internal string Reference => Path.Combine(directory.FullName, "标准光谱.txt");
        internal string Output => Path.Combine(directory.FullName, "幅值.dat");

        internal void WriteWavelengths(double[] wavelengths, bool appendByte = false)
        {
            using var writer = new BinaryWriter(File.Create(Wavelength));
            writer.Write((ulong)(sizeof(ulong) + wavelengths.Length * sizeof(double) + (appendByte ? 1 : 0)));
            foreach (double wavelength in wavelengths)
                writer.Write(wavelength);
            if (appendByte)
                writer.Write((byte)0);
        }

        public void Dispose()
        {
            foreach (FileInfo file in directory.EnumerateFiles())
                file.Delete();
            directory.Delete();
        }
    }
}
