#pragma warning disable CA1707
using ColorVision.UI;
using ColorVision.UI.Json;
using ColorVision.UI.Tests;
using cvColorVision;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Spectrum.Calibration;
using Spectrum.Configs;
using System.IO;
using System.Security.Cryptography;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace Spectrum.Tests;

[Collection("LocalSpectrumDriver")]
public sealed class SpectrumCalibrationStateTests : IDisposable
{
    private readonly IConfigService previous = ConfigService.Instance;

    public SpectrumCalibrationStateTests() => ConfigService.SetInstance(new ConfigHandler { IsAutoSave = false });
    public void Dispose() => ConfigService.SetInstance(previous);

    [Fact]
    public async Task OnlyAutomaticOpenFailuresFollowTheSavedDeviceOption()
    {
        var device = new SpectrometerManager { CalibrationGroupConfig = JsonConvert.DeserializeObject<CalibrationGroupConfig>("{}")! };
        var wheel = device.FilterWheelController;
        // Invalid baud rate fails before SerialPort.Open, without touching hardware.
        var invalid = new OpticalPort("COM1", -1);
        Assert.True(device.CalibrationGroupConfig.IgnoreWheelOpenFailure);
        Assert.False(await wheel.ConnectAsync(invalid, automatic: true));
        Assert.Null(wheel.AutomaticOpenError);
        Assert.Empty(wheel.LastErrorMessage);

        var draft = device.CalibrationGroupConfig.Clone();
        draft.IgnoreWheelOpenFailure = false;
        Assert.Empty(wheel.LastErrorMessage);
        device.CalibrationGroupConfig = JsonConvert.DeserializeObject<CalibrationGroupConfig>(JsonConvert.SerializeObject(draft.Clone()))!;
        Assert.NotEmpty(wheel.LastErrorMessage);
        Assert.Equal(wheel.LastErrorMessage, wheel.AutomaticOpenError);
        device.CalibrationGroupConfig = new();
        Assert.Empty(wheel.LastErrorMessage);
        Assert.False(await wheel.ConnectAsync(invalid));
        Assert.NotEmpty(wheel.LastErrorMessage);
        Assert.Null(wheel.AutomaticOpenError);
        Assert.Equal(-1, await wheel.QueryPositionAsync());
        Assert.NotEmpty(wheel.LastErrorMessage);
    }

    [Fact]
    public void TryCreateCalibrationSnapshot_ValidFilesCapturesNormalizedPathsAndHashes()
    {
        using var files = CalibrationFiles.Create();

        bool success = SpectrumCalibrationSnapshot.TryCreate(
            "default",
            files.WavelengthPath,
            files.MagnitudePath,
            out SpectrumCalibrationSnapshot? snapshot,
            out string errorMessage);

        Assert.True(success, errorMessage);
        SpectrumCalibrationSnapshot value = Assert.IsType<SpectrumCalibrationSnapshot>(snapshot);
        Assert.Equal("default", value.GroupName);
        Assert.Equal(Path.GetFullPath(files.WavelengthPath), value.WavelengthPath);
        Assert.Equal(Path.GetFullPath(files.MagnitudePath), value.MagnitudePath);
        Assert.Equal(ComputeSha256(files.WavelengthPath), value.WavelengthSha256);
        Assert.Equal(ComputeSha256(files.MagnitudePath), value.MagnitudeSha256);
        Assert.True(value.MatchesConfigured("default", files.WavelengthPath, files.MagnitudePath));
        Assert.False(value.MatchesConfigured("other", files.WavelengthPath, files.MagnitudePath));
        Assert.False(value.MatchesConfigured("default", files.MagnitudePath, files.WavelengthPath));
    }

