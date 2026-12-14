using cvColorVision;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace ColorVision.Engine.Services.Devices.Spectrum.Correction;

/// <summary>Retains the existing correction API while sharing the native file format with both clients.</summary>
public sealed class MagnitudeCalibrationFile
{
    private readonly SpectrumMagnitudeFile file;
    private MagnitudeCalibrationFile(SpectrumMagnitudeFile file) => this.file = file;

    public ulong DataLength => file.DataLength;
    public float ExposureTime => file.ExposureTime;
    public int LuminanceCoefficient => file.LuminanceCoefficient;
    public int Count => file.Count;
    public ReadOnlyCollection<double> Wavelengths => file.Wavelengths;
    public ReadOnlyCollection<double> Coefficients => file.Coefficients;
    public string? SourcePath => file.SourcePath;

    public static MagnitudeCalibrationFile Load(string filePath) => new(SpectrumMagnitudeFile.Load(filePath));
    public MagnitudeCalibrationFile WithCoefficients(IReadOnlyList<double> coefficients) => new(file.WithCoefficients(coefficients));
    public string SaveNew(string outputPath) => file.SaveNew(outputPath);
    internal string SaveNew(string outputPath, out string sha256) => file.SaveNew(outputPath, out sha256);
}
