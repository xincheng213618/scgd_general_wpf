using ColorVision.UI.Json;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Spectrum.Configs;

namespace Spectrum.Tests;

[Collection("LocalSpectrumDriver")]
public sealed class PluginShutterDirectionTests
{
    [Fact]
    public async Task ManualOpticalCommandsAndMeasurementsCannotInterleave()
    {
        using var shutter = new RecordingShutter();
        var manager = new SpectrometerManager { ShutterController = shutter };
        int moved = 0;
        Task<bool> Move() => Task.FromResult(++moved == 1);
        await manager.RunExclusiveAsync(async _ =>
        {
            Assert.False(await manager.TryRunOpticalControlAsync(Move));
            Assert.Equal(0, moved);
            Assert.False(shutter.TransmitLightCommand.CanExecute(null));
            shutter.TransmitLightCommand.Execute(null);
            Assert.Empty(shutter.Commands);
            return true;
        });
        Assert.True(await manager.TryRunOpticalControlAsync(async () =>
        {
            var attempt = await manager.TryRunExclusiveAsync<bool>(_ => throw new InvalidOperationException());
            Assert.False(attempt.Entered);
            return await Move();
        }));
        Assert.Equal(1, moved);
        Assert.False(manager.IsDeviceBusy);
    }

    [Theory]
    [InlineData("a", "b", true)]
    [InlineData("a", "b", false)]
    [InlineData("b", "a", true)]
    [InlineData("b", "a", false)]
    [InlineData("ON", "OFF", false)]
    public async Task OnlyReverseSettingControlsManualAndAutoDarkRegardlessOfOldFields(
        string open, string close, bool openForDark)
    {
        var json = new JObject { ["OpenCmd"] = open, ["CloseCmd"] = close, ["OpenForDark"] = openForDark };
        using var shutter = new RecordingShutter { Settings = json.ToObject<ShutterConfig>()! };
        var manager = new SpectrometerManager { ShutterController = shutter };
        Assert.False(shutter.Config.ReverseShutter);
        shutter.BlockLightCommand.Execute(null);
        shutter.TransmitLightCommand.Execute(null);
        var result = await manager.ExecuteDarkOperationWithShutterCoreAsync(true, CancellationToken.None, () =>
        {
            shutter.Commands.Add("dark");
            return 1;
        });
        Assert.Equal(1, result.Result);
        Assert.Equal(new[] { "a", "b", "a", "dark", "b" }, shutter.Commands);

        shutter.Config.ReverseShutter = true;
        Assert.Equal(5, shutter.Commands.Count);
        var settings = new JsonSerializerSettings { ContractResolver = new WpfContractResolver() };
        var saved = JObject.Parse(JsonConvert.SerializeObject(shutter.Config, settings));
        Assert.True(saved.Value<bool>("ReverseShutter"));
        Assert.Null(saved["OpenCmd"]);
        Assert.Null(saved["CloseCmd"]);
        Assert.Null(saved["OpenForDark"]);
        using var restored = new RecordingShutter { Settings = saved.ToObject<ShutterConfig>()! };
        Assert.True(await restored.SetTransmitting(false));
        Assert.True(await restored.SetTransmitting(true));
        Assert.Equal(new[] { "b", "a" }, restored.Commands);
    }

    [Fact]
    public void MissingSettingsUseDefaultDirectionAndExplicitReverseWinsOverObsoleteFields()
    {
        Assert.False(JObject.Parse("""{"ShutterConfig":null}""").ToObject<SpectrumConfig>()!.ShutterConfig.ReverseShutter);
        Assert.False(JObject.Parse("""{"OpenCmd":"b","CloseCmd":"a"}""").ToObject<ShutterConfig>()!.ReverseShutter);
        var config = JObject.Parse("""{"ReverseShutter":true,"OpenCmd":"a","CloseCmd":"b","OpenForDark":true}""").ToObject<ShutterConfig>()!;
        Assert.True(config.ReverseShutter);
    }

