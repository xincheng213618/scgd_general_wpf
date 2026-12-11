using ColorVision.Database;
using SqlSugar;
using System.IO;
using System.Reflection;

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
    public void VerifiedFullBackupTakesHostPortAndSchemaFromItsCapturedEndpoint()
    {
        string executablePath = Path.Combine(Path.GetTempPath(), $"mysqldump-test-{Guid.NewGuid():N}.exe");
        File.WriteAllBytes(executablePath, [0]);
        try
        {
            MySqlConnectedEndpoint? current = null;
            MySqlConnectedEndpoint CreateEndpoint(string host, int port, string schema) => new(
                endpoint => ReferenceEquals(endpoint, current),
                () => new SqlSugarClient(new ConnectionConfig
                {
                    ConnectionString = $"Server={host};Port={port};Database={schema};User ID=synthetic-user;Password=synthetic-password",
                    DbType = DbType.MySql,
                    IsAutoCloseConnection = true,
                }));

            var original = CreateEndpoint("original.invalid", 3317, "original_results");
            current = original;
            var dumpTarget = MySqlLocalServicesManager.CaptureVerifiedDumpConfig(original);
            current = CreateEndpoint("replacement.invalid", 3318, "replacement_results");
            Assert.False(original.IsCurrent);

            var startInfo = MySqlLocalServicesManager.CreateMysqlDumpStartInfo(executablePath, dumpTarget,
                ["t_scgd_measure_batch"], replaceExistingRows: false, dataOnly: false, forceTcp: true);

            Assert.Equal(["--no-defaults", "--user", "synthetic-user", "--host", "original.invalid", "--port", "3317",
                MySqlProtocolDefaults.DefaultCharacterSetArgument, "--protocol=TCP", "--", "original_results", "t_scgd_measure_batch"],
                startInfo.ArgumentList.ToArray());
            Assert.Equal("synthetic-password", startInfo.Environment["MYSQL_PWD"]);
        }
        finally
        {
            File.Delete(executablePath);
        }
    }

    [Fact]
    public void VerifiedFullBackupRejectsAConnectionThatCanRotateBetweenHosts()
    {
        MySqlConnectedEndpoint endpoint = new(_ => true, () => new SqlSugarClient(new ConnectionConfig
        {
            ConnectionString = "Server=first.invalid,second.invalid;Database=result_store;User ID=synthetic-user",
            DbType = DbType.MySql,
            IsAutoCloseConnection = true,
        }));

        Assert.Throws<InvalidOperationException>(() => MySqlLocalServicesManager.CaptureVerifiedDumpConfig(endpoint));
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

    [Fact]
    public void MySqlServiceImagePathDiscoversCommandLineToolsBesideServerExecutable()
    {
        string root = Directory.CreateTempSubdirectory("ColorVision MySQL Tools ").FullName;
        string bin = Directory.CreateDirectory(Path.Combine(root, "MySQL Server 8.0", "bin")).FullName;
        string mysqld = Path.Combine(bin, "mysqld.exe");
        string mysql = Path.Combine(bin, "mysql.exe");
        string mysqldump = Path.Combine(bin, "mysqldump.exe");
        File.WriteAllBytes(mysqld, [0]);
        File.WriteAllBytes(mysql, [0]);
        File.WriteAllBytes(mysqldump, [0]);

        try
        {
            MySqlLocalConfig config = new();

            bool configured = MySqlLocalServicesManager.TryConfigureMySqlToolPaths(
                config,
                $"\"{mysqld}\" --defaults-file=\"{Path.Combine(root, "my.ini")}\"");

            Assert.True(configured);
            Assert.Equal(mysqld, config.MysqldPath);
            Assert.Equal(mysql, config.MysqlPath);
            Assert.Equal(mysqldump, config.MysqldumpPath);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void BackupAndRestoreExposeExactSuccessfulPath()
    {
        MethodInfo backup = typeof(MySqlLocalServicesManager).GetMethod(nameof(MySqlLocalServicesManager.BackupAllMysql))!;
        MethodInfo restore = typeof(MySqlLocalServicesManager).GetMethod(nameof(MySqlLocalServicesManager.RestoreMysql))!;

        Assert.Equal(typeof(string), backup.ReturnType);
        Assert.Equal(typeof(string), restore.ReturnType);
    }

    [Theory]
    [InlineData(false, "导入数据库", "SQL 未完成导入，导入数据库失败")]
    [InlineData(true, "更新流程节点", "SQL 已导入，但更新流程节点失败")]
    [InlineData(true, "同步服务配置", "SQL 已导入，但同步服务配置失败")]
    [InlineData(true, "重启注册中心服务", "SQL 已导入，但重启注册中心服务失败")]
    public void RestoreFailureSummaryDistinguishesCompletedSqlImport(
        bool databaseImported,
        string currentStage,
        string expected)
    {
        Assert.Equal(expected, MySqlLocalServicesManager.BuildRestoreFailureSummary(databaseImported, currentStage));
    }

    [Fact]
    public async Task DatabaseMaintenanceGateSerializesOperationsAndAllowsNestedWork()
    {
        using ManualResetEventSlim firstEntered = new(false);
        using ManualResetEventSlim releaseFirst = new(false);
        TaskCompletionSource secondStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool firstFinishedWork = false;
        Task<int> first = Task.Run(() => MySqlLocalServicesManager.RunDatabaseMaintenance(() =>
        {
            firstEntered.Set();
            Assert.True(releaseFirst.Wait(TimeSpan.FromSeconds(5)));
            int result = MySqlLocalServicesManager.RunDatabaseMaintenance(() => 1);
            Volatile.Write(ref firstFinishedWork, true);
            return result;
        }));

        try
        {
            Assert.True(firstEntered.Wait(TimeSpan.FromSeconds(5)));
            Assert.False(MySqlLocalServicesManager.CanReuseBatchFrom(long.MaxValue));
            Task<int> second = Task.Run(() =>
            {
                secondStarted.SetResult();
                return MySqlLocalServicesManager.RunDatabaseMaintenance(() =>
                {
                    Assert.True(Volatile.Read(ref firstFinishedWork));
                    return 2;
                });
            });
            await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(second.IsCompleted);

            releaseFirst.Set();
            Assert.Equal(1, await first.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(2, await second.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(3, MySqlLocalServicesManager.RunDatabaseMaintenance(
                () => MySqlLocalServicesManager.RunDatabaseMaintenance(() => 3)));
        }
        finally
        {
            releaseFirst.Set();
        }
    }

    [Fact]
    public void WindowsServiceFactoryResetKeepsSystemSchemasAndSqlIdentifiersSafe()
    {
        MethodInfo buildDropSql = typeof(WindowsServicePlugin.ServiceManager.MySqlServiceManager)
            .GetMethod("BuildFactoryResetDropSql", BindingFlags.NonPublic | BindingFlags.Static)!;

        Assert.Equal("DROP DATABASE IF EXISTS `color_vision_4xx`",
            buildDropSql.Invoke(null, ["color_vision_4xx"]));
        Assert.Equal("DROP DATABASE IF EXISTS `customer``db`",
            buildDropSql.Invoke(null, ["customer`db"]));

        foreach (string name in new[] { "", "mysql", "INFORMATION_SCHEMA", "performance_schema", "sys" })
        {
            TargetInvocationException error = Assert.Throws<TargetInvocationException>(
                () => buildDropSql.Invoke(null, [name]));
            Assert.IsType<InvalidOperationException>(error.InnerException);
        }
    }

    [Fact]
    public void EngineUpdatesServiceMySqlConfigWithoutChangingUnrelatedSettings()
    {
        string configPath = Path.Combine(Path.GetTempPath(), $"mysql-config-{Guid.NewGuid():N}.config");
        File.WriteAllText(configPath, "<configuration><appSettings><add key=\"Host\" value=\"old\"/><add key=\"Port\" value=\"1\"/><add key=\"User\" value=\"old\"/><add key=\"Password\" value=\"old\"/><add key=\"Database\" value=\"old\"/><add key=\"Keep\" value=\"same\"/></appSettings></configuration>");
        try
        {
            MySqlDatabaseMaintenanceService.UpdateConfigFile(configPath, new MySqlConfig
            {
                Host = "127.0.0.1",
                Port = 3307,
                UserName = "cv",
                UserPwd = "secret",
                Database = "color_vision_4xx"
            });

            string updated = File.ReadAllText(configPath);
            Assert.Contains("key=\"Host\" value=\"127.0.0.1\"", updated, StringComparison.Ordinal);
            Assert.Contains("key=\"Port\" value=\"3307\"", updated, StringComparison.Ordinal);
            Assert.Contains("key=\"User\" value=\"cv\"", updated, StringComparison.Ordinal);
            Assert.Contains("key=\"Password\" value=\"secret\"", updated, StringComparison.Ordinal);
            Assert.Contains("key=\"Database\" value=\"color_vision_4xx\"", updated, StringComparison.Ordinal);
            Assert.Contains("key=\"Keep\" value=\"same\"", updated, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(configPath);
        }
    }

}
