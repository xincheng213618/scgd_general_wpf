using ColorVision.Database;
using ColorVision.Engine.Cache;
using ColorVision.Engine.Services.Devices;
using ColorVision.Engine.Services.Devices.Calibration;
using ColorVision.Engine.Services.Devices.Camera.Configs;
using ColorVision.Engine.Services.PhyCameras;
using ColorVision.Engine.Services.PhyCameras.Configs;
using ColorVision.Engine.Services.PhyCameras.Licenses;
using ColorVision.Engine.Services.RC;
using ColorVision.Engine.Services.Types;
using ColorVision.UI.Authorizations;
using Newtonsoft.Json;
using SqlSugar;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace ColorVision.Engine.Services.Terminal;

internal static class TerminalDeviceCreation
{
    internal enum Status { SourceChanged, AccessDenied, ConfigurationDenied, Saved }

    internal sealed record CreatedDeviceResources(SysResourceModel Parent, SysResourceModel Device, bool NewParent);

    private static SysResourceModel? FindLocalTerminal(IEnumerable<SysResourceModel> rows, ServiceTypes serviceType) => rows
        .Where(row => row.Pid == null && row.TenantId == 0 && !row.IsDelete && row.Type == (int)serviceType)
        .MaxBy(row => row.Id);

    private static string DefaultTerminalCode(ServiceTypes serviceType) => $"SVR.{serviceType}.Default";

    private static SysResourceModel NewTerminal(ServiceTypes serviceType)
    {
        string code = DefaultTerminalCode(serviceType);
        var config = new TerminalServiceConfig
        {
            SendTopic = $"{serviceType}/{code}/CMD/{MqttRCService.RCNodeName}",
            SubscribeTopic = $"{serviceType}/{code}/STATUS/{MqttRCService.RCNodeName}"
        };
        return new SysResourceModel { Name = code, Code = code, Type = (int)serviceType, Value = JsonConvert.SerializeObject(config) };
    }

    internal static bool CanCreate(SysResourceModel? terminal, ServiceTypes serviceType, string? typeAuthorizationId) =>
        terminal != null
            ? ServiceAuthorization.Can("device.create", terminal)
            : AccessControl.Evaluate("service.create", PermissionMode.Administrator, typeAuthorizationId).Allowed
                && AccessControl.Evaluate("device.create", PermissionMode.Administrator, DefaultTerminalCode(serviceType)).Allowed;

