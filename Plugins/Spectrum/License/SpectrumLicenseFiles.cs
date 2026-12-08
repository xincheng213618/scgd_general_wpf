using cvColorVision;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace Spectrum.License;

internal sealed record SpectrumLicenseImport(string FileName, string Value, SpectrumLicenseContents Contents);

internal static class SpectrumLicenseFiles
{
    internal static string DirectoryPath { get; } = Path.Combine(AppContext.BaseDirectory, "license");

    internal static SpectrumLicenseContents ReadForSerial(string serialNumber, string? directory = null)
    {
        string serialFileName = GetFileName(serialNumber);
        // Legacy files use the uppercase MD5 of the serial as their filename.
#pragma warning disable CA5351 // Match the existing filename convention.
        string hashedFileName = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(serialNumber))) + ".lic";
#pragma warning restore CA5351
        DateTime now = DateTime.Now;
        SpectrumLicenseContents? expired = null;
        InvalidOperationException? readFailure = null;
        foreach (string fileName in new[] { hashedFileName, serialFileName }.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string path = Path.Combine(directory ?? DirectoryPath, fileName);
            try
            {
                var license = ParseContents(File.ReadAllText(path), fileName);
                if (!license.IsExpired(now)) return license;
                expired ??= license;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
            catch (InvalidDataException ex) { readFailure ??= new InvalidOperationException(ex.Message, ex); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                readFailure ??= new InvalidOperationException(DisplayText.Format($"无法读取许可证 {fileName}。"), ex);
            }
        }

        if (expired != null) return expired;
        throw readFailure ?? new InvalidOperationException(DisplayText.Format($"未找到光谱仪 {serialNumber} 的许可证。请先导入许可证。"));
    }

    internal static IReadOnlyList<SpectrumLicenseImport> ReadImportFiles(IEnumerable<string> paths)
    {
        var licenses = new List<SpectrumLicenseImport>();
        var fileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            string name = Path.GetFileName(path);
            if (HasExtension(name, ".zip"))
            {
                using var archive = ZipFile.OpenRead(path);
                int initialCount = licenses.Count;
                foreach (var entry in archive.Entries.Where(e => HasExtension(e.Name, ".lic")))
                {
                    using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
                    AddLicense(entry.Name, reader.ReadToEnd());
                }
                if (licenses.Count == initialCount)
                    throw new InvalidDataException(DisplayText.Format($"归档 {name} 中没有许可证文件。"));
            }
            else if (HasExtension(name, ".lic"))
            {
                AddLicense(name, File.ReadAllText(path));
            }
            else
            {
                throw new InvalidDataException(DisplayText.Format($"文件 {name} 的扩展名不受支持。"));
            }
        }
        return licenses;

        void AddLicense(string name, string value)
        {
            string fileName = GetFileName(Path.GetFileNameWithoutExtension(name));
            if (!fileNames.Add(fileName))
                throw new InvalidDataException(DisplayText.Format($"所选文件中存在重复的许可证 {fileName}。"));
            licenses.Add(new SpectrumLicenseImport(fileName, value, ParseContents(value, name)));
        }
    }

    internal static void Save(SpectrumLicenseImport license, string? directory = null)
    {
        directory ??= DirectoryPath;
        Directory.CreateDirectory(directory);
        string target = Path.Combine(directory, license.FileName);
        string temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllText(temporary, license.Value, new UTF8Encoding(false));
            File.Move(temporary, target, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static string GetFileName(string serialNumber)
    {
        if (string.IsNullOrWhiteSpace(serialNumber) || !string.Equals(serialNumber, serialNumber.Trim(), StringComparison.Ordinal)
            || serialNumber.EndsWith('.') || string.Equals(serialNumber, "Unknown", StringComparison.OrdinalIgnoreCase)
            || serialNumber.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || IsWindowsDeviceName(serialNumber))
            throw new InvalidOperationException(DisplayText.Get("无法确定有效的光谱仪序列号。"));
        return serialNumber + ".lic";
    }

    private static bool IsWindowsDeviceName(string serialNumber)
    {
        string name = serialNumber.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        return name is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"
            || (name.Length == 4 && (name.StartsWith("COM", StringComparison.Ordinal) || name.StartsWith("LPT", StringComparison.Ordinal))
                && name[3] is (>= '1' and <= '9') or '¹' or '²' or '³');
    }

    private static SpectrumLicenseContents ParseContents(string value, string name) =>
        SpectrumLicenseContents.TryParse(value, out var license) ? license
        : throw new InvalidDataException(DisplayText.Format($"许可证 {name} 的格式无效。"));

    private static bool HasExtension(string fileName, string extension) =>
        string.Equals(Path.GetExtension(fileName), extension, StringComparison.OrdinalIgnoreCase);
}
