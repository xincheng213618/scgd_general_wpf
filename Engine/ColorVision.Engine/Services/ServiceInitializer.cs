#pragma warning disable CS1998
using ColorVision.Database;
using ColorVision.Engine.Messages;
using ColorVision.Engine.Services.Devices;
using ColorVision.Engine.Services.PhyCameras;
using ColorVision.Engine.Services.RC;
using ColorVision.UI;
using ColorVision.UI.Marketplace;
using cvColorVision;
using log4net;
using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace ColorVision.Engine.Services
{
    public class ServiceInitializer : InitializerBase
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(ServiceInitializer));


        public override int Order => 5;

        public override string Name => nameof(ServiceInitializer);

        public override async Task InitializeAsync()
        {
            cvCameraCSLib.ConfigureOptionalCameraRuntimeDownload(new Uri(MarketplaceConfig.ServiceBaseUrl));
            Stopwatch totalStopwatch = Stopwatch.StartNew();
            Stopwatch phaseStopwatch = new();
            long physicalCameraMilliseconds = 0;
            long serviceHierarchyMilliseconds = 0;
            long pendingUpdatesMilliseconds = 0;
            long displayControlsMilliseconds = 0;
            var dispatcher = Application.Current.Dispatcher;
            await dispatcher.InvokeAsync(() =>
            {
                phaseStopwatch.Restart();
                PhyCameraManager.GetInstance();
                physicalCameraMilliseconds = phaseStopwatch.ElapsedMilliseconds;
            }, DispatcherPriority.Background);

            ServiceManager serviceManager = await dispatcher.InvokeAsync(() =>
            {
                phaseStopwatch.Restart();
                ServiceManager manager = ServiceManager.GetInstance();
                DisPlayManager.GetInstance().DeviceConfigurationCommand = new ExportWindowService().Command;
                serviceHierarchyMilliseconds = phaseStopwatch.ElapsedMilliseconds;
                return manager;
            }, DispatcherPriority.Background);

            await dispatcher.InvokeAsync(() =>
            {
                phaseStopwatch.Restart();
                MqttRCService.GetInstance().ApplyPendingServiceUpdates(serviceManager);
                pendingUpdatesMilliseconds = phaseStopwatch.ElapsedMilliseconds;
            }, DispatcherPriority.Background);

            phaseStopwatch.Restart();
            await dispatcher.InvokeAsync(serviceManager.GenDeviceDisplayControl, DispatcherPriority.Background);
            displayControlsMilliseconds = phaseStopwatch.ElapsedMilliseconds;

            phaseStopwatch.Restart();
            if (MySqlSetting.IsConnect) cvCameraCSLib.InitResource(IntPtr.Zero, IntPtr.Zero);
            long cameraResourceMilliseconds = phaseStopwatch.ElapsedMilliseconds;
            await dispatcher.InvokeAsync(() => ConnectLocalDevicesAtStartup(serviceManager), DispatcherPriority.Background);
            totalStopwatch.Stop();
            log.Info($"Service initialization completed. PhysicalCameras={physicalCameraMilliseconds}ms, " +
                $"Hierarchy={serviceHierarchyMilliseconds}ms, PendingUpdates={pendingUpdatesMilliseconds}ms, " +
                $"DisplayControls={displayControlsMilliseconds}ms, CameraResource={cameraResourceMilliseconds}ms, " +
                $"Total={totalStopwatch.ElapsedMilliseconds}ms.");
        }

        internal static void ConnectLocalDevicesAtStartup(ServiceManager manager)
        {
            // A MySQL workstation can receive its first directory after startup. Never reopen on later refreshes.
            if (!manager.HasLoadedDirectory)
            {
                manager.ServiceChanged += OnDirectoryLoaded;
                return;
            }

            foreach (var device in manager.DeviceServices.ToArray())
            {
                if (device.IsConfigurationRetired || device is not ILocalAutoConnect local) continue;
                _ = ConnectAsync(device, local);
            }

            void OnDirectoryLoaded(object? sender, EventArgs args)
            {
                manager.ServiceChanged -= OnDirectoryLoaded;
                ConnectLocalDevicesAtStartup(manager);
            }

            static async Task ConnectAsync(DeviceService device, ILocalAutoConnect local)
            {
                string deviceCode = device.Code;
                try
                {
                    var record = local.TryConnectAtStartup();
                    if (record == null) return;
                    log.Info($"Local startup connection requested. Device={deviceCode}");
                    var state = await (record.WorkerCompletion ?? record.LegacyNotificationCompletion).ConfigureAwait(false);
                    if (state != MsgRecordState.Success)
                        log.Warn($"Local startup connection failed. Device={deviceCode}, Reason={record.MsgReturn?.Message}");
                }
                catch (Exception ex) { log.Warn($"Local startup connection failed. Device={deviceCode}", ex); }
            }
        }
    }
}
