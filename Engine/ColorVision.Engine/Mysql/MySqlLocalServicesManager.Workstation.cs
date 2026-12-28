using ColorVision.Engine;
using SqlSugar;
using System;
using System.IO;
using System.Threading.Tasks;

namespace ColorVision.Database;

public partial class MySqlLocalServicesManager
{
    internal static string ExportWorkstationSql(string destination, MySqlConfig confirmed)
    {
        return RunDatabaseMaintenance(() =>
        {
            var endpoint = MySqlControl.GetInstance().ConnectedEndpoint;
            MySqlConfig target = endpoint == null ? confirmed : CaptureVerifiedDumpConfig(endpoint);
            var expected = MySqlDatabaseTarget.From(confirmed);
            if (MySqlDatabaseTarget.From(target) != expected || MySqlDatabaseTarget.From(MySqlControl.Config) != expected)
                throw new InvalidOperationException("MySQL 目标与已确认的备份来源不同，请重新打开备份窗口。");
            if (endpoint != null) EnsureBackupEndpointCurrent(endpoint);

            // A scheduled export can run before the MySQL tools (including their history list) are ever opened.
            if (!File.Exists(Config.MysqldumpPath)) RefreshMySqlToolPathsFromServices();

            RunMysqlDumpAsync(destination, MigrationBackupTableNames, true, target, Config.MysqldumpPath, forceTcp: true).GetAwaiter().GetResult();
            // Dictionary SQL alone must not turn an empty dump into an apparently usable backup.
            if (new FileInfo(destination).Length == 0)
                throw new InvalidDataException("mysqldump 未导出迁移表，已停止生成工位备份。");
            string dependencies = BuildMigrationDictionaryDependencyStatements(MySqlControl.GetConnectionString(target),
                message => log.Info(message), requireSensorDependencies: true, requireDictionaryDependencies: true);
            if (!string.IsNullOrWhiteSpace(dependencies))
            {
                string script = MySqlProtocolDefaults.CreateScript("-- Referenced template dictionary dependencies", dependencies);
                File.AppendAllText(destination, Environment.NewLine + script, MySqlProtocolDefaults.ScriptEncoding);
            }
            if (endpoint != null) EnsureBackupEndpointCurrent(endpoint);
            return EngineLocalization.Format($"迁移备份 · {MigrationBackupTableNames.Count} 张表 · 含设备资源、相机授权");
        });
    }

    private string? BackupBeforeRestore(MySqlConfig target)
    {
        using var db = new SqlSugarClient(new ConnectionConfig
        {
            ConnectionString = MySqlControl.GetConnectionString(target),
            DbType = DbType.MySql,
            IsAutoCloseConnection = true
        });
        var tables = GetTableNames(db, target.Database);
        return tables.Count == 0 ? null : CreateMySqlBackup("BeforeRestore", tables, false, verifiedTarget: target);
    }
}