    internal static Status Persist(SysResourceDao resourceDao, MySqlConnectedEndpoint? endpoint, string? typeAuthorizationId,
        IDeviceServiceFactory factory, string name, Func<bool> ownsSource,
        out CreatedDeviceResources? created, Func<SysResourceModel, (string Send, string Subscribe)?>? liveTopics = null,
        DeviceCreationDraft? draft = null)
    {
        created = null;
        if (!IsCurrent() || (draft != null && !ReferenceEquals(draft.Factory, factory))) return Status.SourceChanged;

        Status status = Status.SourceChanged;
        CreatedDeviceResources? staged = null;
        var changes = draft?.CaptureChanges();
        var serviceType = factory.ServiceType;
        int type = (int)serviceType;
        string codePrefix = $"DEV.{serviceType}.Default";
        bool committed = endpoint == null
            ? resourceDao.TryInsertLocalResources(InsertLocal, IsCurrent)
            : InsertRemote(endpoint);
        if (committed) created = staged;
        return committed ? Status.Saved : status;

        bool IsCurrent() => (endpoint == null || endpoint.IsCurrent) && ownsSource();

        bool InsertLocal(IReadOnlyList<SysResourceModel> rows, Func<SysResourceModel, int> insert)
        {
            var parent = FindLocalTerminal(rows, serviceType);
            return InsertDevice(parent, SelectAvailableCode(codePrefix, rows.Select(row => row.Code)), insert,
                () => new PhyLicenseDao(resourceDao.LocalResourceStore).GetLocal(),
                physicalCode => rows.Where(row => !row.IsDelete && (row.Type == (int)ServiceTypes.PhyCamera
                    ? string.Equals(row.Code, physicalCode, StringComparison.OrdinalIgnoreCase)
                    : type == (int)ServiceTypes.Camera && row.Type == type && row.TenantId == 0 && row.Pid != null && row.IsEnable)).ToList());
        }

        bool InsertRemote(MySqlConnectedEndpoint original)
        {
            using var db = original.CreateDbClient();
            if (!IsCurrent()) return false;
            bool mysql = db.CurrentConnectionConfig.DbType == DbType.MySql;
            string locking = mysql ? " FOR UPDATE" : string.Empty;
            if (mysql) db.Ado.BeginTran(System.Data.IsolationLevel.RepeatableRead);
            else db.Ado.BeginTran();

            bool saved = false;
            try
            {
                // Lock the existing type row before looking for a parent, including on first use.
                if (db.Ado.SqlQuery<int>("SELECT id FROM t_scgd_sys_dictionary WHERE pid = 1 AND val = @type ORDER BY id" + locking,
                    new SugarParameter("@type", type)).Count == 0) return false;

                int parentId = db.Ado.SqlQuery<int>("SELECT id FROM t_scgd_sys_resource WHERE pid IS NULL AND tenant_id = 0 "
                    + "AND is_delete = 0 AND `type` = @type ORDER BY id LIMIT 1" + locking, new SugarParameter("@type", type)).FirstOrDefault();
                var parent = parentId == 0 ? null : db.Queryable<SysResourceModel>().InSingle(parentId);
                var allocatedCodes = db.Ado.SqlQuery<string>("SELECT code FROM t_scgd_sys_resource WHERE code LIKE @prefix" + locking,
                    new SugarParameter("@prefix", codePrefix + "%"));
                if (!InsertDevice(parent, SelectAvailableCode(codePrefix, allocatedCodes),
                    row => db.Insertable(row).ExecuteReturnIdentity(), () => db.Queryable<LicenseModel>().ToList(),
                    physicalCode => db.Queryable<SysResourceModel>().Where(row => !row.IsDelete
                        && ((row.Type == (int)ServiceTypes.PhyCamera && row.Code == physicalCode)
                            || (type == (int)ServiceTypes.Camera && row.Type == type && row.TenantId == 0 && row.Pid != null && row.IsEnable))).ToList())
                    || !IsCurrent()) return false;

                db.Ado.CommitTran();
                saved = true;
                return true;
            }
            finally
            {
                if (!saved) db.Ado.RollbackTran();
            }
        }

        bool InsertDevice(SysResourceModel? existingParent, string code, Func<SysResourceModel, int> insert,
            Func<IReadOnlyList<LicenseModel>> readLicenses, Func<string, IReadOnlyList<SysResourceModel>> readBindingCandidates)
        {
            if (!CanCreate(existingParent, serviceType, typeAuthorizationId))
            {
                status = Status.AccessDenied;
                return false;
            }
            if (!CanConfigure(code))
            {
                status = Status.ConfigurationDenied;
                return false;
            }
            if (!IsCurrent()) return false;

            var parent = existingParent ?? NewTerminal(serviceType);
            var activeTopics = existingParent == null ? null : liveTopics?.Invoke(existingParent);
            var topics = activeTopics ?? ReadStoredTopics(parent);
            var config = factory.CreateConfig(new DeviceServiceCreateContext(code, name, topics.Send, topics.Subscribe));
            if (changes is { HasValues: true })
            {
                DeviceCreationDraft.Apply(config, changes);
                if (changes.ContainsKey(nameof(ConfigCamera.CameraCode)))
                    ApplyPhysicalBinding(config, readBindingCandidates);
            }
            if (DeviceServiceFactoryRegistry.UsesCameraLicense(serviceType, config))
            {
                var now = DateTimeOffset.Now;
                if (string.IsNullOrWhiteSpace(config.SN))
                    DeviceServiceFactoryRegistry.ApplyDefaultLicense(serviceType, config, readLicenses(), now);
                else if (changes?.ContainsKey(nameof(DeviceServiceConfig.SN)) == true
                    && !readLicenses().Any(license => string.Equals(license.MacAddress, config.SN, StringComparison.OrdinalIgnoreCase)
                        && PhyLicenseDao.TryGetUsableCameraLicense(license, now, out _, out _)))
                    throw new DeviceCreationValidationException(EngineLocalization.Get("CreateDeviceLicenseUnavailable"));
            }
            if (config is IFileServerCfg fileConfig)
                (fileConfig.FileServerCfg ??= new FileServerCfg()).DataBasePath = DeviceDataPathSettings.CurrentPath;
            if (!IsCurrent()) return false;

            if (existingParent == null)
            {
                parent.Id = insert(parent);
                if (parent.Id == 0 || !IsCurrent()) return false;
            }
            var child = new SysResourceModel { Code = code, Name = name, Type = type, Pid = parent.Id, TenantId = parent.TenantId,
                Value = JsonConvert.SerializeObject(config) };
            child.Id = insert(child);
            if (child.Id == 0 || !IsCurrent() || (activeTopics != null && activeTopics != liveTopics!(parent))) return false;
            if (!CanCreate(existingParent, serviceType, typeAuthorizationId))
            {
                status = Status.AccessDenied;
                return false;
            }
            if (!CanConfigure(code))
            {
                status = Status.ConfigurationDenied;
                return false;
            }
            staged = new(parent, child, existingParent == null);
            return true;
        }

        bool CanConfigure(string code) => changes is not { HasValues: true }
            || AccessControl.Evaluate("device.configure", PermissionMode.Administrator, code).Allowed;
    }

