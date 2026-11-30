using ColorVision.Database;
using ColorVision.Engine.Services.Devices;
using ColorVision.Engine.Services.Devices.Calibration;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.PhyCameras.Licenses;
using ColorVision.Engine.Services.RC;
using ColorVision.Engine.Services.Terminal;
using ColorVision.Engine.Services.Types;
using ColorVision.UI;
using log4net;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ColorVision.Engine.Services;

internal sealed record DeviceCreationLicenseChoice(string Serial, string DeviceModel, DateTimeOffset ExpiresAt);

internal sealed class DeviceCreationSession
{
    private static readonly ILog log = LogManager.GetLogger(typeof(DeviceCreationSession));
    private readonly ServiceManager manager;
    private readonly SysResourceDao resources;
    private readonly bool useLocal;
    private readonly MySqlConnectedEndpoint? endpoint;

    internal DeviceCreationSession(ServiceManager manager)
    {
        this.manager = manager;
        resources = SysResourceDao.Instance;
        useLocal = resources.UseLocal;
        endpoint = useLocal ? null : WorkstationConfiguration.ConnectedEndpoint;
        Types = manager.TypeServices.Where(type => DeviceServiceFactoryRegistry.TryGetFactory(type.ServiceTypes, out _))
            .DistinctBy(type => type.ServiceTypes).ToArray();
    }

    internal IReadOnlyList<TypeService> Types { get; }

    internal bool IsSourceCurrent => ReferenceEquals(resources, SysResourceDao.Instance) && resources.UseLocal == useLocal
        && (useLocal || endpoint is { IsCurrent: true })
        && manager.OwnsConfigurationSource(resources, endpoint);

    internal bool CanCreate(TypeService type)
    {
        if (!IsCurrent(type)) return false;
        var parent = type.VisualChildren.OfType<TerminalService>().Where(terminal => !terminal.IsConfigurationRetired)
            .MinBy(terminal => useLocal ? -(long)terminal.SysResourceModel.Id : terminal.SysResourceModel.Id);
        return TerminalDeviceCreation.CanCreate(parent?.SysResourceModel, type.ServiceTypes, type.CreationResourceId);
    }

    internal DeviceCreationDraft CreateDraft(TypeService type)
    {
        if (!IsCurrent(type) || !DeviceServiceFactoryRegistry.TryGetFactory(type.ServiceTypes, out var factory) || factory == null)
            throw new InvalidOperationException(EngineLocalization.Get("CreateDeviceSourceChanged"));
        if (!CanCreate(type))
            throw new InvalidOperationException(EngineLocalization.Get("CreateDeviceAccessDenied"));
        return new DeviceCreationDraft(factory);
    }

    internal IReadOnlyList<DeviceCreationLicenseChoice> ReadLicenseChoices(DeviceCreationDraft draft)
    {
        if (!IsSourceCurrent)
            throw new InvalidOperationException(EngineLocalization.Get("CreateDeviceSourceChanged"));
        if (!DeviceServiceFactoryRegistry.UsesCameraLicense(draft.Factory.ServiceType, draft.Config)) return [];

        List<LicenseModel> licenses;
        try
        {
            using var db = endpoint?.CreateDbClient();
            licenses = db == null ? new PhyLicenseDao(resources.LocalResourceStore).GetLocal()
                : db.Queryable<LicenseModel>().Where(license => license.LiceType == 0).ToList();
        }
        catch (Exception error)
        {
            log.Warn("Could not read the device creation license candidates.", error);
            throw new InvalidOperationException(EngineLocalization.Get("CreateDeviceLicenseLoadFailed"), error);
        }

        if (!IsSourceCurrent)
            throw new InvalidOperationException(EngineLocalization.Get("CreateDeviceSourceChanged"));
        var choices = PhyLicenseDao.OrderUsableCameraLicenses(licenses, DateTimeOffset.Now)
            .Select(item => new DeviceCreationLicenseChoice(item.License.MacAddress!, item.Model, item.Expiry))
            .DistinctBy(item => item.Serial, StringComparer.OrdinalIgnoreCase).ToArray();
        if (choices.Length > 0) draft.InitializeCameraLicense(choices[0].Serial);
        return choices;
    }