    [Fact]
    public void TryCreateCalibrationSnapshot_ChangedValidContentProducesDifferentHash()
    {
        using var files = CalibrationFiles.Create();
        Assert.True(SpectrumCalibrationSnapshot.TryCreate(
            "default",
            files.WavelengthPath,
            files.MagnitudePath,
            out SpectrumCalibrationSnapshot? before,
            out string beforeError), beforeError);

        WriteWavelengthFile(files.WavelengthPath, [381d, 780d], FileMode.Create);

        Assert.True(SpectrumCalibrationSnapshot.TryCreate(
            "default",
            files.WavelengthPath,
            files.MagnitudePath,
            out SpectrumCalibrationSnapshot? after,
            out string afterError), afterError);
        Assert.NotNull(before);
        Assert.NotNull(after);
        Assert.NotEqual(before.WavelengthSha256, after.WavelengthSha256);
        Assert.Equal(before.MagnitudeSha256, after.MagnitudeSha256);
        Assert.NotEqual(before, after);
    }

    [Fact]
    public void TryCreateCalibrationSnapshot_InvalidMagnitudeFileReturnsNoSnapshot()
    {
        using var files = CalibrationFiles.Create();
        File.WriteAllBytes(files.MagnitudePath, [0x01, 0x02, 0x03]);

        bool success = SpectrumCalibrationSnapshot.TryCreate(
            "default",
            files.WavelengthPath,
            files.MagnitudePath,
            out SpectrumCalibrationSnapshot? snapshot,
            out string errorMessage);

        Assert.False(success);
        Assert.Null(snapshot);
        Assert.Contains("幅值文件无效", errorMessage);
    }

    [Fact]
    public void AutodarkParam_CountAndEndpointRoundTrip()
    {
        var parameter = new AutodarkParam
        {
            fTimeStart = 50,
            nStepTime = 100,
            nStepCount = 3,
        };

        Assert.Equal(350, parameter.nEndTime);

        parameter.nStepCount = 1;
        Assert.Equal(150, parameter.nEndTime);

        parameter.nEndTime = 350;
        Assert.Equal(3, parameter.nStepCount);
        Assert.Equal(350, parameter.nEndTime);
    }

    [Fact]
    public void AutodarkParam_InvalidRangesClampToSingleInterval()
    {
        var parameter = new AutodarkParam
        {
            fTimeStart = 50,
            nStepTime = 100,
        };

        parameter.nStepCount = 0;
        Assert.Equal(1, parameter.nStepCount);
        Assert.Equal(150, parameter.nEndTime);

        parameter.nEndTime = -100;
        Assert.Equal(1, parameter.nStepCount);

        parameter.nStepCount = 5;
        parameter.nStepTime = 0;
        parameter.nEndTime = 500;
        Assert.Equal(1, parameter.nStepCount);
        Assert.Equal(50, parameter.nEndTime);
    }

    [Fact]
    public void AutodarkParam_LegacyDerivedEndpointCannotOverrideTheConfiguredStepCount()
    {
        var saved = JObject.Parse("""{"fTimeStart":50,"nStepTime":100,"nStepCount":3,"nEndTime":250}""");
        var serializer = new JsonSerializer { ContractResolver = new WpfContractResolver() };

        var parameter = Assert.IsType<AutodarkParam>(saved.ToObject<AutodarkParam>(serializer));

        Assert.Equal(3, parameter.nStepCount);
        Assert.Equal(350, parameter.nEndTime);
        Assert.Null(JObject.FromObject(parameter, serializer)["nEndTime"]);

        var endpointChanges = new List<int>();
        parameter.PropertyChanged += (_, evt) =>
        {
            if (evt.PropertyName == nameof(AutodarkParam.nEndTime))
                endpointChanges.Add(parameter.nEndTime);
        };
        parameter.fTimeStart = 60;
        parameter.nStepTime = 120;
        parameter.nStepCount = 2;
        Assert.Equal(new[] { 360, 420, 300 }, endpointChanges);
    }

