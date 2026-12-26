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

    private sealed class RecordingShutter : ShutterController
    {
        public RecordingShutter() => IsConnected = true;

        public ShutterConfig Settings { get; init; } = new() { DelayTime = 0 };
        public override ShutterConfig Config => Settings;
        public List<string> Commands { get; } = [];

        protected override Task<bool> SendCommand(string command, string expectedResponse)
        {
            Assert.True(command is "a" or "b");
            Assert.Equal(command == "a" ? "turn on" : "turn off", expectedResponse);
            Commands.Add(command);
            return Task.FromResult(true);
        }
    }
}
