using ColorVision.Database;
using System.Net;

namespace WindowsServicePlugin.ServiceManager
{
    internal static class ServiceInstallBusinessCredentials
    {
        internal static (string User, string Password)? TryGetLegacyCredentials(MySqlServiceConfig config, MySqlConfig legacyConfig, int port)
        {
            string? legacyUser = legacyConfig.UserName?.Trim();
            if (!string.IsNullOrWhiteSpace(config.AppPassword) || string.IsNullOrWhiteSpace(legacyUser)
                || IsRootUser(legacyUser) || string.IsNullOrWhiteSpace(legacyConfig.UserPwd)
                || legacyConfig.Port != port || !MatchesHost(config.Host, legacyConfig.Host))
            {
                return null;
            }

            return config.AppUser == MySqlServiceConfig.DefaultAppUser || config.AppUser == legacyUser
                ? (legacyUser, legacyConfig.UserPwd)
                : null;
        }

        internal static (string User, string Password) Resolve(MySqlServiceConfig config, string? passwordOverride = null)
        {
            if (IsRootUser(config.AppUser))
                return (MySqlServiceConfig.DefaultAppUser, GeneratePassword());

            string password = passwordOverride ?? config.AppPassword;
            return (config.AppUser, string.IsNullOrWhiteSpace(password) ? GeneratePassword() : password);
        }

        internal static string GeneratePassword()
        {
            string password;
            do
            {
                password = MySqlServiceHelper.GenerateRandomPassword(20);
            }
            while (!password.Any(char.IsUpper) || !password.Any(char.IsLower) || !password.Any(char.IsDigit)
                || !password.Any(character => !char.IsLetterOrDigit(character)));

            return password;
        }

        internal static bool IsRootUser(string? user) => string.Equals(user, "root", StringComparison.OrdinalIgnoreCase);

        internal static bool MatchesHost(string host, string? legacyHost)
        {
            return string.Equals(host, legacyHost?.Trim(), StringComparison.OrdinalIgnoreCase)
                || (IsLoopback(host) && IsLoopback(legacyHost?.Trim()));
        }

        private static bool IsLoopback(string? host)
        {
            return string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
                || (IPAddress.TryParse(host, out var ipAddress) && IPAddress.IsLoopback(ipAddress));
        }
    }
}
