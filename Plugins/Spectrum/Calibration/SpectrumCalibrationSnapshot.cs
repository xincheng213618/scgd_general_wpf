using Spectrum.Configs;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Security.Cryptography;

namespace Spectrum;

public sealed record SpectrumCalibrationApplyResult(bool IsSuccess, string ErrorMessage)
{
    public static SpectrumCalibrationApplyResult Success { get; } = new(true, string.Empty);
}

internal sealed record SpectrumCalibrationSnapshot(
    string GroupName,
    string WavelengthPath,
    string WavelengthSha256,
    int WavelengthCount,
    string MagnitudePath,
    string MagnitudeSha256)
{
    internal bool MatchesConfigured(string groupName, string wavelengthPath, string magnitudePath)
    {
        try
        {
            return string.Equals(GroupName, groupName, StringComparison.Ordinal)
                && string.Equals(WavelengthPath, Path.GetFullPath(wavelengthPath), StringComparison.OrdinalIgnoreCase)
                && string.Equals(MagnitudePath, Path.GetFullPath(magnitudePath), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (IsFileError(ex)) { return false; }
    }

    internal static bool TryCreate(string groupName, string wavelengthFile, string magnitudeFile,
        [NotNullWhen(true)] out SpectrumCalibrationSnapshot? snapshot, out string error)
    {
        snapshot = null;
        try
        {
            string wavelength = Path.GetFullPath(wavelengthFile);
            string magnitude = Path.GetFullPath(magnitudeFile);
            // Validate and fingerprint the same file versions, even during an external replacement.
            using var wave = File.OpenRead(wavelength);
            using var mag = File.OpenRead(magnitude);
            var waveResult = CalibrationFileValidator.ValidateWavelengthFile(wavelength);
            if (!waveResult.IsValid)
            {
                error = $"波长文件无效：{waveResult.Message}";
                return false;
            }
            var magResult = CalibrationFileValidator.ValidateMaguideFile(magnitude);
            if (!magResult.IsValid)
            {
                error = $"幅值文件无效：{magResult.Message}";
                return false;
            }
            snapshot = new(groupName, wavelength, Hash(wave), waveResult.DataCount, magnitude, Hash(mag));
            error = string.Empty;
            return true;
        }
        catch (Exception ex) when (IsFileError(ex))
        {
            error = $"无法读取标定文件：{ex.GetBaseException().Message}";
            return false;
        }
    }

    // Hold both read handles through native loading or correction. Never roll back to new bytes at an old path.
    internal T WithVerifiedFiles<T>(Func<T> action)
    {
        using var wave = File.OpenRead(WavelengthPath);
        using var mag = File.OpenRead(MagnitudePath);
        if (Hash(wave) != WavelengthSha256 || Hash(mag) != MagnitudeSha256)
            throw new InvalidDataException("标定文件在加载后发生变化，请重新加载");
        return action();
    }

    internal static bool IsFileError(Exception ex) =>
        ex is ArgumentException or IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException;

    private static string Hash(Stream file) => Convert.ToHexString(SHA256.HashData(file));
}