    [Theory]
    [InlineData(false, 2000f, 40000f, false, false)]
    [InlineData(true, 2000f, 40000f, false, false)]
    [InlineData(false, 40000f, 2000f, false, true)]
    [InlineData(true, 40000f, 2000f, false, true)]
    [InlineData(false, 2000f, 65535f, false, false)]
    [InlineData(true, 65535f, 67000f, true, null)]
    [InlineData(false, 2000f, 2500f, false, null)]
    public async Task SamplesAThenBAtFixedExposureAndOnlyRecommendsDirection(
        bool reverse, float aPeak, float bPeak, bool bothSaturated, bool? recommendedReverse)
    {
        using var shutter = new RecordingShutter();
        Assert.False(shutter.Config.ReverseShutter);
        shutter.Config.ReverseShutter = reverse;
        var captures = new List<(string Command, float Time, int Average)>();
        var manager = ConnectedManager(shutter, (IntPtr _, float time, int average, float[] samples, out int count) =>
        {
            string command = shutter.Commands[^1];
            captures.Add((command, time, average));
            count = 3;
            samples[1] = command == "a" ? aPeak : bPeak;
            samples[count] = 80000f; // Outside the valid sample range.
            return 1;
        });

        var result = await manager.CheckShutterDirectionAsync(null, CancellationToken.None);

        Assert.Equal(new[] { ("a", 123.5f, 3), ("b", 123.5f, 3) }, captures);
        Assert.Equal(reverse ? new[] { "a", "b", "a" } : new[] { "a", "b" }, shutter.Commands);
        Assert.Equal((aPeak, bPeak), (result.APeak, result.BPeak));
        Assert.Equal((123.5f, 3), (result.IntegralTime, result.NumberOfAverage));
        Assert.Equal(bothSaturated, result.BothSaturated);
        Assert.Equal(recommendedReverse, result.RecommendedReverse);
        Assert.Equal(reverse, result.ReverseShutter);
        Assert.Equal(reverse, shutter.Config.ReverseShutter);
    }

    [Theory]
    [InlineData(false, "acknowledgement")]
    [InlineData(false, "capture")]
    [InlineData(false, "cancel")]
    [InlineData(true, "acknowledgement")]
    [InlineData(true, "capture")]
    [InlineData(true, "cancel")]
    public async Task FailedOrCancelledDarkStepRestoresConfiguredLightAndReleasesDevice(bool reverse, string failure)
    {
        using var stop = new CancellationTokenSource();
        int darkStep = reverse ? 2 : 1;
        using var shutter = new RecordingShutter { RejectCommandNumber = failure == "acknowledgement" ? darkStep : 0 };
        shutter.Config.ReverseShutter = reverse;
        int captures = 0;
        var manager = ConnectedManager(shutter, (IntPtr _, float _, int _, float[] _, out int count) =>
        {
            count = 2;
            if (++captures != darkStep) return 1;
            if (failure == "cancel") stop.Cancel();
            return failure == "capture" ? -3 : 1;
        });

        Func<Task> check = () => manager.CheckShutterDirectionAsync(null, stop.Token);
        if (failure == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(check);
        else await Assert.ThrowsAsync<InvalidOperationException>(check);

        Assert.Equal(reverse ? new[] { "a", "b", "a" } : new[] { "a", "b" }, shutter.Commands);
        Assert.Equal(failure == "acknowledgement" ? darkStep - 1 : darkStep, captures);
        Assert.False(manager.IsDeviceBusy);
    }

    [Fact]
    public async Task AutoDarkRestoresOriginalDirectionAndRejectsResultAfterSettingsChange()
    {
        using var shutter = new RecordingShutter();
        var manager = new SpectrometerManager { ShutterController = shutter };
        var result = await manager.ExecuteDarkOperationWithShutterCoreAsync(true, CancellationToken.None, () =>
        {
            shutter.Config.ReverseShutter = true;
            return 1;
        });
        Assert.Equal(SpectrometerManager.ShutterOperationFailed, result.Result);
        Assert.Equal(new[] { "a", "b" }, shutter.Commands);
    }

    [Fact]
    public async Task DiagnosticUsesOneSynchronizedExposureRegardlessOfAutoOptionsAndReversal()
    {
        using var shutter = new RecordingShutter { Settings = new ShutterConfig { ReverseShutter = true } };
        var timings = new List<(float, int)>();
        var manager = ConnectedManager(shutter, (IntPtr _, float time, int average, float[] values, out int count) =>
        {
            timings.Add((time, average));
            count = 1;
            values[0] = shutter.Commands[^1] == "a" ? 50000 : 500;
            return 1;
        });
        manager.EnableAutodark = manager.EnableAutoIntegration = true;
        manager.IntTime = 4;
        manager.Average = 2;
        manager.GetDataConfig.IsSyncFrequencyEnabled = true;
        manager.GetDataConfig.Syncfreq = 100;
        manager.GetDataConfig.SyncfreqFactor = 3;
        var result = await manager.CheckShutterDirectionAsync(null, default);
        Assert.Equal(new[] { "a", "b", "a" }, shutter.Commands);
        Assert.Equal(new[] { (10f / 3f, 18), (10f / 3f, 18) }, timings);
        Assert.True(result.MatchesSetting);
        Assert.Equal((4f, 2), (manager.IntTime, manager.Average));
    }

    [Fact]
    public async Task ChangingWheelPositionInvalidatesCheckAndPreservesDarkData()
    {
        using var shutter = new RecordingShutter();
        using var wheel = new DriftingWheel { IsConnected = true, CurrentPosition = 1 };
        var manager = ConnectedManager(shutter, (IntPtr _, float _, int _, float[] samples, out int count) =>
        {
            count = 1;
            samples[0] = 8888;
            return 1;
        });
        manager.FilterWheelController = wheel;
        var dark = manager.DarkSamples;
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.CheckShutterDirectionAsync(null, default));
        Assert.Equal(new[] { "a", "b" }, shutter.Commands);
        Assert.Same(dark.Values, manager.DarkSamples.Values);
        Assert.Equal(0, dark.Values[0]);
        Assert.Equal(1, wheel.CurrentPosition);
        Assert.Equal(2, wheel.ReadCount);
    }

