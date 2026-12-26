using ColorVision.Engine.Services;
using SqlSugar;
using System;

namespace ColorVision.Engine.Templates;

/// <summary>Flow and POI catalogues use the configuration source selected for this workstation.</summary>
internal sealed class TemplateStorageSource(Func<bool>? connected, Func<SqlSugarClient>? openDatabase)
{
    internal static TemplateStorageSource Workstation { get; } = new(null, null);
    internal bool UseLocal => connected == null ? WorkstationConfiguration.UseLocal : !connected();

    internal TemplateDatabase CaptureDatabase()
    {
        if (UseLocal) throw new InvalidOperationException("当前工位使用本地配置，无法读写 MySQL 模板。");
        if (connected != null && openDatabase != null) return new(connected, openDatabase);
        var endpoint = WorkstationConfiguration.ConnectedEndpoint ?? throw TemplateDatabase.Unavailable();
        return new(() => (connected?.Invoke() ?? true) && ReferenceEquals(endpoint, WorkstationConfiguration.ConnectedEndpoint),
            openDatabase ?? endpoint.CreateDbClient);
    }
}

/// <summary>Retain the endpoint that supplied a template. A stale editor must re-open before writing.</summary>
internal sealed class TemplateDatabase(Func<bool> isCurrent, Func<SqlSugarClient> openDatabase)
{
    internal bool IsCurrent => isCurrent();
    internal SqlSugarClient Open() => IsCurrent ? openDatabase() : throw Unavailable();
    internal static InvalidOperationException Unavailable() =>
        new("工位模板的原 MySQL 连接不可用，请恢复连接并重新打开模板。");
}