    [Fact]
    public void AutodarkParam_DefaultsToShutterAndRequiresExplicitFilterWheelDarkPosition()
    {
        var parameter = new AutodarkParam();

        Assert.Equal(AutoDarkControlMode.Shutter, parameter.ControlMode);
        Assert.Equal(-1, parameter.FilterWheelDarkPosition);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShutterAutoDark_UsesConfiguredDirection(bool reverse)
    {
        using var controller = new FakeShutterController();
        controller.Config.ReverseShutter = reverse;
        var manager = new SpectrometerManager { ShutterController = controller };
        string block = reverse ? "b" : "a", light = reverse ? "a" : "b";
        Assert.Null(controller.IsTransmitting);

        (int result, string error) = await manager.ExecuteDarkOperationWithShutterCoreAsync(true, CancellationToken.None, () =>
        {
            Assert.Equal(new[] { block }, controller.Commands);
            Assert.False(controller.IsTransmitting);
            controller.Commands.Add("dark");
            return 1;
        });

        Assert.Equal(1, result);
        Assert.Empty(error);
        Assert.Equal(new[] { block, "dark", light }, controller.Commands);
        Assert.True(controller.IsTransmitting);
        controller.Config.ReverseShutter = !reverse;
        Assert.False(controller.IsTransmitting);
        controller.IsConnected = false;
        controller.IsConnected = true;
        Assert.Null(controller.IsTransmitting);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShutterAutoDark_BlockFailureSkipsDarkAndAttemptsLightRecovery(bool restoreConfirmed)
    {
        using var controller = new FakeShutterController(blockConfirmed: false, restoreConfirmed: restoreConfirmed);
        var manager = new SpectrometerManager { ShutterController = controller };
        bool captured = false;

        (int result, string error) = await manager.ExecuteDarkOperationWithShutterCoreAsync(true, CancellationToken.None, () =>
        {
            captured = true;
            return 1;
        });

        Assert.Equal(SpectrometerManager.ShutterOperationFailed, result);
        Assert.Contains("未能确认遮光", error);
        if (!restoreConfirmed) Assert.Contains("恢复通光也失败", error);
        Assert.False(captured);
        Assert.Equal(new[] { "a", "b" }, controller.Commands);
    }

    [Fact]
    public async Task ShutterAutoDark_LightRecoveryFailureRejectsSuccess()
    {
        using var controller = new FakeShutterController(restoreConfirmed: false);
        var manager = new SpectrometerManager { ShutterController = controller };

        (int result, string error) = await manager.ExecuteDarkOperationWithShutterCoreAsync(true, CancellationToken.None, () =>
        {
            controller.Commands.Add("dark");
            return 1;
        });

        Assert.Equal(SpectrometerManager.ShutterOperationFailed, result);
        Assert.Contains("未能恢复通光", error);
        Assert.Equal(new[] { "a", "dark", "b" }, controller.Commands);
        Assert.Null(controller.IsTransmitting);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShutterAutoDark_NativeExceptionOrCancellationStillRestoresLight(bool cancelled)
    {
        using var controller = new FakeShutterController();
        var manager = new SpectrometerManager { ShutterController = controller };
        Func<Task> run = () => manager.ExecuteDarkOperationWithShutterCoreAsync(true, new CancellationToken(cancelled), () =>
        {
            controller.Commands.Add("dark");
            throw new InvalidOperationException("native failed");
        });

        if (cancelled) await Assert.ThrowsAnyAsync<OperationCanceledException>(run);
        else await Assert.ThrowsAsync<InvalidOperationException>(run);
        Assert.Equal(cancelled ? new[] { "a", "b" } : new[] { "a", "dark", "b" }, controller.Commands);
    }

    [Fact]
    public Task OpticalButtonsRecoverAfterBackgroundCaptureWithoutUserInput() => WpfTestHost.Invoke(async () =>
    {
        using var shutter = new FakeShutterController();
        using var wheel = new FilterWheelController { IsConnected = true, CurrentPosition = 1 };
        var manager = new SpectrometerManager { ShutterController = shutter, FilterWheelController = wheel };
        var block = new Button { Command = shutter.BlockLightCommand };
        var query = new Button { Command = wheel.QueryPositionCommand };
        var change = new Button { Tag = 2, Command = wheel.SetPositionCommand };
        change.CommandParameter = change;
        var buttons = new[] { block, query, change };
        Assert.All(buttons, button => Assert.True(button.IsEnabled));

        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var capture = manager.TryRunExclusiveAsync(_ => release.Task);
        try
        {
            // A mouse or keyboard event can cause WPF to query the buttons during capture.
            CommandManager.InvalidateRequerySuggested();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.All(buttons, button => Assert.False(button.IsEnabled));
        }
        finally
        {
            release.SetResult(true);
            await capture;
        }
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.All(buttons, button => Assert.True(button.IsEnabled));
    });

    [Fact]
    public async Task CalibrationWheelConfirmsTheRequestedHoleAndClearsUnconfirmedPosition()
    {
        using var wheel = new FakeFilterWheelController(currentPosition: 1, setResults: [true, false]);
        var manager = new SpectrometerManager { FilterWheelController = wheel };
        wheel.Config.Ports = FilterWheelPorts.Five;
        Assert.False(wheel.SetPositionCommand.CanExecute(5));
        Assert.False((await manager.MoveCalibrationWheelAsync(5)).IsSuccess);
        Assert.Empty(wheel.SetPositions);
        wheel.Config.Ports = FilterWheelPorts.Six;
        Assert.False(wheel.SetPositionCommand.CanExecute(5));
        wheel.Config.HoleMapping.Add(new FilterWheelHoleMap { HoleIndex = 5, HoleName = "Spectrum" });
        Assert.False(wheel.SetPositionCommand.CanExecute(null));
        Assert.False(wheel.SetPositionCommand.CanExecute(1));
        Assert.True(wheel.SetPositionCommand.CanExecute(5));
        Assert.True((await manager.MoveCalibrationWheelAsync(5)).IsSuccess);
        Assert.Equal(5, wheel.CurrentPosition);
        Assert.False(wheel.SetPositionCommand.CanExecute(5));
        Assert.True((await manager.MoveCalibrationWheelAsync(5)).IsSuccess);
        Assert.False((await manager.MoveCalibrationWheelAsync(1)).IsSuccess);
        Assert.Equal(-1, wheel.CurrentPosition);
        Assert.Equal(new[] { 5, 1 }, wheel.SetPositions);
    }

    [Fact]
    public void WheelAssociationSurvivesRenameAndRejectsAnotherWheelAtTheSameIndex()
    {
        var wheel = new FilterWheelConfig { Name = "ND 左" };
        var other = new FilterWheelConfig { Name = "ND 右" };
        var config = new CalibrationGroupConfig();
        config.Groups.Add(new CalibrationGroup { GroupName = "ND10", FilterWheelId = other.Id, FilterWheelPosition = 1 });
        config.Groups.Add(new CalibrationGroup { GroupName = "ND8", FilterWheelId = wheel.Id, FilterWheelPosition = 1 });
        config.Groups.Add(new CalibrationGroup { GroupName = "ND100", FilterWheelPosition = 2 });
        var restored = JsonConvert.DeserializeObject<CalibrationGroupConfig>(JsonConvert.SerializeObject(config.Clone()))!;
        var renamed = JsonConvert.DeserializeObject<FilterWheelConfig>(JsonConvert.SerializeObject(wheel))!;
        renamed.Name = "新轮名";
        Assert.Equal("ND8", restored.ResolveWheelGroup(renamed, 1)?.GroupName);
        Assert.Equal("ND10", restored.ResolveWheelGroup(other, 1)?.GroupName);
        Assert.Equal("ND100", restored.ResolveWheelGroup(renamed, 2)?.GroupName);
        Assert.Null(restored.ResolveWheelGroup(new FilterWheelConfig(), 1));
        renamed.HoleMapping.RemoveAt(1);
        Assert.Null(restored.ResolveWheelGroup(renamed, 1));
        Assert.Equal("ND100", restored.ResolveWheelGroup(renamed, 2)?.GroupName);
    }

    [Fact]
    public async Task DeletedDarkSlotCannotBeUsedEvenWhenTheHardwareHasThatPosition()
    {
        using var wheel = new FakeFilterWheelController(currentPosition: 1, setResults: []);
        var manager = new SpectrometerManager { FilterWheelController = wheel };
        manager.AutodarkParam.ControlMode = AutoDarkControlMode.FilterWheel;
        wheel.Config.Ports = FilterWheelPorts.Six;
        wheel.Config.HoleMapping.Add(new FilterWheelHoleMap { HoleIndex = 5, HoleName = "遮光" });
        manager.AutodarkParam.FilterWheelDarkPosition = 5;
        Assert.True(manager.TryGetAutomaticDarkControlReady(out _));
        wheel.Config.HoleMapping.RemoveAt(5);
        Assert.False(manager.TryGetAutomaticDarkControlReady(out _));
        var (code, _) = await manager.ExecuteDarkOperationWithFilterWheelCoreAsync(true, CancellationToken.None,
            () => throw new InvalidOperationException("不应采集暗场"));
        Assert.Equal(SpectrometerManager.FilterWheelOperationFailed, code);
        Assert.Empty(wheel.SetPositions);
    }

    [Theory]
    [InlineData(FilterWheelPorts.Twelve, 10, 11)]
    [InlineData(FilterWheelPorts.Five, 2, 4)]
    [InlineData(FilterWheelPorts.Six, 5, 0)]
    public async Task FilterWheelAutoDark_SwitchesToConfiguredDarkPositionAndRestoresMeasurementPosition(FilterWheelPorts ports, int start, int dark)
    {
        using var controller = new FakeFilterWheelController(currentPosition: start, setResults: [true, true]);
        controller.Config.Ports = ports;
        if (ports == FilterWheelPorts.Twelve)
            controller.Config.HoleMapping.Add(new FilterWheelHoleMap { HoleIndex = 11, HoleName = "遮光" });
        var manager = new SpectrometerManager { FilterWheelController = controller };
        manager.AutodarkParam.ControlMode = AutoDarkControlMode.FilterWheel;
        manager.AutodarkParam.FilterWheelDarkPosition = dark;
        Assert.True(manager.TryGetAutomaticDarkControlReady(out _));
        bool capturedInDarkPosition = false;

        (int result, string error) = await manager.ExecuteDarkOperationWithFilterWheelCoreAsync(
            requireAutomaticControl: true,
            CancellationToken.None,
            () =>
            {
                capturedInDarkPosition = controller.CurrentPosition == dark;
                return 1;
            });

        Assert.Equal(1, result);
        Assert.Equal(string.Empty, error);
        Assert.True(capturedInDarkPosition);
        Assert.Equal(new[] { dark, start }, controller.SetPositions);
        Assert.Equal(start, controller.CurrentPosition);
    }

    [Fact]
    public async Task FilterWheelAutoDark_RestoreFailureRejectsMeasurementSuccess()
    {
        var controller = new FakeFilterWheelController(currentPosition: 1, setResults: [true, false]);
        var manager = new SpectrometerManager { FilterWheelController = controller };
        manager.AutodarkParam.FilterWheelDarkPosition = 3;

        (int result, string error) = await manager.ExecuteDarkOperationWithFilterWheelCoreAsync(
            requireAutomaticControl: true,
            CancellationToken.None,
            () => 1);

        Assert.Equal(SpectrometerManager.FilterWheelOperationFailed, result);
        Assert.Contains("恢复测量孔位 1", error);
        Assert.Equal(new[] { 3, 1 }, controller.SetPositions);
    }

    [Fact]
    public async Task FilterWheelAutoDark_AutomaticMeasurementCannotStartAtDarkPosition()
    {
        var controller = new FakeFilterWheelController(currentPosition: 4, setResults: []);
        var manager = new SpectrometerManager { FilterWheelController = controller };
        manager.AutodarkParam.FilterWheelDarkPosition = 4;
        bool captured = false;

        (int result, string error) = await manager.ExecuteDarkOperationWithFilterWheelCoreAsync(
            requireAutomaticControl: true,
            CancellationToken.None,
            () =>
            {
                captured = true;
                return 1;
            });

        Assert.Equal(SpectrometerManager.FilterWheelOperationFailed, result);
        Assert.Contains("无法确定校零后要恢复的测量孔位", error);
        Assert.False(captured);
        Assert.Empty(controller.SetPositions);
    }

    private static string ComputeSha256(string path)
    {
        using FileStream stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static void WriteWavelengthFile(
        string path,
        IReadOnlyList<double> wavelengths,
        FileMode mode = FileMode.CreateNew)
    {
        using var stream = new FileStream(path, mode, FileAccess.Write);
        using var writer = new BinaryWriter(stream);
        writer.Write(checked((ulong)(sizeof(ulong) + wavelengths.Count * sizeof(double))));
        foreach (double wavelength in wavelengths)
            writer.Write(wavelength);
    }

    private static void WriteMagnitudeFile(
        string path,
        IReadOnlyList<double> wavelengths,
        IReadOnlyList<double> coefficients)
    {
        Assert.Equal(wavelengths.Count, coefficients.Count);
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        using var writer = new BinaryWriter(stream);
        writer.Write(checked((ulong)(24 + wavelengths.Count * 2 * sizeof(double))));
        writer.Write(4f);
        writer.Write(683);
        writer.Write(checked((ulong)wavelengths.Count));
        foreach (double wavelength in wavelengths)
            writer.Write(wavelength);
        foreach (double coefficient in coefficients)
            writer.Write(coefficient);
    }

    private sealed class CalibrationFiles : IDisposable
    {
        public string WavelengthPath { get; }
        public string MagnitudePath { get; }

        private CalibrationFiles(string wavelengthPath, string magnitudePath)
        {
            WavelengthPath = wavelengthPath;
            MagnitudePath = magnitudePath;
        }

        public static CalibrationFiles Create()
        {
            string prefix = Path.Combine(Path.GetTempPath(), $"spectrum-calibration-{Guid.NewGuid():N}");
            string wavelengthPath = $"{prefix}-wave.dat";
            string magnitudePath = $"{prefix}-magnitude.dat";
            WriteWavelengthFile(wavelengthPath, [380d, 780d]);
            WriteMagnitudeFile(magnitudePath, [380d, 780d], [1d, 1d]);
            return new CalibrationFiles(wavelengthPath, magnitudePath);
        }

        public void Dispose()
        {
            if (File.Exists(WavelengthPath))
                File.Delete(WavelengthPath);
            if (File.Exists(MagnitudePath))
                File.Delete(MagnitudePath);
        }
    }

    private sealed class FakeShutterController : ShutterController
    {
        private readonly bool blockConfirmed;
        public List<string> Commands { get; } = [];
        public bool RestoreConfirmed { get; set; }
        public override global::Spectrum.Configs.ShutterConfig Config { get; } = new();

        public FakeShutterController(bool blockConfirmed = true, bool restoreConfirmed = true)
        {
            IsConnected = true;
            this.blockConfirmed = blockConfirmed;
            RestoreConfirmed = restoreConfirmed;
        }

        protected override Task<bool> SendCommand(string cmd, string expectedResponse)
        {
            Commands.Add(cmd);
            bool block = cmd == (Config.ReverseShutter ? "b" : "a");
            return Task.FromResult(block ? blockConfirmed : RestoreConfirmed);
        }
    }

    private sealed class FakeFilterWheelController : FilterWheelController
    {
        private readonly Queue<bool> setResults;

        public FakeFilterWheelController(int currentPosition, IEnumerable<bool> setResults)
        {
            CurrentPosition = currentPosition;
            IsConnected = true;
            this.setResults = new Queue<bool>(setResults);
        }

        public List<int> SetPositions { get; } = [];

        public override Task<int> QueryPositionAsync() => Task.FromResult(CurrentPosition);

        public override Task<bool> SetPositionAsync(int position)
        {
            SetPositions.Add(position);
            bool success = setResults.Count == 0 || setResults.Dequeue();
            if (success)
                CurrentPosition = position;
            return Task.FromResult(success);
        }
    }
}
