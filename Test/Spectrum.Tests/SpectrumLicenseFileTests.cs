using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using Spectrum.License;
using Xunit;

namespace Spectrum.Tests;

public sealed class SpectrumLicenseFileTests
{
    [Fact]
    public void ImportSavesOnlyValidatedLicensesBySerialInTheChosenDirectory()
    {
        using var files = new ScratchDirectory();
        string source = files.PathFor("input.zip");
        string licenseFolder = files.PathFor("license");
        var until = DateTimeOffset.FromUnixTimeSeconds(2_000_000_000);
        string content = LicenseValue(until.ToUnixTimeSeconds().ToString());
        using (var archive = ZipFile.Open(source, ZipArchiveMode.Create))
        {
            using var writer = new StreamWriter(archive.CreateEntry("folder/TEST-SN.lic").Open());
            writer.Write(content);
        }

        var candidate = Assert.Single(SpectrumLicenseFiles.ReadImportFiles(new[] { source }));
        Assert.False(Directory.Exists(licenseFolder));
        SpectrumLicenseFiles.Save(candidate, licenseFolder);

        Assert.Equal(new[] { "TEST-SN.lic" }, Array.ConvertAll(Directory.GetFiles(licenseFolder), Path.GetFileName));
        Assert.Equal(content, File.ReadAllText(Path.Combine(licenseFolder, candidate.FileName)));
        var license = SpectrumLicenseFiles.ReadForSerial("TEST-SN", licenseFolder);
        Assert.Equal(until, license.Expiry);
        Assert.False(license.IsExpired(until.LocalDateTime.AddSeconds(-1)));
        Assert.True(license.IsExpired(until.LocalDateTime));
    }

    [Fact]
    public void MissingExpiryIsRejectedAtImportAndConnection()
    {
        using var files = new ScratchDirectory();
        string path = files.PathFor("TEST-SN.lic");
        File.WriteAllText(path, LicenseValue(""));

        Assert.Throws<InvalidDataException>(() => SpectrumLicenseFiles.ReadImportFiles(new[] { path }));
        var failure = Assert.Throws<InvalidOperationException>(() => SpectrumLicenseFiles.ReadForSerial("TEST-SN", files.Path));
        Assert.IsType<InvalidDataException>(failure.InnerException);
    }

    [Fact]
    public void LegacyHashedNameAndRawNameAreResolvedForTheSameSerial()
    {
        const string serial = "TEST-SN";
        using var files = new ScratchDirectory();
        const string hashName = "3B6A9E19F3D8D48C7CF06EF080DB2D8F.lic";
        string hashed = files.PathFor(hashName);
        string raw = files.PathFor(serial + ".lic");
        string future = DateTimeOffset.UtcNow.AddDays(30).ToUnixTimeSeconds().ToString();
        File.WriteAllText(hashed, LicenseValue(future));
        Assert.False(SpectrumLicenseFiles.ReadForSerial(serial, files.Path).IsExpired(DateTime.Now));
        Assert.Throws<InvalidOperationException>(() => SpectrumLicenseFiles.ReadForSerial("OTHER-SN", files.Path));

        File.WriteAllText(raw, LicenseValue(future));
        File.WriteAllText(hashed, LicenseValue("1"));
        Assert.False(SpectrumLicenseFiles.ReadForSerial(serial, files.Path).IsExpired(DateTime.Now));
        File.WriteAllText(hashed, "invalid");
        Assert.False(SpectrumLicenseFiles.ReadForSerial(serial, files.Path).IsExpired(DateTime.Now));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Unknown")]
    [InlineData("TEST-SN ")]
    [InlineData("TEST-SN.")]
    [InlineData("../escape")]
    [InlineData("CON.file")]
    [InlineData("LPT¹")]
    public void InvalidSerialCannotOpenAFile(string serial)
    {
        var failure = Assert.Throws<InvalidOperationException>(() => SpectrumLicenseFiles.ReadForSerial(serial));
        Assert.Null(failure.InnerException);
    }

    private static string LicenseValue(string expiry) => Convert.ToBase64String(
        Encoding.UTF8.GetBytes($$"""{"device_mode":"TEST-MODEL","expiry_date":"{{expiry}}"}"""));

    private sealed class ScratchDirectory : IDisposable
    {
        private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("SpectrumLicenseTests-");
        public string Path => folder.FullName;
        public string PathFor(string name) => System.IO.Path.Combine(Path, name);
        public void Dispose() => folder.Delete(recursive: true);
    }
}