    internal bool TryCreate(TypeService type, string name, out DeviceService? device, out string? message, DeviceCreationDraft draft)
    {
        device = null;
        if (!IsCurrent(type) || !DeviceServiceFactoryRegistry.TryGetFactory(type.ServiceTypes, out var factory) || factory == null
            || !ReferenceEquals(draft.Factory, factory))
        {
            message = EngineLocalization.Get("CreateDeviceSourceChanged");
            return false;
        }
        if (string.IsNullOrWhiteSpace(name))
        {
            message = EngineLocalization.Get("CreateDeviceSaveFailed");
            return false;
        }

        TerminalDeviceCreation.CreatedDeviceResources? saved;
        TerminalDeviceCreation.Status status;
        try
        {
            status = TerminalDeviceCreation.Persist(resources, endpoint, type.CreationResourceId, factory, name,
                () => IsCurrent(type), out saved, ReadLiveTopics, draft);
        }
        catch (DeviceCreationValidationException error)
        {
            message = error.Message;
            return false;
        }
        catch (Exception error)
        {
            log.Warn("Could not persist the new device configuration.", error);
            message = EngineLocalization.Get("CreateDeviceSaveFailed");
            return false;
        }
        if (saved is not { } rows)
        {
            message = status switch
            {
                TerminalDeviceCreation.Status.AccessDenied => EngineLocalization.Get("CreateDeviceAccessDenied"),
                TerminalDeviceCreation.Status.ConfigurationDenied => EngineLocalization.Get("当前权限不足，无法保存设备配置。"),
                _ => EngineLocalization.Get("CreateDeviceSourceChanged")
            };
            return false;
        }

        try
        {
            string code = rows.Device.Code!;
            if (!IsCurrent(type))
                throw new InvalidOperationException("The configuration source changed after device creation.");

            var terminal = type.VisualChildren.OfType<TerminalService>().FirstOrDefault(item => item.SysResourceModel.Id == rows.Parent.Id);
            if (terminal == null)
            {
                terminal = new TerminalService(rows.Parent)
                {
                    ResourceDatabaseEndpoint = endpoint,
                    LocalConfigurationResourceDao = useLocal ? resources : null
                };
                type.AddChild(terminal);
                manager.TerminalServices.Add(terminal);
            }

            var target = terminal.CaptureConfigurationTarget();
            if (!target.Matches(rows.Parent) || !target.IsCurrent(terminal))
                throw new InvalidOperationException("The existing terminal was rebound before device registration.");

            var displayConfigs = DisplayConfigManager.Instance;
            bool displayInitialized = DeviceServiceFactoryRegistry.TryInitializeNewDeviceDisplayConfig(type.ServiceTypes, code, displayConfigs);
            var created = factory.CreateService(rows.Device);
            created.ResultDatabaseEndpoint = target.Endpoint;
            created.LocalConfigurationResourceDao = target.LocalResources;
            if (!IsCurrent(type) || !target.IsCurrent(terminal))
            {
                created.Dispose();
                throw new InvalidOperationException("The configuration source changed during device construction.");
            }
            terminal.AddChild(created);
            manager.DeviceServices.Add(created);
            device = created;

            message = displayInitialized && !ConfigHandler.GetInstance().TrySave(displayConfigs, out string displayError)
                ? EngineLocalization.Format($"设备已创建，但本机显示配置保存失败：{displayError}") : null;
            var deviceTarget = created.CaptureConfigurationTarget();
            bool linked = created switch
            {
                DeviceCamera { PhyCamera: { } camera } logicalCamera => camera.SetDeviceCamera(logicalCamera, deviceTarget),
                DeviceCalibration { PhyCamera: { } camera } calibration => camera.SetCalibration(calibration, deviceTarget),
                _ => true
            };
            if (!linked) message = EngineLocalization.Get("CreateDevicePhysicalLinkFailed");

            if (rows.NewParent && endpoint is { IsCurrent: true } && IsCurrent(type) && target.IsCurrent(terminal))
                MqttRCService.GetInstance().RestartServices(type.ServiceTypes.ToString());
            else if (!rows.NewParent && target.ReadRemoteRoute(terminal) is { } route)
            {
                _ = MqttRCService.GetInstance().TryRestartServices(route.TypeCode, route.ServiceCode, code,
                    () => target.IsCurrent(terminal) && deviceTarget.IsCurrent(created) && ReferenceEquals(created.Parent, terminal));
            }
        }
        catch (Exception error)
        {
            log.Warn("The device was saved, but runtime registration did not complete.", error);
            message = EngineLocalization.Get("CreateDeviceSavedRefresh");
        }
        return true;

        (string Send, string Subscribe)? ReadLiveTopics(SysResourceModel row)
        {
            var loaded = type.VisualChildren.OfType<TerminalService>().FirstOrDefault(item => item.SysResourceModel.Id == row.Id);
            if (loaded == null || !string.Equals(loaded.SysResourceModel.Value, row.Value, StringComparison.Ordinal)) return null;
            var target = loaded.CaptureConfigurationTarget();
            return target.Matches(row) && target.IsCurrent(loaded) ? (loaded.Config.SendTopic, loaded.Config.SubscribeTopic) : null;
        }
    }

    private bool IsCurrent(TypeService type) => IsSourceCurrent && Types.Contains(type) && manager.TypeServices.Contains(type);
}
