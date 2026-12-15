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
    internal sealed record MotorSettingsTarget(DeviceConfigurationTarget Device, PhyCamera? Physical, SysResourceModel Resource,
        MotorConfig Motor, string? CameraCode, FOCUS_COMMUN Controller, string Port, int BaudRate, int Minimum, int Maximum, int ConnectionVersion)
    {
        internal bool IsCurrent(DeviceCamera owner) => !owner.IsDisposed && owner.CameraBackend.LocalOwned && Device.IsCurrent(owner)
            && owner.LocalCameraSession.ConnectionVersion == ConnectionVersion
            && Resource.Id is not (0 or -1)
            && ReferenceEquals(Physical?.SysResourceModel ?? owner.SysResourceModel, Resource)
            && ReferenceEquals(owner.PhyCamera, Physical)
            && ReferenceEquals(Physical?.Config.MotorConfig ?? owner.Config.MotorConfig, Motor)
            && string.Equals(owner.Config.CameraCode, CameraCode, StringComparison.Ordinal)
            && (Physical == null ? string.IsNullOrWhiteSpace(CameraCode) : string.Equals(Physical.Code, CameraCode, StringComparison.OrdinalIgnoreCase))
            && MatchesMotor(Motor);

        internal bool MatchesMotor(MotorConfig config) => config.IsUseMotor && config.eFOCUSCOMMUN == Controller
            && string.Equals(config.SzComName?.Trim(), Port, StringComparison.OrdinalIgnoreCase) && config.BaudRate == BaudRate;

        internal bool MatchesTravel(MotorConfig config) => config.MinPosition == Minimum && config.MaxPosition == Maximum;
    }

    internal MotorSettingsTarget? CaptureMotorSettingsTarget()
    {
        var physical = PhyCamera;
        if (!CanConfigure || physical?.CanConfigure == false) return null;
        var motor = physical?.Config.MotorConfig ?? Config.MotorConfig;
        var target = new MotorSettingsTarget(CaptureConfigurationTarget(), physical, physical?.SysResourceModel ?? SysResourceModel,
            motor, Config.CameraCode, motor.eFOCUSCOMMUN, motor.SzComName?.Trim() ?? string.Empty, motor.BaudRate, motor.MinPosition, motor.MaxPosition,
            LocalCameraSession.ConnectionVersion);
        return target.IsCurrent(this) ? target : null;
    }

    internal void SaveMotorTravel(MotorSettingsTarget target, int minimum, int maximum)
    {
        if (!LocalMotorSettings.IsValidTravel(target.Controller, minimum, maximum))
            throw new ArgumentException(EngineLocalization.Get("FocusAnalysis_InvalidTravel"));
        if (target.Controller == FOCUS_COMMUN.NED_SERIAL && maximum > short.MaxValue)
            throw new ArgumentException(string.Format(EngineLocalization.Get("FocusAnalysis_NedTarget"), maximum));

        CameraBackend.BeginLocalCommand();
        try
        {
            // A full physical-camera save would also restore the camera's default exposure and gain.
            SaveMotorFields(target, "FocusAnalysis_TravelChanged", target.MatchesTravel,
                (nameof(MotorConfig.MinPosition), minimum), (nameof(MotorConfig.MaxPosition), maximum));
            ApplyTravel(target.Motor);
            if (target.Physical != null && !ReferenceEquals(target.Motor, Config.MotorConfig))
                ApplyTravel(Config.MotorConfig);
        }
        finally { CameraBackend.EndLocalCommand(); }

        void ApplyTravel(MotorConfig motor)
        {
            motor.MinPosition = minimum;
            motor.MaxPosition = maximum;
        }
    }

    internal void SaveVidMotorSpeedParameters(MotorSettingsTarget target, VidMotorSpeedParameters parameters)
    {
        if (!parameters.IsValid)
            throw new ArgumentException(EngineLocalization.Get("电机速度和加减速度必须大于零。"), nameof(parameters));

        SaveMotorFields(target, "保存电机速度失败，相机连接或配置已更改。", config => config.eFOCUSCOMMUN == FOCUS_COMMUN.VID_SERIAL,
            ("Run_nSpeed", parameters.RunSpeed), ("Run_nAcc", parameters.RunAcceleration), ("Run_ndec", parameters.Deceleration),
            ("Home_nAcc", parameters.HomeAcceleration), ("Home_nHighSpeed", parameters.HomeHighSpeed), ("Home_nLowSpeed", parameters.HomeLowSpeed));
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
    }

    private void SaveMotorFields(MotorSettingsTarget target, string staleKey, Func<MotorConfig, bool> accepts, params (string Name, int Value)[] fields)
    {
        bool IsCurrent() => target.IsCurrent(this) && accepts(target.Motor);
        InvalidOperationException StaleTarget() => new(EngineLocalization.Get(staleKey));
        if (!IsCurrent()) throw StaleTarget();
        DemandConfigurationAccess();
        target.Physical?.DemandConfigurationAccess();
        var resource = new ServiceResourceTarget(target.Resource, target.Device.Endpoint, target.Device.LocalResources);
        var saved = resource.UpdateConfiguration(row =>
        {
            var configuration = JsonConvert.DeserializeObject<JObject>(row.Value ?? string.Empty,
                new JsonSerializerSettings { DateParseHandling = DateParseHandling.None });
            var storedMotor = configuration?.Property(nameof(Config.MotorConfig), StringComparison.OrdinalIgnoreCase)?.Value as JObject;
            if (storedMotor?.ToObject<MotorConfig>() is not { } stored || !target.MatchesMotor(stored) || !accepts(stored)
                || (target.Physical == null && !string.IsNullOrWhiteSpace(configuration?.GetValue(nameof(Config.CameraCode), StringComparison.OrdinalIgnoreCase)?.Value<string>())))
                throw StaleTarget();

            foreach (var (name, value) in fields)
            {
                if (storedMotor.Property(name, StringComparison.OrdinalIgnoreCase) is { } property) property.Value = value;
                else storedMotor.Add(name, value);
            }
            row.Value = configuration!.ToString(Formatting.None);
        }, IsCurrent);
        if (saved == null || !IsCurrent()) throw StaleTarget();
        target.Resource.Value = saved.Value;
    }
}