    private static string SelectAvailableCode(string prefix, IEnumerable<string?> allocatedCodes)
    {
        var used = allocatedCodes.ToHashSet(StringComparer.OrdinalIgnoreCase);
        string candidate = prefix;
        for (int suffix = 1; used.Contains(candidate); suffix++)
            candidate = prefix + suffix.ToString(CultureInfo.InvariantCulture);
        return candidate;
    }

    private static void ApplyPhysicalBinding(DeviceServiceConfig config, Func<string, IReadOnlyList<SysResourceModel>> readCandidates)
    {
        string? code = config switch
        {
            ConfigCamera camera => camera.CameraCode,
            ConfigCalibration calibration => calibration.CameraCode,
            _ => null
        };
        if (string.IsNullOrWhiteSpace(code)) return;

        var candidates = readCandidates(code);
        var physical = candidates.Where(row => row.Type == (int)ServiceTypes.PhyCamera && !string.IsNullOrWhiteSpace(row.Value)
                && string.Equals(row.Code, code, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (physical.Length != 1 || candidates.Any(row => row.Type == (int)ServiceTypes.Camera
            && string.Equals(code, ServiceObjectBaseExtensions.TryDeserializeConfig<ConfigCamera>(row.Value).CameraCode, StringComparison.OrdinalIgnoreCase)))
            throw new DeviceCreationValidationException(EngineLocalization.Get("CreateDevicePhysicalUnavailable"));

        var configPhy = ServiceObjectBaseExtensions.TryDeserializeConfig<ConfigPhyCamera>(physical[0].Value);
        string cameraId = PhysicalCameraIdentity.ReadCameraId(physical[0], configPhy.CameraID);
        if (config is ConfigCamera cameraConfig)
        {
            configPhy.ApplyTo(cameraConfig, includeCameraId: false);
            cameraConfig.CameraID = cameraId;
        }
        else if (config is ConfigCalibration calibrationConfig)
            calibrationConfig.CameraID = cameraId;
    }

    private static (string Send, string Subscribe) ReadStoredTopics(SysResourceModel parent)
    {
        var config = ServiceObjectBaseExtensions.TryDeserializeConfig<TerminalServiceConfig>(parent.Value);
        return (config.SendTopic, config.SubscribeTopic);
    }

}
