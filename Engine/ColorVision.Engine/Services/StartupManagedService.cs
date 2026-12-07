using ColorVision.UI.ServiceHost;
using HandyControl.Controls;
using log4net;
using System;
using System.Threading.Tasks;
using System.Windows;

namespace ColorVision.Engine.Services;

internal static class StartupManagedService
{
    private static readonly ILog log = LogManager.GetLogger(typeof(StartupManagedService));

    internal static async Task<ServiceHostResponse> CheckAsync(string serviceName, bool wasInstalled = true)
    {
        ServiceHostResponse response;
        try
        {
            response = await ColorVisionServiceHostClient.Default.CheckAndRestoreServiceAsync(serviceName);
        }
        catch (Exception ex)
        {
            log.Warn($"检查和恢复服务失败：{serviceName}", ex);
            response = new ServiceHostResponse { Success = false, Message = ex.Message };
        }

        if (!response.Success && (wasInstalled || (string?)response.Data?["reason"] != "no_saved_registration"))
            NotifyFailure(serviceName, response.Message);
        return response;
    }

    internal static void NotifyFailure(string serviceName, string reason)
    {
        string message = EngineLocalization.Format($"服务 {serviceName}：{reason}");
        log.Warn(message);
        if (Application.Current?.Dispatcher is { HasShutdownStarted: false } dispatcher)
            _ = dispatcher.InvokeAsync(() => Growl.WarningGlobal(message));
    }
}
