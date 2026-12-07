using System.Text.RegularExpressions;
using Microsoft.Win32;
using Newtonsoft.Json;

namespace ColorVisionServiceHost;

internal sealed record ManagedServiceRegistration(
    string ExecutablePath, string? DefaultsFile, string Account, string StartMode, string? DisplayName, string? Description)
{
    private static readonly Regex ImagePathPattern = new(
        """^(?:"(?<exe>[^"]+)"|(?<exe>[^"]+?\.exe))(?<args>\s+.*)?$""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex MySqlArgumentsPattern = new(
        """^(?:(?:--defaults-file="(?<ini>[^"]+)"|"--defaults-file=(?<ini>[^"]+)"|--defaults-file=(?<ini>[^\s"]+))\s+)?(?<name>\S+)$""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static ManagedServiceRegistration? FromWindowsService(
        string serviceName, string? imagePath, string? account, int start, bool delayed,
        string? displayName, string? description = null)
    {
        Match image = ImagePathPattern.Match(imagePath?.Trim() ?? string.Empty);
        if (!image.Success || GetLocalFilePath(image.Groups["exe"].Value) is not string executablePath)
            return null;

        string arguments = image.Groups["args"].Value.Trim();
        string? defaultsFile = null;
        if (ManagedServiceRegistrationStore.IsMySql(serviceName))
        {
            Match mysql = MySqlArgumentsPattern.Match(arguments);
            if (!mysql.Success || !string.Equals(serviceName, mysql.Groups["name"].Value, StringComparison.OrdinalIgnoreCase))
                return null;
            if (mysql.Groups["ini"].Success && (defaultsFile = GetLocalFilePath(mysql.Groups["ini"].Value)) == null)
                return null;
        }
        else if (arguments.Length != 0)
        {
            return null;
        }

        string? serviceAccount = NormalizeAccount(account);
        string? startMode = start switch
        {
            2 => delayed ? "delayed-auto" : "auto",
            3 => "demand",
            4 => "disabled",
            _ => null,
        };
        if (serviceAccount == null || startMode == null)
            return null;

        var registration = new ManagedServiceRegistration(executablePath, defaultsFile, serviceAccount, startMode, displayName, description);
        return registration.IsSupported(serviceName) ? registration : null;
    }

    internal bool IsSupported(string serviceName) =>
        GetLocalFilePath(ExecutablePath) == ExecutablePath
        && ServiceHostCommandHandler.IsAllowedServiceExecutable(serviceName, ExecutablePath)
        && (DefaultsFile == null || (ManagedServiceRegistrationStore.IsMySql(serviceName) && GetLocalFilePath(DefaultsFile) == DefaultsFile))
        && NormalizeAccount(Account) == Account
        && StartMode is "auto" or "delayed-auto" or "demand" or "disabled";

    private static string? NormalizeAccount(string? account) => account?.ToUpperInvariant() switch
    {
        "LOCALSYSTEM" or @"NT AUTHORITY\SYSTEM" => "LocalSystem",
        @"NT AUTHORITY\LOCALSERVICE" => @"NT AUTHORITY\LocalService",
        @"NT AUTHORITY\NETWORKSERVICE" => @"NT AUTHORITY\NetworkService",
        _ => null,
    };

    private static string? GetLocalFilePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || Path.GetPathRoot(path)?.Length != 3
            || path.IndexOf(':', 2) >= 0 || path.Contains('"'))
            return null;
        return Path.GetFullPath(path);
    }
}

internal static class ManagedServiceRegistrationStore
{
    private const string RegistryPath = @"SOFTWARE\ColorVision\ServiceHost\ServiceRecovery";

    internal static IReadOnlyDictionary<string, object> ServiceLocks { get; } =
        new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
        {
            ["MySQL"] = new(),
            ["MySQL57"] = new(),
            ["MySQL80"] = new(),
            ["RegistrationCenterService"] = new(),
            ["CVMainService_x64"] = new(),
            ["CVMainService_dev"] = new(),
        };

    internal static bool IsMySql(string serviceName) =>
        serviceName.Equals("MySQL", StringComparison.OrdinalIgnoreCase)
        || serviceName.Equals("MySQL57", StringComparison.OrdinalIgnoreCase)
        || serviceName.Equals("MySQL80", StringComparison.OrdinalIgnoreCase);

    internal static bool RememberInstalledService(string serviceName)
    {
        using RegistryKey? service = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{serviceName}");
        if (service == null)
            return false;

        ManagedServiceRegistration? registration = null;
        if (service.GetValue("Type") is 16
            && service.GetValue("DependOnService") is not string[] { Length: > 0 }
            && service.GetValue("DependOnGroup") is not string[] { Length: > 0 })
        {
            registration = ManagedServiceRegistration.FromWindowsService(
                serviceName,
                service.GetValue("ImagePath") as string,
                service.GetValue("ObjectName") as string,
                service.GetValue("Start") is int start ? start : -1,
                service.GetValue("DelayedAutoStart") is 1,
                service.GetValue("DisplayName") as string,
                service.GetValue("Description") as string);
        }

        using RegistryKey key = Registry.LocalMachine.CreateSubKey(RegistryPath);
        if (registration == null)
        {
            key.DeleteValue(serviceName, throwOnMissingValue: false);
            return false;
        }

        string value = JsonConvert.SerializeObject(registration);
        if (!string.Equals(key.GetValue(serviceName) as string, value, StringComparison.Ordinal))
        {
            key.SetValue(serviceName, value, RegistryValueKind.String);
            ServiceHostLog.Write($"Saved service registration: {serviceName}, path={registration.ExecutablePath}");
        }
        return true;
    }

    internal static ManagedServiceRegistration? Read(string serviceName)
    {
        using RegistryKey? key = Registry.LocalMachine.OpenSubKey(RegistryPath);
        if (key?.GetValue(serviceName) is not string value)
            return null;
        ManagedServiceRegistration? registration = JsonConvert.DeserializeObject<ManagedServiceRegistration>(value);
        return registration?.IsSupported(serviceName) == true ? registration : null;
    }
}
