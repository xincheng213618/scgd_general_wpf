using ColorVision.Common.MVVM;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Camera.Configs;
using ColorVision.Engine.Services.PhyCameras.Configs;
using cvColorVision;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ColorVision.UI.Tests;

public sealed class ConfigPhyCameraApplyTests
{
    [Theory]
    [InlineData(CameraMode.LV_MODE, ImageChannel.Three, ImageChannel.One)]
    [InlineData(CameraMode.BV_MODE, ImageChannel.One, ImageChannel.Three)]
    [InlineData(CameraMode.CV_MODE, ImageChannel.One, ImageChannel.Three)]
    [InlineData(CameraMode.LVTOBV_MODE, ImageChannel.One, ImageChannel.Three)]
    public void MeasurementChannelCountFollowsModeEvenForLegacySettings(CameraMode mode, ImageChannel stored, ImageChannel expected)
    {
        foreach (string json in new[]
        {
            $"{{\"CameraMode\":{(int)mode},\"Channel\":{(int)stored}}}",
            $"{{\"Channel\":{(int)stored},\"CameraMode\":{(int)mode}}}"
        })
        {
            var physical = JsonConvert.DeserializeObject<ConfigPhyCamera>(json)!;
            var logical = JsonConvert.DeserializeObject<ConfigCamera>(json)!;
            Assert.Equal(expected, physical.Channel);
            Assert.Equal(expected, logical.Channel);
            physical.ApplyTo(logical);
            Assert.Equal(expected, logical.Channel);
            Assert.Equal(expected == ImageChannel.Three, logical.IsChannelThree);
        }
    }

    [Fact]
    public void ApplyToSynchronizesPhysicalCameraIdByDefault()
    {
        ConfigCamera target = new()
        {
            CameraID = "LOCAL-CAMERA-ID"
        };
        ConfigPhyCamera source = new()
        {
            CameraID = "PHYSICAL-CAMERA-ID",
            CameraModel = CameraModel.HK_USB,
            ImageBpp = ImageBpp.bpp16
        };

        source.ApplyTo(target);

        Assert.Equal("PHYSICAL-CAMERA-ID", target.CameraID);
        Assert.Equal(CameraModel.HK_USB, target.CameraModel);
        Assert.Equal(ImageBpp.bpp16, target.ImageBpp);
    }

    [Theory]
    [InlineData("2")]
    [InlineData("\"BV_Q\"")]
    public void LegacyCameraTypeIsIgnoredWhenLoadingAndSavingBothConfigurations(string legacyType)
    {
        string json = $$"""
            { "CameraType": {{legacyType}}, "CameraID": "physical-id", "CameraModel": 1, "CameraMode": 2 }
            """;
        var physical = ServiceObjectBaseExtensions.TryDeserializeConfig<ConfigPhyCamera>(json);
        var logical = ServiceObjectBaseExtensions.TryDeserializeConfig<ConfigCamera>(json);

        Assert.Equal(CameraModel.HK_USB, logical.CameraModel);
        Assert.Equal(CameraMode.LV_MODE, logical.CameraMode);
        logical.CameraID = "resolved-id";
        physical.ApplyTo(logical, includeCameraId: false);

        Assert.Equal("resolved-id", logical.CameraID);
        foreach (var saved in new[] { JObject.FromObject(physical), JObject.FromObject(logical) })
        {
            Assert.Null(saved["CameraType"]);
            Assert.Equal((int)CameraModel.HK_USB, (int)saved["CameraModel"]!);
            Assert.Equal((int)CameraMode.LV_MODE, (int)saved["CameraMode"]!);
            Assert.Equal((int)ImageChannel.One, (int)saved["Channel"]!);
        }
    }

    [Fact]
    public void PhysicalParameterLimitsKeepThePersistedFieldsAndApplyBothRanges()
    {
        const string json = """
            {
              "CameraParameterLimit": {
                "GainMin": 1.5, "GainMax": 30.0, "GainDefault": 8.0,
                "ExpMin": 0.5, "ExpMax": 2000.0, "ExpDefalut": 75.0
              }
            }
            """;
        var physical = JsonConvert.DeserializeObject<ConfigPhyCamera>(json)!;
        var logical = new ConfigCamera();

        Assert.True(physical.CameraParameterLimit.TryValidate(out _));
        physical.ApplyTo(logical);

        Assert.Equal(1.5f, logical.GainRange.Minimum);
        Assert.Equal(30f, logical.GainRange.Maximum);
        Assert.Equal(8f, logical.GainRange.Default);
        Assert.Equal(0.5, logical.ExpTimeMin);
        Assert.Equal(2000d, logical.ExpTimeMax);
        Assert.Equal(75f, physical.CameraParameterLimit.Exposure.Default);
        Assert.True(JToken.DeepEquals(JObject.Parse(json)["CameraParameterLimit"],
            JObject.FromObject(physical)["CameraParameterLimit"]));

        var draft = physical.Clone();
        draft.CameraParameterLimit.Gain.Default = 12;
        Assert.Equal(8f, physical.CameraParameterLimit.Gain.Default);
    }

