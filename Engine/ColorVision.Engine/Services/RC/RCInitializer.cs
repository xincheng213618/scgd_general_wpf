#pragma warning disable
using ColorVision.Common.MVVM;
using ColorVision.Common.Utilities;
using ColorVision.Engine.MQTT;
using ColorVision.Engine.Templates;
using ColorVision.UI;
using ColorVision.UI.ServiceHost;
using log4net;
using log4net.Util;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using System.Windows;

namespace ColorVision.Engine.Services.RC
{

    public static class ServiceManagerUitl
    {
        /// <summary>
        /// 根据服务名获取服务的可执行文件路径（安装路径）
        /// </summary>
        public static string? GetServiceExecutablePath(string serviceName)
        {
            string regPath = $@"SYSTEM\CurrentControlSet\Services\{serviceName}";
            using (var key = Registry.LocalMachine.OpenSubKey(regPath))
            {
                if (key == null) return null;
                return ParseExecutablePath(key.GetValue("ImagePath") as string);
            }
        }

        internal static string? ParseExecutablePath(string? command)
        {
            if (string.IsNullOrWhiteSpace(command)) return null;
            string path = command.Trim();
            if (path[0] == '"')
            {
                int closingQuote = path.IndexOf('"', 1);
                return closingQuote > 1 ? path[1..closingQuote] : null;
            }

            // Older service installers left paths containing spaces unquoted. Ignore .exe inside a directory name.
            for (int start = 0; start < path.Length;)
            {
                int index = path.IndexOf(".exe", start, StringComparison.OrdinalIgnoreCase);
                if (index < 0) break;
                int end = index + 4;
                if (end == path.Length || char.IsWhiteSpace(path[end])) return path[..end];
                start = end;
            }
            int separator = path.IndexOfAny([' ', '\t']);
            return separator < 0 ? path : path[..separator];
        }
    }

    public class ServiceConfig : ViewModelBase, IConfig
    {
        public static ServiceConfig Instance => ConfigService.Instance.GetRequiredService<ServiceConfig>();

        public string RegistrationCenterService { get; set; } 
        public string CVMainService_dev { get; set; }
        public string CVMainService_x64 { get; set; }

        public ServiceInfo RegistrationCenterServiceInfo { get => _registrationCenterServiceInfo; set => SetProperty(ref _registrationCenterServiceInfo, value); }
        private ServiceInfo _registrationCenterServiceInfo = new();
        internal Version RegistrationCenterVersion =>
            Version.TryParse(RegistrationCenterServiceInfo.FileVersion, out Version? version) ? version : new Version();

        public ServiceInfo CVMainService_devInfo { get => _cvMainServiceDevInfo; set => SetProperty(ref _cvMainServiceDevInfo, value); }
        private ServiceInfo _cvMainServiceDevInfo = new();

        public ServiceInfo CVMainService_x64Info { get => _cvMainServiceX64Info; set => SetProperty(ref _cvMainServiceX64Info, value); }
        private ServiceInfo _cvMainServiceX64Info = new();

        public void RefreshInstalledServices()
        {
            RegistrationCenterServiceInfo = ServiceInfo.FromServiceName("RegistrationCenterService");
            CVMainService_devInfo = ServiceInfo.FromServiceName("CVMainService_dev");
            CVMainService_x64Info = ServiceInfo.FromServiceName("CVMainService_x64");

            // 服务掉线/被 Windows 更新移除时，不能用空路径覆盖之前保存的可执行文件路径。
            UpdateSavedServicePath(RegistrationCenterServiceInfo, path => RegistrationCenterService = path);
            UpdateSavedServicePath(CVMainService_devInfo, path => CVMainService_dev = path);
            UpdateSavedServicePath(CVMainService_x64Info, path => CVMainService_x64 = path);
        }

        private static void UpdateSavedServicePath(ServiceInfo serviceInfo, Action<string> updatePath)
        {
            if (serviceInfo.Exists && File.Exists(serviceInfo.ExecutablePath))
                updatePath(serviceInfo.ExecutablePath);
        }
    }




    public class RCInitializer : ServiceRecoveryInitializer, IInitializerDependencies
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(RCInitializer));


        public override string Name => nameof(RCInitializer);
        public override int Order => 4;
        public System.Collections.Generic.IReadOnlyCollection<string> Dependencies => [nameof(MQTT.MqttInitializer), nameof(MySqlInitializer)];


        public async Task SetServiceConfig()
        {
            await Task.Delay(1000);
            ServiceConfig.Instance.RefreshInstalledServices();
        }

        public override async Task InitializeAsync()
        {
            const string registrationCenter = nameof(ServiceConfig.RegistrationCenterService);
            ServiceConfig configuration = ServiceConfig.Instance;
            ServiceHostResponse registration = ServiceHostAvailable
                ? await StartupManagedService.CheckAsync(registrationCenter, !string.IsNullOrWhiteSpace(configuration.RegistrationCenterService))
                : null;

            try
            {
                MqttRCService service = MqttRCService.GetInstance();
                if (!await service.Connect() && registration?.Success == true)
                {
                    if ((bool?)registration.Data?["running"] != true)
                    {
                        ServiceHostResponse started = await ColorVisionServiceHostClient.Default.StartServiceAsync(
                            registrationCenter, timeout: TimeSpan.FromSeconds(60));
                        if (started.Success)
                            await service.Connect();
                        else
                            StartupManagedService.NotifyFailure(registrationCenter, started.Message);
                    }
                    else
                    {
                        await service.Connect();
                    }
                }
            }
            catch (Exception ex)
            {
                log.Warn("启动阶段连接或启动注册中心失败。", ex);
            }

            if (ServiceHostAvailable)
            {
                await Task.WhenAll(
                    StartupManagedService.CheckAsync(nameof(ServiceConfig.CVMainService_x64), !string.IsNullOrWhiteSpace(configuration.CVMainService_x64)),
                    StartupManagedService.CheckAsync(nameof(ServiceConfig.CVMainService_dev), !string.IsNullOrWhiteSpace(configuration.CVMainService_dev)));
            }
            _ = Task.Run(SetServiceConfig);
        }
    }
}
