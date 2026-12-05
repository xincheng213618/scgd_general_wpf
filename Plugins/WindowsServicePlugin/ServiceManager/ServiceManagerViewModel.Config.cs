using ColorVision.Database;
using ColorVision.Engine.Services.RC;
using MySqlConnector;
using System.IO;
using System.Windows;
using System.Xml.Linq;

namespace WindowsServicePlugin.ServiceManager
{
    /// <summary>
    /// 配置同步：从当前系统配置写入服务 cfg 目录
    /// </summary>
    public partial class ServiceManagerViewModel
    {
        private const string MonitorServices = "MySQL,CVMainService_x64,CVMainService_dev";
        private static readonly string[] MainServiceFolders = ["CVMainWindowsService_x64", "CVMainWindowsService_dev", "TPAWindowsService", "TPAWindowsService32", "CVFlowWindowsService"];

        private void UpdateConfig()
        {
            try
            {
                log.Info("开始更新配置...");
                string baseLocation = Config.BaseLocation;
                if (string.IsNullOrEmpty(baseLocation) || !Directory.Exists(baseLocation))
                {
                    MessageBox.Show(Properties.Resources.ConfigMissingInstallRoot, Properties.Resources.UpdateConfig, MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                SyncAllConfigs(false);

                log.Info("配置更新完成");

                if (MessageBox.Show(Properties.Resources.ConfigRestartRegistrationCenterConfirm, Properties.Resources.UpdateConfig, MessageBoxButton.YesNo) == MessageBoxResult.Yes)
                {
                    _ = Task.Run(async () =>
                    {
                        bool restarted = await ServiceHostWindowsServiceController
                            .ExecuteAsync("RegistrationCenterService", ServiceHostServiceOperation.Restart, log.Info, "注册中心服务")
                            .ConfigureAwait(true);
                        if (restarted)
                            log.Info("注册中心服务已重启");
                        Application.Current?.Dispatcher.Invoke(() => RefreshAll());
                    });
                }
            }
            catch (Exception ex)
            {
                log.Info($"配置更新失败: {ex.Message}");
                log.Error("配置更新失败", ex);
            }
        }

        public void ApplyConfigAndRefreshAfterInstall()
        {
            try
            {
                string baseLocation = Config.BaseLocation;
                if (string.IsNullOrEmpty(baseLocation) || !Directory.Exists(baseLocation))
                    throw new DirectoryNotFoundException($"安装根目录不存在: {baseLocation}");

                SyncAllConfigs(false);
                log.Info("已执行安装后配置同步(UpdateConfig)");
                Application.Current?.Dispatcher.Invoke(() => RefreshAll());
            }
            catch (Exception ex)
            {
                log.Info($"安装后配置同步失败: {ex.Message}");
                throw;
            }
        }

        private void SyncManagedServiceConfigs()
        {
            MySqlManager.ApplyDatabaseName(MySqlServiceConfig.Instance.Database);

            string baseLocation = ResolveManagedServiceInstallRoot() ?? Config.BaseLocation;
            if (string.IsNullOrWhiteSpace(baseLocation) || !Directory.Exists(baseLocation))
                return;

            string regDir = Path.Combine(baseLocation, "RegWindowsService");
            if (Directory.Exists(regDir))
            {
                UpdateRegistrationCenterMonitorServices(MonitorServices);
                UpdateServiceConfigFiles(regDir, isRC: true, monitorServices: MonitorServices);
            }

            foreach (var folderName in MainServiceFolders)
            {
                string svcDir = Path.Combine(baseLocation, folderName);
                if (!Directory.Exists(svcDir)) continue;

                UpdateServiceConfigFiles(svcDir, isRC: false, monitorServices: null);
            }
        }

        private void SyncMySqlCredentials()
        {
            MySqlManager.ApplyDatabaseName(MySqlManager.Config.Database);

            string baseLocation = ResolveManagedServiceInstallRoot() ?? Config.BaseLocation;
            if (string.IsNullOrWhiteSpace(baseLocation) || !Directory.Exists(baseLocation))
                return;

            UpdateMysqlCfgFile(Path.Combine(baseLocation, "RegWindowsService", "cfg", "MySql.config"));
            foreach (string folderName in MainServiceFolders)
                UpdateMysqlCfgFile(Path.Combine(baseLocation, folderName, "cfg", "MySql.config"));
        }

        private void UpdateRegistrationCenterMonitorServices(string monitorServices)
        {
            using var connection = new MySqlConnection(MySqlControl.GetConnectionString(MySqlSetting.Instance.MySqlConfig, timeout: 5));
            connection.Open();
            using var transaction = connection.BeginTransaction(System.Data.IsolationLevel.Serializable);
            RegistrationCenterMonitorConfiguration.UpdateDatabaseServices(connection, transaction, MqttRCService.RCNodeName, _ => monitorServices);
            transaction.Commit();
            log.Info($"更新注册中心数据库监控服务: {monitorServices}");
        }

        private void UpdateServiceConfigFiles(string serviceDir, bool isRC, string? monitorServices)
        {
            string cfgDir = Path.Combine(serviceDir, "cfg");
            UpdateMysqlCfgFile(Path.Combine(cfgDir, "MySql.config"));
            UpdateMqttCfgFile(Path.Combine(cfgDir, "MQTT.config"));
            UpdateWinServiceCfgFile(Path.Combine(cfgDir, "WinService.config"), isRC, monitorServices);
            UpdateLog4NetConfigFiles(serviceDir);
        }

        private string? ResolveManagedServiceInstallRoot()
        {
            var candidates = new List<string>();

            void AddCandidate(string? path)
            {
                if (string.IsNullOrWhiteSpace(path))
                    return;

                try
                {
                    string fullPath = Path.GetFullPath(path);
                    if (Directory.Exists(fullPath) && !candidates.Contains(fullPath, StringComparer.OrdinalIgnoreCase))
                    {
                        candidates.Add(fullPath);
                    }
                }
                catch
                {
                }
            }

            AddCandidate(Config.BaseLocation);
            if (!string.IsNullOrWhiteSpace(Config.BaseLocation))
            {
                AddCandidate(Path.Combine(Config.BaseLocation, "CVWindowsService"));
            }

            foreach (string serviceName in new[] { "RegistrationCenterService", "CVMainService_x64", "CVMainService_dev" })
            {
                string? exePath = WinServiceHelper.GetServiceInstallPath(serviceName);
                string? root = string.IsNullOrWhiteSpace(exePath) ? null : Directory.GetParent(exePath)?.Parent?.FullName;
                AddCandidate(root);
            }

            return candidates.FirstOrDefault(IsManagedServiceRoot);
        }

        private static bool IsManagedServiceRoot(string path)
        {
            return Directory.Exists(Path.Combine(path, "RegWindowsService"))
                || Directory.Exists(Path.Combine(path, "CVMainWindowsService_x64"))
                || Directory.Exists(Path.Combine(path, "CVMainWindowsService_dev"));
        }

        private void UpdateMysqlCfgFile(string configPath)
        {
            if (!File.Exists(configPath)) return;
            try
            {
                MySqlDatabaseMaintenanceService.UpdateConfigFile(configPath, MySqlSetting.Instance.MySqlConfig);
                log.Info($"更新 MySQL 配置: {configPath}");
            }
            catch (Exception ex)
            {
                log.Info($"更新 MySQL 配置失败: {ex.Message}");
                throw;
            }
        }

        private void UpdateLog4NetConfigFiles(string serviceDir)
        {
            foreach (string configPath in EnumerateServiceConfigFiles(serviceDir))
            {
                UpdateLog4NetConfigFile(configPath);
            }
        }

        private static IEnumerable<string> EnumerateServiceConfigFiles(string serviceDir)
        {
            foreach (string dir in new[] { serviceDir, Path.Combine(serviceDir, "cfg") })
            {
                if (!Directory.Exists(dir)) continue;

                foreach (string filePath in Directory.EnumerateFiles(dir, "*log4net*.config", SearchOption.TopDirectoryOnly))
                    yield return filePath;
            }
        }

        private void UpdateLog4NetConfigFile(string configPath)
        {
            try
            {
                var doc = XDocument.Load(configPath);
                var log4net = doc.Root?.Name.LocalName == "log4net" ? doc.Root : doc.Descendants().FirstOrDefault(element => element.Name.LocalName == "log4net");
                if (log4net == null) return;

                bool changed = false;
                foreach (var level in log4net.Descendants().Where(IsLoggerLevelElement))
                {
                    if (string.Equals(level.Attribute("value")?.Value, "ALL", StringComparison.OrdinalIgnoreCase)) continue;

                    level.SetAttributeValue("value", "ALL");
                    changed = true;
                }

                if (!changed) return;

                doc.Save(configPath);
                log.Info($"更新 log4net 配置: {configPath}");
            }
            catch (Exception ex)
            {
                log.Info($"更新 log4net 配置失败: {configPath}, {ex.Message}");
                throw;
            }
        }

        private static bool IsLoggerLevelElement(XElement element)
        {
            string parentName = element.Parent?.Name.LocalName ?? string.Empty;
            return element.Name.LocalName == "level" && (parentName == "root" || parentName == "logger");
        }

        private void UpdateMqttCfgFile(string configPath)
        {
            if (!File.Exists(configPath)) return;
            try
            {
                var doc = XDocument.Load(configPath);
                var settings = doc.Element("configuration")?.Element("appSettings")?.Elements("add");
                if (settings == null)
                    throw new InvalidDataException($"MQTT.config 缺少 appSettings: {configPath}");

                foreach (var setting in settings)
                {
                    var key = setting.Attribute("key")?.Value;
                    if (key == null) continue;
                    string? value = key switch
                    {
                        "Host" => ColorVision.Engine.MQTT.MQTTControl.Host,
                        "Port" => ColorVision.Engine.MQTT.MQTTControl.Port.ToString(),
                        "User" or "Password" => string.Empty,
                        _ => null
                    };
                    if (value != null)
                        setting.SetAttributeValue("value", value);
                }
                doc.Save(configPath);
                log.Info($"更新 MQTT 配置: {configPath}");
            }
            catch (Exception ex)
            {
                log.Info($"更新 MQTT 配置失败: {ex.Message}");
                throw;
            }
        }

        private void UpdateWinServiceCfgFile(string configPath, bool isRC, string? monitorServices)
        {
            if (!File.Exists(configPath)) return;
            try
            {
                var doc = XDocument.Load(configPath);
                var settings = doc.Element("configuration")?.Element("appSettings")?.Elements("add");
                if (settings == null)
                    throw new InvalidDataException($"WinService.config 缺少 appSettings: {configPath}");

                if (isRC && monitorServices != null)
                    RegistrationCenterMonitorConfiguration.SetMonitorServices(doc, monitorServices);
                foreach (var setting in settings)
                {
                    var key = setting.Attribute("key")?.Value;
                    if (key == null) continue;
                    string? value = key switch
                    {
                        "RCNodeName" => MqttRCService.RCNodeName,
                        "NodeName" when isRC => MqttRCService.RCNodeName,
                        "NodeAppId" => MqttRCService.AppId,
                        "NodeKey" => MqttRCService.AppSecret,
                        "Monitor.Services" when isRC => monitorServices,
                        "Monitor.UIServices" when isRC => string.Empty,
                        _ => null
                    };
                    if (value != null)
                        setting.SetAttributeValue("value", value);
                }
                doc.Save(configPath);
                log.Info($"更新 WinService 配置: {configPath}");
            }
            catch (Exception ex)
            {
                log.Info($"更新 WinService 配置失败: {ex.Message}");
                throw;
            }
        }

        private void SyncAllConfigs(bool restartRegistrationCenter)
        {
            string baseLocation = Config.BaseLocation;
            if (string.IsNullOrWhiteSpace(baseLocation) || !Directory.Exists(baseLocation))
                return;

            SyncManagedServiceConfigs();

            if (restartRegistrationCenter)
            {
                ServiceHostWindowsServiceController
                    .ExecuteAsync("RegistrationCenterService", ServiceHostServiceOperation.Restart, log.Info, "注册中心服务")
                    .GetAwaiter()
                    .GetResult();
            }
        }

    }
}
