using ColorVision.Database;
using System;
using System.Threading.Tasks;

namespace ColorVision.Engine.Backup;

public sealed class MySqlBackupProvider : IWorkstationBackupProvider
{
    internal const string Key = "mysql";
    public string Id => Key;
    public int Order => 0;
    public string Title => EngineLocalization.Get("MySQL 数据库");
    public string Description => EngineLocalization.Get("按备份范围执行 SQL，可能覆盖设备、相机授权和其他项目共用的模板。");

    // Keep the target displayed to the operator independent of any settings inside the backup.
    private MySqlDatabaseTarget? target;
    internal MySqlDatabaseTarget Target => target ??= MySqlDatabaseTarget.From(MySqlControl.Config);

    private MySqlConfig ConfirmTarget()
    {
        var configured = MySqlControl.Config;
        var config = MySqlDatabaseMaintenanceService.CloneConfig(configured, configured.Database);
        var endpoint = MySqlControl.GetInstance().ConnectedEndpoint;
        if (MySqlDatabaseTarget.From(config) != Target || string.IsNullOrWhiteSpace(config.Database) ||
            string.IsNullOrWhiteSpace(config.Host) || config.Host.Contains(',') || config.Port is < 1 or > 65535 ||
            (endpoint?.DatabaseTarget is { } connected && connected != Target))
            throw new InvalidOperationException("MySQL 目标未设置或已更改，请重新确认单一目标库。");
        return config;
    }

    public Task<string> ExportAsync(WorkstationBackupRequest request)
    {
        var config = ConfirmTarget();
        return Task.Run(() => MySqlLocalServicesManager.ExportWorkstationSql(request.Destination, config));
    }

    public void PrepareRestore(string payloadPath, WorkstationRestorePlan plan)
    {
        var config = ConfirmTarget();
        plan.Describe(EngineLocalization.Format($"将导入到 {Target.Host}:{Target.Port} / {Target.Database}，同步已安装服务的 MySql.config 并重启注册中心。"));
        plan.Describe(EngineLocalization.Get("请确认目标库并暂停写入。共用此库的其他工位也会受到影响。"));
        plan.AddOperation(Title, report => MySqlLocalServicesManager.GetInstance()
            .RestoreWorkstationDatabaseAsync(payloadPath, config, !plan.IsLegacySql, report));
    }
}
