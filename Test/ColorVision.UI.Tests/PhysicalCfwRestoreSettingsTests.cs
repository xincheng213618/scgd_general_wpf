using ColorVision.Common.MVVM;
using ColorVision.Engine.Services.Devices.Camera.Configs;
using ColorVision.Engine.Services.PhyCameras.Configs;
using cvColorVision;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ChannelCfg = ColorVision.Engine.Services.PhyCameras.Configs.ChannelCfg;

namespace ColorVision.UI.Tests;

public sealed class PhysicalCfwRestoreSettingsTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LegacySerialSettingsSurviveWithoutImplicitlyEnablingRestore(bool resetNd)
    {
        var config = JsonConvert.DeserializeObject<ConfigPhyCamera>(
            """
            {"CFW":{"IsUseCFW":true,"IsCOM":true,"SzComName":"COM32","IsNDPort":true,
            "CFWNum":2,"NDMaxExpTime":200,"NDMinExpTime":3,
            "NDRate":[2,8],"NDCaliNameGroups":["A","B"]}}
            """)!;
        config.CameraMode = CameraMode.CV_MODE;
        config.CFW.EnableResetND = resetNd;
        Assert.False(config.CFW.RestorePositionAfterCapture);
        Assert.False(config.CFW.UseLocalBoundWheel);
        Assert.False(config.CFW.IsLocalWheelEnabled);

        var draft = config.Clone();
        draft.CFW = config.CFW.CloneForEdit();
        draft.CFW.RestorePositionAfterCapture = true;
        draft.CFW.NormalizeChannelCfgsForSave();
        Assert.False(config.CFW.RestorePositionAfterCapture);
        draft.CopyTo(config);
        var saved = JsonConvert.DeserializeObject<ConfigPhyCamera>(JsonConvert.SerializeObject(config))!;
        Assert.Equal(resetNd, saved.CFW.EnableResetND);
        Assert.Equal(2, saved.CFW.CFWNum);
        Assert.Equal(new[] { 2, 8 }, saved.CFW.NDRate);
        Assert.Equal(new[] { "A", "B" }, saved.CFW.NDCaliNameGroups);
        Assert.True(saved.CFW.CloneForEdit().RestorePositionAfterCapture);
        Assert.True(saved.CFW.IsNDPort);
        Assert.True(saved.CFW.IsCOM);
        Assert.False(saved.CFW.IsBingNDDevice);
        Assert.Equal("COM32", saved.CFW.SzComName);

        var logical = new ConfigCamera();
        saved.ApplyTo(logical);
        Assert.True(logical.CFW.RestorePositionAfterCapture);
        saved.CFW.RestorePositionAfterCapture = false;
        saved.ApplyTo(logical);
        Assert.False(logical.CFW.RestorePositionAfterCapture);
        Assert.True(logical.CFW.IsNDPort);
    }

    [Fact]
    public void DirectWheelIsOptInAndClearsTheOldCameraPortOnSave()
    {
        var config = JsonConvert.DeserializeObject<ConfigPhyCamera>(
            """{"CFW":{"IsUseCFW":true,"IsBingNDDevice":true,"NDBindDeviceCode":"ND.Local","SzComName":"COM32"}}""")!;
        Assert.False(config.CFW.UseLocalBoundWheel);
        Assert.False(config.CFW.IsLocalWheelEnabled);
        Assert.False(config.CFW.IsRestorePositionVisible);
        Assert.Equal(CfwControlMode.CameraBuiltIn, config.CFW.ControlMode);
        config.CFW.IsNDPort = true;
        config.CFW.ChannelCfgs = Enumerable.Range(1, 6).Select(i => new ChannelCfg { Cfwport = i }).ToList();

        var draft = config.CFW.CloneForEdit();
        draft.ControlMode = CfwControlMode.LocalDevice;
        draft.RestorePositionAfterCapture = true;
        draft.NormalizeChannelCfgsForSave();
        Assert.False(config.CFW.UseLocalBoundWheel);
        Assert.Equal("COM32", config.CFW.SzComName);
        Assert.Equal(string.Empty, draft.SzComName);
        Assert.False(draft.IsNDPort);
        Assert.Equal(6, config.CFW.ChannelCfgs.Count);
        Assert.Equal(new[] { 1, 2, 3 }, draft.ChannelCfgs.Select(channel => channel.Cfwport));
        var persisted = JObject.FromObject(draft);
        Assert.Equal(new[] { "ChannelCfgs", "IsUseCFW", "NDBindDeviceCode", "RestorePositionAfterCapture", "UseLocalBoundWheel" },
            persisted.Properties().Select(property => property.Name).Order(StringComparer.Ordinal));
        config.CFW = persisted.ToObject<CFWPORT>()!;
        var logical = new ConfigCamera();
        logical.CFW.IsUseCFW = true;
        logical.CFW.ControlMode = CfwControlMode.SerialCompatibility;
        logical.CFW.SzComName = "COM32";
        config.ApplyTo(logical);
        Assert.True(logical.CFW.IsLocalWheelEnabled);
        Assert.True(logical.CFW.RestorePositionAfterCapture);
        Assert.Equal("ND.Local", logical.CFW.NDBindDeviceCode);
        Assert.Equal(CfwControlMode.LocalDevice, logical.CFW.ControlMode);
        Assert.False(logical.CFW.IsCOM);

        var serial = config.CFW.CloneForEdit();
        serial.ControlMode = CfwControlMode.SerialCompatibility;
        serial.SzComName = "COM32";
        Assert.False(serial.IsLocalWheelEnabled);
        serial.NormalizeChannelCfgsForSave();
        Assert.False(serial.UseLocalBoundWheel);
        Assert.False(serial.IsBingNDDevice);
        Assert.Equal("COM32", serial.SzComName);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void HiddenSettingsAndOtherChannelGroupsSurviveLegacyEdits(bool serial)
    {
        var config = new ConfigPhyCamera
        {
            CFW = new CFWPORT
            {
                IsUseCFW = true, IsCOM = serial, NDBindDeviceCode = "old", SzComName = "COM32", BaudRate = 19200,
                IsNDPort = true,
                ChannelCfgs = Enumerable.Range(1, 9).Select(i => new ChannelCfg { Cfwport = i, Chtype = ImageChannelType.Gray_Z }).ToList()
            }
        };
        var original = JObject.FromObject(config.CFW);
        var session = PropertyEditSession.Create(config, PropertyEditorEditMode.Transactional);
        var draft = Assert.IsType<ConfigPhyCamera>(session.EditableObject);
        Assert.Equal(serial ? CfwControlMode.SerialCompatibility : CfwControlMode.CameraBuiltIn, draft.CFW.ControlMode);
        Assert.False(draft.CFW.IsLocalWheelEnabled);
        draft.CFW.EnsureChannelCfgsForEdit();
        draft.CFW.NormalizeChannelCfgsForSave();
        session.Commit();
        Assert.True(JToken.DeepEquals(original, JObject.FromObject(config.CFW)));
        config.CFW.ResetChannels();
        Assert.Equal(new[] { 0, 1, 2, 4, 5, 6, 7, 8, 9 }, config.CFW.ChannelCfgs.Select(channel => channel.Cfwport));
    }
}
