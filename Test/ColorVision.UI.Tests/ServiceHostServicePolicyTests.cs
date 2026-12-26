using ColorVisionServiceHost;
using System.IO;

namespace ColorVision.UI.Tests;

public class ServiceHostServicePolicyTests
{
    [Theory]
    [InlineData("RegistrationCenterService", "RegWindowsService.exe")]
    [InlineData("CVMainService_x64", "CVMainWindowsService_x64.exe")]
    [InlineData("CVMainService_dev", "CVMainWindowsService_dev.exe")]
    public void ManagedServicesAllowTheirOwnExecutables(string serviceName, string executableName)
    {
        Assert.True(ServiceHostCommandHandler.IsAllowedServiceUninstall(serviceName));
        Assert.True(ServiceHostCommandHandler.IsAllowedServiceExecutable(
            serviceName,
            Path.Combine(@"C:\ColorVision", executableName)));
    }

    [Fact]
    public void ManagedServiceRejectsAnotherServicesExecutable()
    {
        Assert.False(ServiceHostCommandHandler.IsAllowedServiceExecutable(
            "RegistrationCenterService",
            @"C:\ColorVision\CVMainWindowsService_x64\CVMainWindowsService_x64.exe"));
    }
}
