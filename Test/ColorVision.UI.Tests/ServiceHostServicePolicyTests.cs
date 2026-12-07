using ColorVisionServiceHost;
using System.IO;
using System.ServiceProcess;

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

    [Theory]
    [InlineData("CVArchService")]
    [InlineData("cvarchservice")]
    public void RetiredArchiveServiceOnlyAllowsUninstall(string serviceName)
    {
        Assert.True(ServiceHostCommandHandler.IsAllowedServiceUninstall(serviceName));
        Assert.False(ServiceHostCommandHandler.IsAllowedServiceName(serviceName));
        Assert.False(ServiceHostCommandHandler.IsAllowedServiceExecutable(
            serviceName,
            @"C:\ColorVision\RegWindowsService\ArchivedWindowsService.exe"));
        Assert.False(ServiceHostCommandHandler.IsAllowedServiceExecutable(
            serviceName,
            @"C:\ColorVision\RegWindowsService\RegWindowsService.exe"));
    }

    [Fact]
    public void ManagedServiceRejectsAnotherServicesExecutable()
    {
        Assert.False(ServiceHostCommandHandler.IsAllowedServiceExecutable(
            "RegistrationCenterService",
            @"C:\ColorVision\CVMainWindowsService_x64\CVMainWindowsService_x64.exe"));
    }

    [Theory]
    [InlineData(@"C:\MySQL\bin\mysqld.exe MySQL80")]
    [InlineData("\"C:\\MySQL\\bin\\mysqld.exe\" MySQL80")]
    public void MySqlRecoveryRecordsExistingZipRegistration(string imagePath)
    {
        var record = Assert.IsType<ManagedServiceRegistration>(ManagedServiceRegistration.FromWindowsService(
            "MySQL80", imagePath, "LocalSystem", start: 2, delayed: false, displayName: "MySQL80"));
        Assert.Equal(@"C:\MySQL\bin\mysqld.exe", record.ExecutablePath);
        Assert.Null(record.DefaultsFile);
        Assert.Equal("auto", record.StartMode);
    }

    [Theory]
    [InlineData("--defaults-file=\"C:\\ProgramData\\MySQL Server\\my.ini\"")]
    [InlineData("\"--defaults-file=C:\\ProgramData\\MySQL Server\\my.ini\"")]
    public void MySqlRecoveryPreservesAnExplicitOptionFileAndServiceAccount(string option)
    {
        const string executable = "\"C:\\Program Files\\MySQL\\bin\\mysqld.exe\"";
        var record = Assert.IsType<ManagedServiceRegistration>(ManagedServiceRegistration.FromWindowsService(
            "MySQL80", $"{executable} {option} MySQL80", @"NT AUTHORITY\NETWORKSERVICE",
            start: 2, delayed: true, displayName: "MySQL80"));
        Assert.True(record.IsSupported("MySQL80"));
        Assert.Equal(@"C:\ProgramData\MySQL Server\my.ini", record.DefaultsFile);
        Assert.Equal(@"NT AUTHORITY\NetworkService", record.Account);
        Assert.Equal("delayed-auto", record.StartMode);
    }

    [Theory]
    [InlineData(@"C:\MySQL\bin\mysqld.exe MySQL57", "LocalSystem")]
    [InlineData(@"C:\MySQL\bin\mysqld.exe --initialize MySQL80", "LocalSystem")]
    [InlineData(@"C:\MySQL\bin\mysqld.exe MySQL80", @"MACHINE\CustomDatabaseAccount")]
    [InlineData(@"\\server\share\mysqld.exe MySQL80", "LocalSystem")]
    public void MySqlRecoveryRejectsRegistrationsItCannotRestoreSafely(string imagePath, string account)
        => Assert.Null(ManagedServiceRegistration.FromWindowsService(
            "MySQL80", imagePath, account, start: 2, delayed: false, displayName: null));

    [Theory]
    [InlineData("RegistrationCenterService", "RegWindowsService.exe")]
    [InlineData("CVMainService_x64", "CVMainWindowsService_x64.exe")]
    [InlineData("CVMainService_dev", "CVMainWindowsService_dev.exe")]
    public void CvServiceRecoveryPreservesOriginalPath(string serviceName, string executableName)
    {
        string path = Path.Combine(@"C:\Program Files\ColorVision", executableName);
        var record = Assert.IsType<ManagedServiceRegistration>(ManagedServiceRegistration.FromWindowsService(
            serviceName, $"\"{path}\"", "LocalSystem", start: 2, delayed: true, displayName: serviceName));
        Assert.Equal(path, record.ExecutablePath);
        Assert.Equal("delayed-auto", record.StartMode);
    }

    [Theory]
    [InlineData("MySQL")]
    [InlineData("RegistrationCenterService")]
    [InlineData("CVMainService_x64")]
    [InlineData("CVMainService_dev")]
    public void RunningServiceRecordsItsPathWithoutReinstalling(string serviceName)
    {
        int saves = 0;
        ServiceHostResponse result = ServiceHostCommandHandler.CheckOrRestoreRegistration(
            "request", serviceName, () => ServiceControllerStatus.Running,
            () => ++saves == 1, () => throw new InvalidOperationException(),
            _ => throw new InvalidOperationException());
        Assert.True(result.Success);
        Assert.True((bool?)result.Data?["running"] == true);
        Assert.Equal(1, saves);
    }

    [Theory]
    [InlineData("MySQL")]
    [InlineData("RegistrationCenterService")]
    [InlineData("CVMainService_x64")]
    [InlineData("CVMainService_dev")]
    public void MissingServiceUsesItsRecordedFileAndReportsAnUninstalledServiceIfTheFileIsRemoved(string serviceName)
    {
        string file = Path.GetTempFileName();
        try
        {
            var saved = new ManagedServiceRegistration(file, null, "LocalSystem", "auto", serviceName, null);
            int restores = 0;
            ServiceHostResponse Check(bool recoverySucceeds) => ServiceHostCommandHandler.CheckOrRestoreRegistration(
                "request", serviceName, () => null, () => throw new InvalidOperationException(), () => saved, registration =>
                {
                    Assert.Same(saved, registration);
                    restores++;
                    return ServiceHostResponse.FromObject("request", recoverySucceeds,
                        recoverySucceeds ? "registered" : "simulated registration failure");
                });

            Assert.True(Check(recoverySucceeds: true).Success);
            ServiceHostResponse failed = Check(recoverySucceeds: false);
            Assert.False(failed.Success);
            Assert.StartsWith("服务未安装", failed.Message);
            Assert.Contains("simulated registration failure", failed.Message);

            File.Delete(file);
            ServiceHostResponse removed = Check(recoverySucceeds: true);
            Assert.False(removed.Success);
            Assert.StartsWith("服务未安装", removed.Message);
            Assert.Contains(file, removed.Message);
            Assert.Equal(2, restores);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void ServiceLookupDisposesEveryControllerAfterFindingAMatch()
    {
        ServiceController[] services =
        [
            new ServiceController { ServiceName = "UnrelatedService" },
            new ServiceController { ServiceName = "RegistrationCenterService" },
            new ServiceController { ServiceName = "AnotherService" },
        ];
        int disposedCount = 0;
        foreach (ServiceController service in services)
        {
            service.Disposed += (_, _) => disposedCount++;
        }

        bool found = ServiceHostCommandHandler.ContainsServiceAndDispose(services, "RegistrationCenterService");

        Assert.True(found);
        Assert.Equal(services.Length, disposedCount);
    }
}