    [Theory]
    [InlineData(0f, 10f, 1f)]
    [InlineData(0f, 0.5f, 0.5f)]
    [InlineData(0.2f, 10f, 0.2f)]
    [InlineData(2f, 10f, 2f)]
    public void SavingPhysicalCameraRepairsOnlyZeroExposureMinimum(float minimum, float defaultTime, float expected)
    {
        var limits = new CameraParameterLimit();
        Assert.Equal(1f, limits.ExpMin);
        limits.Exposure.Minimum = minimum;
        limits.Exposure.Default = defaultTime;
        limits.Exposure.Maximum = 2000f;

        Assert.True(limits.TryValidate(out string message), message);
        Assert.Empty(message);
        var saved = JObject.FromObject(limits);
        Assert.Equal(expected, saved.Value<float>("ExpMin"));
        Assert.Equal(defaultTime, saved.Value<float>("ExpDefalut"));
        Assert.Equal(2000f, saved.Value<float>("ExpMax"));
        Assert.Equal(0f, saved.Value<float>("GainMin"));
        var reopened = saved.ToObject<CameraParameterLimit>()!;
        Assert.Equal(expected, reopened.Exposure.Minimum);
        Assert.True(reopened.TryValidate(out _));
    }

    [Theory]
    [InlineData(-1f)]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(101f)]
    public void InvalidExposureLimitsStillFailValidation(float minimum)
    {
        var limits = new CameraParameterLimit { ExpMin = minimum };
        Assert.False(limits.TryValidate(out _));
    }

    [Fact]
    public void InvalidSavedRangesCanBeEditedWithoutBreakingRuntimeSliders()
    {
        var physical = new ConfigPhyCamera();
        physical.CameraParameterLimit.Gain.Minimum = 20;
        physical.CameraParameterLimit.Exposure.Minimum = 0;
        var logical = new ConfigCamera();

        Assert.False(physical.CameraParameterLimit.TryValidate(out _));
        physical.ApplyTo(logical);

        Assert.Equal(20f, logical.GainRange.Default);
        Assert.Equal(1d, logical.ExpTimeMin);
        Assert.True(double.IsFinite(logical.ExpTimeMinLog));
    }

    [Fact]
    public void ApplyingMotorSettingsPreservesLivePositionAndItsNotifications()
    {
        var target = new ConfigCamera();
        MotorConfig liveMotor = target.MotorConfig;
        liveMotor.Position = 63;
        liveMotor.VIDPosition = 1.5;
        var targetNotifications = new List<string?>();
        liveMotor.PropertyChanged += (_, args) => targetNotifications.Add(args.PropertyName);
        var source = new ConfigPhyCamera
        {
            MotorConfig = new MotorConfig
            {
                IsUseMotor = true,
                IsCameraLinkage = true,
                eFOCUSCOMMUN = FOCUS_COMMUN.VID_SERIAL,
                SzComName = "COM5",
                BaudRate = 115200,
                FindFuncModel = FindFuncModel.FindMaxSearch,
                FocusEarlyStopRatio = 0.2,
                FocusEarlyStopCount = 4,
                DwTimeOut = 9000,
                RunSpeed = 250000,
                RunAcceleration = 200000,
                Deceleration = 210000,
                GoHomeWay = GoHome_WAY.positive_limit,
                HomeTimeout = 60000,
                HomeHightSpeed = 3000,
                HomeLowSpeed = 1500,
                HomeAcceleration = 220000,
                MinPosition = 10,
                MaxPosition = 250000,
                AutoFocusSaveImageNum = 3,
                VID = new MotorVID { IsUseVID = true, MappingFileName = "calibration.json", Fit = 4 }
            }
        };
        var sourceNotifications = new List<string?>();
        source.MotorConfig.PropertyChanged += (_, args) => sourceNotifications.Add(args.PropertyName);

        source.ApplyTo(target);

        Assert.Same(liveMotor, target.MotorConfig);
        Assert.NotSame(source.MotorConfig.VID, liveMotor.VID);
        Assert.True(JToken.DeepEquals(JObject.FromObject(source.MotorConfig), JObject.FromObject(liveMotor)));
        Assert.Equal(63, liveMotor.Position);
        Assert.Equal(1.5, liveMotor.VIDPosition);
        Assert.Contains(nameof(MotorConfig.RunSpeed), targetNotifications);

        targetNotifications.Clear();
        liveMotor.Position = 1195;
        liveMotor.VIDPosition = 1.75;

        Assert.Equal(new[] { nameof(MotorConfig.Position), nameof(MotorConfig.VIDPosition) }, targetNotifications);
        Assert.Empty(sourceNotifications);
    }

    [Fact]
    public void SubmittingPhysicalCameraSettingsPreservesLegacyDebayerConfig()
    {
        const string savedJson = """
            { "ZBDebayer": { "IsEnabled": true, "Method": 2, "Channeltype": 1 } }
            """;
        var config = JsonConvert.DeserializeObject<ConfigCamera>(savedJson)!;
        var draft = config.Clone();
        var physical = new ConfigPhyCamera { CameraID = "PHYSICAL-CAMERA-ID" };

        physical.ApplyTo(draft);
        draft.CopyTo(config);

        Assert.Equal("PHYSICAL-CAMERA-ID", config.CameraID);
        Assert.True(JToken.DeepEquals(JObject.Parse(savedJson)["ZBDebayer"], JObject.FromObject(config)["ZBDebayer"]));
    }
}
