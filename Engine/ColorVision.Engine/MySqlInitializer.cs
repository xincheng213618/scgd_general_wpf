using ColorVision.Database;
using ColorVision.UI;
using ColorVision.UI.ServiceHost;
using ColorVision.Engine.Services;
using log4net;
using System;
using System.Threading.Tasks;
using System.Windows;

namespace ColorVision.Engine
{
    public class MySqlInitializer : ServiceRecoveryInitializer, IInitializerDependencies
    {
        private const string DefaultMySqlServiceName = "MySQL";
        private static readonly ILog log = LogManager.GetLogger(typeof(MySqlInitializer));

        public override string Name => nameof(MySqlInitializer);
        public override int Order => 1;
        public System.Collections.Generic.IReadOnlyCollection<string> Dependencies => [];

        public override async Task InitializeAsync()
        {
            WorkstationConfiguration.BeginStartup();
            try
            {
                MySqlConnectionAttempt attempt = await MySqlControl.GetInstance().ConnectWithOutcomeAsync();
                if (ServiceHostAvailable && attempt.IsCurrent && IsLocalMySqlHost(attempt.Host))
                    await TryRepairLocalMySqlViaServiceHostAsync(attempt);
            }
            finally
            {
                WorkstationConfiguration.CompleteStartup();
            }
        }

        internal static bool ShouldRepairLocalConnection(MySqlConnectionAttempt attempt) =>
            attempt.Outcome == MySqlConnectOutcome.Failed && attempt.IsCurrent && IsLocalMySqlHost(attempt.Host);

        private static bool IsLocalMySqlHost(string? host)
        {
            return string.Equals(host, "127.0.0.1", StringComparison.OrdinalIgnoreCase)
                || string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase);
        }

        private static async Task TryRepairLocalMySqlViaServiceHostAsync(MySqlConnectionAttempt attempt)
        {
            string serviceName = ResolveMySqlServiceName(MySqlLocalConfig.Instance.ServiceName);

            try
            {
                ServiceHostResponse check = await StartupManagedService.CheckAsync(serviceName);
                if (!check.Success || !ShouldRepairLocalConnection(attempt))
                    return;

                bool running = (bool?)check.Data?["running"] == true;
                if (running && (bool?)check.Data?["installed"] == true)
                    return;
                if (!running)
                {
                    ServiceHostResponse started = await ColorVisionServiceHostClient.Default.StartServiceAsync(
                        serviceName, timeout: TimeSpan.FromSeconds(60));
                    if (!started.Success)
                    {
                        StartupManagedService.NotifyFailure(serviceName, started.Message);
                        return;
                    }
                }
                await RetryAfterLocalRepairAsync(attempt, "MySQL服务已启动，但数据库仍无法连接。");
            }
            catch (Exception ex)
            {
                log.Warn("启动阶段连接或启动 MySQL 失败。", ex);
                StartupManagedService.NotifyFailure(serviceName, ex.Message);
            }
        }

        // A missing service still needs to be restored under the saved identity.
        internal static string ResolveMySqlServiceName(string? configuredName) =>
            string.IsNullOrWhiteSpace(configuredName) ? DefaultMySqlServiceName : configuredName.Trim();

        private static async Task RetryAfterLocalRepairAsync(MySqlConnectionAttempt attempt, string failureMessage)
        {
            async Task<MySqlConnectionAttempt?> ConnectIfCurrentAsync() => attempt.IsCurrent
                ? await MySqlControl.GetInstance().ConnectWithOutcomeAsync()
                : null;

            var dispatcher = Application.Current?.Dispatcher;
            MySqlConnectionAttempt? retry = dispatcher == null || dispatcher.CheckAccess()
                ? await ConnectIfCurrentAsync()
                : await dispatcher.InvokeAsync(ConnectIfCurrentAsync).Task.Unwrap();
            if (retry is { Outcome: MySqlConnectOutcome.Failed, IsCurrent: true })
                log.Warn(failureMessage);
        }
    }
}
