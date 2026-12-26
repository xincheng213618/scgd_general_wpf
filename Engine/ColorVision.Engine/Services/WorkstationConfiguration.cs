using ColorVision.Database;
using System;

namespace ColorVision.Engine.Services;

public static class WorkstationConfiguration
{
    public static MySqlConnectedEndpoint? ConnectedEndpoint => MySqlControl.GetInstance().ConnectedEndpoint;
    public static bool UseLocal => ConnectedEndpoint == null;

    internal static MySqlConnectedEndpoint RequireEndpoint() => ConnectedEndpoint
        ?? throw new InvalidOperationException("当前工位的配置数据库未连接。");
}
