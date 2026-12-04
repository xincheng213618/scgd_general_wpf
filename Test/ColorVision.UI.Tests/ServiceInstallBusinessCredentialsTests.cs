using ColorVision.Database;
using System.Reflection;
using WindowsServicePlugin.ServiceManager;

namespace ColorVision.UI.Tests;

public sealed class ServiceInstallBusinessCredentialsTests
{
    private static readonly Type Credentials = typeof(MySqlServiceManager).Assembly.GetType(
        "WindowsServicePlugin.ServiceManager.ServiceInstallBusinessCredentials", throwOnError: true)!;

    [Theory]
    [InlineData("custom_user", "custom_user", "127.0.0.1", "127.0.0.1")]
    [InlineData("cv", "old_business_user", "localhost", "127.0.0.1")]
    [InlineData("cv", "old_business_user", "127.0.0.1", "::1")]
    public void LegacyCredentialsKeepTheBusinessUserAndPasswordTogether(
        string configuredUser, string legacyUser, string configuredHost, string legacyHost)
    {
        var config = new MySqlServiceConfig
        {
            AppUser = configuredUser,
            Host = configuredHost,
            Port = 3307,
            Database = "color_vision_4xx",
        };
        var legacy = new MySqlConfig
        {
            UserName = legacyUser,
            UserPwd = "legacy password with spaces",
            Host = legacyHost,
            Port = 3307,
            Database = "color_vision",
        };

        var pair = FindLegacyCredentials(config, legacy, config.Port);

        Assert.Equal<(string User, string Password)?>((legacy.UserName, legacy.UserPwd), pair);
    }

    [Theory]
    [InlineData("custom_user", "another_user", "legacy-password", "localhost", 3306)]
    [InlineData("cv", "ROOT", "root-password", "localhost", 3306)]
    [InlineData("cv", " ", "legacy-password", "localhost", 3306)]
    [InlineData("cv", "cv", "", "localhost", 3306)]
    [InlineData("cv", "cv", "   ", "localhost", 3306)]
    [InlineData("cv", "cv", "legacy-password", "other-host", 3306)]
    [InlineData("cv", "cv", "legacy-password", "localhost", 3307)]
    public void UnusableLegacyCredentialsAreIgnored(
        string configuredUser, string legacyUser, string password, string host, int port)
    {
        var config = new MySqlServiceConfig { AppUser = configuredUser };
        var legacy = new MySqlConfig { UserName = legacyUser, UserPwd = password, Host = host, Port = port };

        Assert.Null(FindLegacyCredentials(config, legacy, config.Port));
    }

    [Fact]
    public void ConfiguredCredentialsTakePrecedenceOverLegacyCredentials()
    {
        var config = new MySqlServiceConfig { AppUser = "cv", AppPassword = " configured password " };
        var legacy = new MySqlConfig { UserName = "old_business_user", UserPwd = "legacy-password" };

        Assert.Null(FindLegacyCredentials(config, legacy, config.Port));
        Assert.Equal((config.AppUser, config.AppPassword), ResolveCredentials(config));
    }

    [Theory]
    [InlineData("", "", "cv")]
    [InlineData("cv", "", "cv")]
    [InlineData("custom_user", "   ", "custom_user")]
    [InlineData("ROOT", "root-password-prefix", "cv")]
    public void MissingOrRootBusinessCredentialsGetANewPassword(string user, string password, string expectedUser)
    {
        var config = new MySqlServiceConfig
        {
            AppUser = user,
            AppPassword = password,
            RootPassword = "root-password-prefix",
        };

        var credentials = ResolveCredentials(config);

        Assert.Equal(expectedUser, credentials.User);
        AssertGeneratedPassword(credentials.Password);
        Assert.NotEqual(config.RootPassword, credentials.Password);
    }

    [Fact]
    public void ClearingThePasswordDraftGeneratesAPasswordForTheConfiguredUser()
    {
        var config = new MySqlServiceConfig { AppUser = "custom_user", AppPassword = "stored-password" };

        var credentials = ResolveCredentials(config, "");

        Assert.Equal(config.AppUser, credentials.User);
        AssertGeneratedPassword(credentials.Password);
        Assert.Equal("stored-password", config.AppPassword);
    }

    [Fact]
    public void ExplicitPasswordDraftTakesPrecedenceOverTheSavedPassword()
    {
        var config = new MySqlServiceConfig { AppUser = "custom_user", AppPassword = "stored-password" };

        var credentials = ResolveCredentials(config, " typed password ");

        Assert.Equal(("custom_user", " typed password "), credentials);
        Assert.Equal("stored-password", config.AppPassword);
    }

    private static void AssertGeneratedPassword(string password)
    {
        Assert.Equal(20, password.Length);
        Assert.Contains(password, char.IsUpper);
        Assert.Contains(password, char.IsLower);
        Assert.Contains(password, char.IsDigit);
        Assert.Contains(password, character => char.IsPunctuation(character) || char.IsSymbol(character));
    }

    private static (string User, string Password)? FindLegacyCredentials(MySqlServiceConfig config, MySqlConfig legacy, int port)
    {
        return ((string User, string Password)?)GetMethod("TryGetLegacyCredentials").Invoke(null, [config, legacy, port]);
    }

    private static (string User, string Password) ResolveCredentials(MySqlServiceConfig config, string? passwordOverride = null)
    {
        return ((string User, string Password))GetMethod("Resolve").Invoke(null, [config, passwordOverride])!;
    }

    private static MethodInfo GetMethod(string name) => Credentials.GetMethod(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;
}
