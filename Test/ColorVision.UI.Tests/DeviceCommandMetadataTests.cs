using ColorVision.Engine.Services.Devices.Spectrum;
using ColorVision.Engine.Services.Devices.Spectrum.Tools;
using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Windows.Controls;

namespace ColorVision.UI.Tests;

public sealed class DeviceCommandMetadataTests
{
    [Fact]
    public void SpectrumDriverTool_UsesDeviceConnectionMetadata()
    {
        var command = typeof(DeviceSpectrum).GetProperty(nameof(DeviceSpectrum.OpenSpectrumDriverToolCommand))!;
        Assert.Equal("SpectrumDriverTool", command.GetCustomAttribute<CommandDisplayAttribute>()!.DisplayName);
        Assert.Equal("DeviceConnection", command.GetCustomAttribute<CategoryAttribute>()!.Category);
        Assert.Equal("SpectrumDriverToolHint", command.GetCustomAttribute<DescriptionAttribute>()!.Description);
    }

    [Fact]
    public void SpectrumDriverTool_WindowStartsWithDownloadAction() => StaTest.Run(() =>
    {
        var window = new SpectrumDriverToolWindow();
        try
        {
            var button = Assert.IsType<Button>(window.FindName("OpenButton"));
            Assert.Equal(ColorVision.Engine.Properties.Resources.ResourceManager.GetString("SpectrumDriverToolDownloadOpen"), button.Content);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void SpectrumDriverTool_IgnoresMissingAndInvalidCachedFiles()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("SpectrumDriverToolTests-");
        var package = new SpectrumDriverToolPackage(temp.FullName);
        string toolPath = Path.Combine(package.CacheDirectory, SpectrumDriverToolPackage.FileName);
        try
        {
            Assert.Null(package.FindCachedPath());
            Assert.False(Directory.Exists(package.CacheDirectory));

            Directory.CreateDirectory(package.CacheDirectory);
            using (FileStream wrongFile = File.Create(toolPath))
                wrongFile.SetLength(SpectrumDriverToolPackage.FileSize);

            Assert.Null(package.FindCachedPath());
            Assert.Null(package.OpenVerified(toolPath));
        }
        finally
        {
            File.Delete(toolPath);
            if (Directory.Exists(package.CacheDirectory)) Directory.Delete(package.CacheDirectory);
            temp.Delete();
        }
    }
}
