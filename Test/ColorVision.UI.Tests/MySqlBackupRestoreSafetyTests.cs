using ColorVision.Database;
using System.IO;

namespace ColorVision.UI.Tests;

public sealed class MySqlBackupRestoreSafetyTests
{
    [Fact]
    public void MainBackupAndRestoreArgumentsUseUtf8Mb4AndKeepPasswordOutOfCommandLine()
    {
        string executablePath = Path.Combine(Path.GetTempPath(), $"mysql-test-{Guid.NewGuid():N}.exe");
        File.WriteAllBytes(executablePath, [0]);
        try
        {
            MySqlConfig config = new()
            {
                UserName = "operator name",
                UserPwd = "secret with spaces & symbols",
                Host = "127.0.0.1",
                Port = 3307,
                Database = "colorvision",
            };

            var startInfo = MySqlLocalServicesManager.CreateMySqlProcessStartInfo(executablePath, config, redirectStandardInput: true);
            string[] arguments = startInfo.ArgumentList.ToArray();

            Assert.False(startInfo.UseShellExecute);
            Assert.True(startInfo.RedirectStandardInput);
            Assert.True(startInfo.RedirectStandardOutput);
            Assert.True(startInfo.RedirectStandardError);
            Assert.All(arguments, argument => Assert.DoesNotContain(config.UserPwd, argument, StringComparison.Ordinal));
            Assert.DoesNotContain(arguments, argument => argument.StartsWith("--password", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(config.UserPwd, startInfo.Environment["MYSQL_PWD"]);
            Assert.Equal(["--user", config.UserName, "--host", config.Host, "--port", "3307", MySqlProtocolDefaults.DefaultCharacterSetArgument], arguments);

            config.Database = string.Empty;
            Assert.Throws<InvalidOperationException>(() =>
                MySqlLocalServicesManager.CreateMySqlProcessStartInfo(executablePath, config, redirectStandardInput: true));
            config.Database = "color_vision_4xx";
            var installStartInfo = MySqlLocalServicesManager.CreateMySqlProcessStartInfo(executablePath, config, redirectStandardInput: true);
            Assert.DoesNotContain(config.Database, installStartInfo.ArgumentList);
        }
        finally
        {
            File.Delete(executablePath);
        }
    }

    [Fact]
    public void SharedScriptRendererUsesUtf8Mb4BeforeBusinessSql()
    {
        const string dependencySql = "UPDATE sample SET `name` = '通用传感器';";

        string sql = MySqlProtocolDefaults.CreateScript("-- dependencies", dependencySql);

        int setNamesIndex = sql.IndexOf(MySqlProtocolDefaults.SetNamesStatement, StringComparison.Ordinal);
        int dependencyIndex = sql.IndexOf(dependencySql, StringComparison.Ordinal);
        Assert.Equal(0, setNamesIndex);
        Assert.True(dependencyIndex > setNamesIndex);
        Assert.Equal("utf8mb4", MySqlProtocolDefaults.CharacterSet);
    }
}
