using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.PhyCameras;
using ColorVision.Engine.Services.PhyCameras.Configs;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using cvColorVision;
using System;

namespace ColorVision.Engine.Services.Devices.Camera;

public partial class DeviceCamera
{
    internal bool CanSaveVidMotorSpeedParameters => CanConfigure && (PhyCamera?.CanConfigure ?? true);

    internal sealed record VidMotorSpeedDatabaseTarget(DeviceConfigurationTarget Device, PhyCamera? Physical, SysResourceModel Resource,
        MotorConfig Motor, string? CameraCode, string Port, int BaudRate)
    {
        internal bool IsCurrent(DeviceCamera owner) => !owner.IsDisposed && owner.CameraBackend.LocalOwned && Device.IsCurrent(owner)
            && Resource.Id is not (0 or -1)
            && ReferenceEquals(Physical?.SysResourceModel ?? owner.SysResourceModel, Resource)
            && ReferenceEquals(owner.PhyCamera, Physical)
            && ReferenceEquals(Physical?.Config.MotorConfig ?? owner.Config.MotorConfig, Motor)
            && string.Equals(owner.Config.CameraCode, CameraCode, StringComparison.Ordinal)
            && (Physical == null ? string.IsNullOrWhiteSpace(CameraCode) : string.Equals(Physical.Code, CameraCode, StringComparison.OrdinalIgnoreCase))
            && MatchesMotor(Motor);

        internal bool MatchesMotor(MotorConfig config) => config.IsUseMotor && config.eFOCUSCOMMUN == FOCUS_COMMUN.VID_SERIAL
            && string.Equals(config.SzComName?.Trim(), Port, StringComparison.OrdinalIgnoreCase) && config.BaudRate == BaudRate;
    }

    internal VidMotorSpeedDatabaseTarget? CaptureVidMotorSpeedDatabaseTarget()
    {
        var physical = PhyCamera;
        if (!CanSaveVidMotorSpeedParameters) return null;
        var motor = physical?.Config.MotorConfig ?? Config.MotorConfig;
        var target = new VidMotorSpeedDatabaseTarget(CaptureConfigurationTarget(), physical, physical?.SysResourceModel ?? SysResourceModel,
            motor, Config.CameraCode, motor.SzComName?.Trim() ?? string.Empty, motor.BaudRate);
        return target.IsCurrent(this) ? target : null;
    }

    internal void SaveVidMotorSpeedParameters(VidMotorSpeedDatabaseTarget target, VidMotorSpeedParameters parameters)
    {
        if (!target.IsCurrent(this)) throw StaleTarget();
        DemandConfigurationAccess();
        target.Physical?.DemandConfigurationAccess();
        if (!parameters.IsValid)
            throw new ArgumentException(EngineLocalization.Get("电机速度和加减速度必须大于零。"), nameof(parameters));

        var resource = new ServiceResourceTarget(target.Resource, target.Device.Endpoint, target.Device.LocalResources);
        var saved = resource.UpdateConfiguration(row =>
        {
            var configuration = JsonConvert.DeserializeObject<JObject>(row.Value ?? string.Empty,
                new JsonSerializerSettings { DateParseHandling = DateParseHandling.None });
            var storedMotor = configuration?.Property(nameof(Config.MotorConfig), StringComparison.OrdinalIgnoreCase)?.Value as JObject;
            if (storedMotor?.ToObject<MotorConfig>() is not { } stored || !target.MatchesMotor(stored)
                || (target.Physical == null && !string.IsNullOrWhiteSpace(configuration?.GetValue(nameof(Config.CameraCode), StringComparison.OrdinalIgnoreCase)?.Value<string>())))
                throw StaleTarget();

            SetSpeed("Run_nSpeed", parameters.RunSpeed);
            SetSpeed("Run_nAcc", parameters.RunAcceleration);
            SetSpeed("Run_ndec", parameters.Deceleration);
            SetSpeed("Home_nAcc", parameters.HomeAcceleration);
            SetSpeed("Home_nHighSpeed", parameters.HomeHighSpeed);
            SetSpeed("Home_nLowSpeed", parameters.HomeLowSpeed);
            row.Value = configuration!.ToString(Formatting.None);

            void SetSpeed(string name, int value)
            {
                if (storedMotor.Property(name, StringComparison.OrdinalIgnoreCase) is { } property) property.Value = value;
                else storedMotor.Add(name, value);
            }
        }, () => target.IsCurrent(this));
        if (saved == null || !target.IsCurrent(this)) throw StaleTarget();

        target.Resource.Value = saved.Value;
        ApplySpeed(target.Motor);
        if (target.Physical != null && !ReferenceEquals(target.Motor, Config.MotorConfig))
            ApplySpeed(Config.MotorConfig);

        void ApplySpeed(MotorConfig config)
        {
            config.RunSpeed = parameters.RunSpeed;
            config.RunAcceleration = parameters.RunAcceleration;
            config.Deceleration = parameters.Deceleration;
            config.HomeAcceleration = parameters.HomeAcceleration;
            config.HomeHightSpeed = parameters.HomeHighSpeed;
            config.HomeLowSpeed = parameters.HomeLowSpeed;
        }

        static InvalidOperationException StaleTarget() => new(EngineLocalization.Get("保存电机速度失败，相机连接或配置已更改。"));
    }
}
