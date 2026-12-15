using ColorVision.UI;
using ColorVision.UI.ServiceHost;
using log4net;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace ColorVision.ServiceHost
{
    internal enum ServiceHostStartupAction
    {
        None,
        Start,
        SelfUpdate,
        InstallOrRepair,
    }

    internal static class ServiceHostStartupUpdateChecker
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(ServiceHostStartupUpdateChecker));

        internal static async Task<StartupInitializerResult> CheckBeforeServiceRecoveryAsync(
            IReadOnlyList<IInitializer> initializers,
            Func<CancellationToken, Task<ServiceHostEnsureResult>> ensureReady,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Stopwatch stopwatch = Stopwatch.StartNew();
            Exception? error = null;
            try
            {
                // Matching files do not prove that Windows has registered the service or its pipe is ready.
                ServiceHostEnsureResult result = await ensureReady(cancellationToken).ConfigureAwait(false);
                if (result.Success) log.Info(result.Summary);
                else error = new InvalidOperationException(result.Summary);
            }
            catch (Exception ex)
            {
                error = ex;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (error != null)
                log.Warn("ColorVisionServiceHost is unavailable. Skipping local service recovery for this startup.", error);
            foreach (IInitializer initializer in initializers)
                if (initializer is ServiceRecoveryInitializer recovery)
                    recovery.ServiceHostAvailable = error == null;

            return new StartupInitializerResult(ServiceHostProtocol.ServiceName, stopwatch.Elapsed, error);
        }

        internal static ServiceHostStartupAction ResolveAction(ServiceHostStatus status)
        {
            if (!status.IsPackageAvailable || status.PackageVersion == null)
                return ServiceHostStartupAction.None;

            if (status.HasIncompletePackage)
                return ServiceHostStartupAction.None;

            if (status.State == ServiceHostInstallState.Stopped && status.HasCurrentOrNewerInstalledVersion)
                return ServiceHostStartupAction.Start;

            if (status.WouldInstallDowngrade)
                return ServiceHostStartupAction.None;

            if (status.NeedsUpdate)
                return status.CanSelfUpdate ? ServiceHostStartupAction.SelfUpdate : ServiceHostStartupAction.InstallOrRepair;

            if (ColorVisionServiceHostManager.IsReadyForPackagedVersion(status))
                return ServiceHostStartupAction.None;

            return ServiceHostStartupAction.InstallOrRepair;
        }
    }
}
