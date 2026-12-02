using System.Diagnostics;
using System.IO;
using System.Windows;

namespace WindowsServicePlugin.ServiceManager
{
    /// <summary>
    /// MySQL 操作：安装、脚本执行、密码管理、用户管理
    /// </summary>
    public partial class ServiceManagerViewModel
    {
        private async Task MySqlInstallZipAsync()
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Filter = Properties.Resources.MySqlZipFilter,
                Title = Properties.Resources.SelectMySqlPackageDialog
            };
            if (dlg.ShowDialog() != true) return;

            string basePath = Config.BaseLocation;
            if (string.IsNullOrEmpty(basePath))
            {
                MessageBox.Show(Properties.Resources.MySqlInstallRootRequired, Properties.Resources.MySqlInstallTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            SetBusy(true, Properties.Resources.MySqlInstalling);
            try
            {
                if (!await CheckMySqlRuntimeAsync(dlg.FileName))
                    return;

                bool result = await MySqlManager.InstallFromZipViaServiceHostAsync(dlg.FileName, basePath, log.Info);
                if (result)
                {
                    log.Info("MySQL 安装成功");
                    SyncAllConfigs(false);
                    RefreshAll();
                }
                else
                {
                    log.Info("MySQL 安装失败");
                }
            }
            finally
            {
                SetBusy(false);
            }
        }

        private async Task RegisterExistingMySqlServiceAsync()
        {
            SetBusy(true, Properties.Resources.MySqlRegisteringViaHost);
            try
            {
                if (!MySqlManager.ResolveSavedMySqlBasePath(log.Info)
                    || !await CheckMySqlRuntimeAsync(MySqlManager.Helper.MysqldExePath))
                    return;

                bool ok = await MySqlManager.RegisterExistingServiceViaServiceHostAsync(log.Info).ConfigureAwait(true);
                if (ok)
                {
                    log.Info("MySQL 服务注册完成");
                }
                else
                {
                    log.Info("MySQL 服务注册失败");
                }
            }
            finally
            {
                SetBusy(false);
                RefreshAll();
            }
        }

        private async Task<bool> CheckMySqlRuntimeAsync(string mysqlPath)
        {
            string? message = await Task.Run(() => MySqlRuntimePrerequisite.GetValidationMessage(
                MySqlRuntimePrerequisite.ReadVersion(mysqlPath), MySqlRuntimePrerequisite.IsVc2013Installed()));
            if (message == null)
                return true;

            log.Info(message);
            ShowUiMessage(message, Properties.Resources.MySqlPrerequisiteTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        private async Task StartMySqlAsync()
        {
            SetBusy(true, Properties.Resources.MySqlStartingViaHost);
            try
            {
                bool ok = await MySqlManager.StartViaServiceHostAsync(log.Info).ConfigureAwait(true);
                log.Info(ok ? "MySQL 服务启动完成" : "MySQL 服务启动失败");
            }
            finally
            {
                SetBusy(false);
                RefreshAll();
            }
        }

        private async Task StopMySqlAsync()
        {
            SetBusy(true, Properties.Resources.MySqlStoppingViaHost);
            try
            {
                bool ok = await MySqlManager.StopViaServiceHostAsync(log.Info).ConfigureAwait(true);
                log.Info(ok ? "MySQL 服务停止完成" : "MySQL 服务停止失败");
            }
            finally
            {
                SetBusy(false);
                RefreshAll();
            }
        }

        private async Task UninstallMySqlAsync()
        {
            SetBusy(true, Properties.Resources.MySqlUninstallingViaHost);
            try
            {
                bool ok = await MySqlManager.UninstallViaServiceHostAsync(log.Info).ConfigureAwait(true);
                log.Info(ok ? "MySQL 服务卸载完成" : "MySQL 服务卸载失败");
            }
            finally
            {
                SetBusy(false);
                RefreshAll();
            }
        }

        private async Task RunSqlScriptAsync()
        {
            string filePath = MySqlManager.Config.SqlScriptPath;
            if (string.IsNullOrWhiteSpace(filePath))
            {
                ShowUiMessage(Properties.Resources.MySqlSqlScriptPathRequired, Properties.Resources.RunScript, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (!File.Exists(filePath))
            {
                ShowUiMessage(string.Format(Properties.Resources.MySqlSqlScriptNotFound, filePath), Properties.Resources.RunScript, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            MySqlManager.SetSqlScriptPath(filePath);
            SetBusy(true, Properties.Resources.MySqlRunningSqlScript);
            try
            {
                bool ok = await Task.Run(() => MySqlManager.ExecuteSqlFile(filePath, log.Info));
                log.Info(ok ? "SQL 脚本执行完成" : "SQL 脚本执行失败");
            }
            finally
            {
                SetBusy(false);
                RefreshAll();
            }
        }

        private async Task ResetDatabaseAsync()
        {
            if (string.IsNullOrWhiteSpace(MySqlManager.Config.RootPassword))
            {
                ShowUiMessage(Properties.Resources.MySqlResetRootPasswordRequired, Properties.Resources.ResetDatabase, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            string? sqlFilePath = MySqlServiceManager.ResolveResetDatabaseSqlPath();
            if (string.IsNullOrWhiteSpace(sqlFilePath))
            {
                ShowUiMessage(Properties.Resources.MySqlResetScriptMissing, Properties.Resources.ResetDatabase, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (string.IsNullOrWhiteSpace(MySqlManager.Config.Database))
            {
                ShowUiMessage(Properties.Resources.MySqlResetDatabaseRequired, Properties.Resources.ResetDatabase, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            string host = string.IsNullOrWhiteSpace(MySqlManager.Config.Host) ? "127.0.0.1" : MySqlManager.Config.Host.Trim();
            var confirm = ShowUiMessage(
                string.Format(Properties.Resources.MySqlResetConfirm, host, MySqlManager.GetConfiguredPort(Config.MySqlPort),
                    MySqlManager.Config.Database.Trim(), sqlFilePath),
                Properties.Resources.ResetDatabase,
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes)
                return;

            bool resetSucceeded = false;
            SetBusy(true, Properties.Resources.MySqlResetting);
            try
            {
                bool ok = await Task.Run(() => MySqlManager.ResetDatabaseFromServiceSql(log.Info));
                if (ok)
                {
                    log.Info("数据库重置完成");
                    SyncManagedServiceConfigs();
                    resetSucceeded = true;
                }
                else
                {
                    log.Info("数据库重置失败");
                    ShowUiMessage(Properties.Resources.MySqlResetNotCompleted, Properties.Resources.ResetDatabase, MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
            catch (Exception ex)
            {
                log.Error("数据库重置后的服务配置同步失败；请核对数据库和服务配置状态", ex);
                ShowUiMessage(Properties.Resources.MySqlResetSyncFailed, Properties.Resources.ResetDatabase, MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                SetBusy(false);
                RefreshAll();
            }

            if (resetSucceeded)
                await PromptForRestartsAfterResetAsync();
        }

        private async Task PromptForRestartsAfterResetAsync()
        {
            bool serviceRestartFailed = false;
            if (ShowUiMessage(Properties.Resources.MySqlRestartRegistrationCenterConfirm,
                    Properties.Resources.ResetDatabase, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            {
                SetBusy(true, Properties.Resources.MySqlRestartingRegistrationCenter);
                try
                {
                    bool restarted = await ServiceHostWindowsServiceController.ExecuteAsync(
                        "RegistrationCenterService", ServiceHostServiceOperation.Restart, log.Info, "注册中心服务");
                    serviceRestartFailed = !restarted;
                    if (!restarted)
                        ShowUiMessage(Properties.Resources.MySqlRegistrationCenterRestartFailed,
                            Properties.Resources.ResetDatabase, MessageBoxButton.OK, MessageBoxImage.Error);
                }
                catch (Exception ex)
                {
                    serviceRestartFailed = true;
                    log.Error("注册中心服务重启失败", ex);
                    ShowUiMessage(Properties.Resources.MySqlRegistrationCenterRestartFailed,
                        Properties.Resources.ResetDatabase, MessageBoxButton.OK, MessageBoxImage.Error);
                }
                finally
                {
                    SetBusy(false);
                    RefreshAll();
                }
            }

            string restartPrompt = serviceRestartFailed
                ? Properties.Resources.MySqlRestartApplicationAfterServiceFailureConfirm
                : Properties.Resources.MySqlRestartApplicationConfirm;
            if (ShowUiMessage(restartPrompt, Properties.Resources.ResetDatabase, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;

            try
            {
                string applicationPath = Path.ChangeExtension(Application.ResourceAssembly.Location, ".exe");
                Process? process = Process.Start(applicationPath, "-r");
                if (process == null)
                    throw new InvalidOperationException("未能创建新的应用进程。");
                Application.Current.Shutdown();
            }
            catch (Exception ex)
            {
                log.Error("ColorVision 重启失败", ex);
                ShowUiMessage(string.Format(Properties.Resources.MySqlApplicationRestartFailed, ex.Message), Properties.Resources.ResetDatabase, MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void DoApplyRootPassword()
        {
            if (MySqlManager.ApplyRootPassword(log.Info))
            {
                RefreshMySqlStatus();
            }
        }

        private void DoCreateOrUpdateUser()
        {
            if (MySqlManager.CreateOrUpdateUser(log.Info))
            {
                SyncAllConfigs(false);
                log.Info("业务用户配置已更新到 MySqlServiceConfig");
            }
        }

        private void GenerateRandomRootPassword()
        {
            MySqlManager.GenerateRandomRootPassword(log.Info);
        }

        private void BrowseSqlScriptPath()
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Filter = Properties.Resources.MySqlSqlScriptFilter,
                Title = Properties.Resources.MySqlSelectSqlScript,
                FileName = MySqlManager.Config.SqlScriptPath
            };
            if (dlg.ShowDialog() == true)
            {
                MySqlManager.SetSqlScriptPath(dlg.FileName);
            }
        }

        private void BrowseMySqlPath()
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Filter = "mysqld.exe|mysqld.exe",
                Title = Properties.Resources.MySqlSelectMysqld
            };
            if (dlg.ShowDialog() == true)
            {
                MySqlManager.SetManualBasePath(dlg.FileName);
                RefreshMySqlStatus();
            }
        }

        private static MessageBoxResult ShowUiMessage(string message, string caption, MessageBoxButton button, MessageBoxImage image)
        {
            var application = Application.Current;
            if (application == null)
                return MessageBox.Show(message, caption, button, image);

            var dispatcher = application.Dispatcher;
            return dispatcher.CheckAccess() ? ShowUiMessageCore(application, message, caption, button, image) : dispatcher.Invoke(() => ShowUiMessageCore(application, message, caption, button, image));
        }

        private static MessageBoxResult ShowUiMessageCore(Application application, string message, string caption, MessageBoxButton button, MessageBoxImage image)
        {
            var owner = application.GetActiveWindow();
            return owner == null ? MessageBox.Show(message, caption, button, image) : MessageBox.Show(owner, message, caption, button, image);
        }
    }
}