    [Theory]
    [InlineData(0, 1f)]
    [InlineData(2, 1f)]
    [InlineData(9999, 1f)]
    [InlineData(1, float.NaN)]
    public async Task RejectsInvalidOrInconsistentRawSamples(int secondCount, float secondSample)
    {
        using var shutter = new RecordingShutter();
        shutter.Config.ReverseShutter = true;
        var manager = ConnectedManager(shutter, (IntPtr _, float _, int _, float[] samples, out int count) =>
        {
            count = shutter.Commands.Count == 1 ? 1 : secondCount;
            samples[0] = shutter.Commands.Count == 1 ? 40000 : secondSample;
            return 1;
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.CheckShutterDirectionAsync(null, default));
        Assert.Equal(new[] { "a", "b", "a" }, shutter.Commands);
    }

    [Fact]
    public async Task FailedLightRestorationRejectsOtherwiseSuccessfulCheck()
    {
        using var shutter = new RecordingShutter { RejectCommandNumber = 3 };
        shutter.Config.ReverseShutter = true;
        var manager = ConnectedManager(shutter, (IntPtr _, float _, int _, float[] samples, out int count) =>
        {
            count = 2;
            samples[0] = shutter.Commands.Count == 1 ? 40000f : 2000f;
            return 1;
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.CheckShutterDirectionAsync(null, CancellationToken.None));
        Assert.Equal(new[] { "a", "b", "a" }, shutter.Commands);
        Assert.False(manager.IsDeviceBusy);
    }

    [Fact]
    public async Task BusyDeviceRejectsCheckBeforeShutterOrCapture()
    {
        using var shutter = new RecordingShutter();
        var manager = ConnectedManager(shutter, (IntPtr _, float _, int _, float[] _, out int _) =>
            throw new NotSupportedException("A busy device must not capture."));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.RunExclusiveAsync(
            token => manager.CheckShutterDirectionAsync(null, token), timeout.Token));

        Assert.Empty(shutter.Commands);
        Assert.False(manager.IsDeviceBusy);
    }

    private static SpectrometerManager ConnectedManager(RecordingShutter shutter, SpectrometerManager.CaptureRawSamples capture)
    {
        var manager = new SpectrometerManager { ShutterController = shutter, CaptureRaw = capture, IntTime = 123.5f, Average = 3 };
        typeof(SpectrometerManager).GetProperty(nameof(SpectrometerManager.Handle))!.SetValue(manager, new IntPtr(123));
        typeof(SpectrometerManager).GetProperty(nameof(SpectrometerManager.IsConnected))!.SetValue(manager, true);
        return manager;
    }

    private sealed class DriftingWheel : FilterWheelController
    {
        public int ReadCount { get; private set; }
        internal override Task<int> ReadPositionAsync() => Task.FromResult(++ReadCount);
    }

    private sealed class RecordingShutter : ShutterController
    {
        public RecordingShutter() => IsConnected = true;

        public ShutterConfig Settings { get; init; } = new() { DelayTime = 0 };
        public override ShutterConfig Config => Settings;
        public List<string> Commands { get; } = [];
        public int RejectCommandNumber { get; init; }

        protected override Task<bool> SendCommand(string command, string expectedResponse)
        {
            Assert.True(command is "a" or "b");
            Assert.Equal(command == "a" ? "turn on" : "turn off", expectedResponse);
            Commands.Add(command);
            return Task.FromResult(Commands.Count != RejectCommandNumber);
        }
    }
}
