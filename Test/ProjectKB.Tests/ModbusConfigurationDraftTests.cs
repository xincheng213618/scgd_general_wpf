using ProjectKB.Modbus;
using Xunit;

namespace ProjectKB.Tests;

public sealed class ModbusConfigurationDraftTests
{
    [Fact]
    public async Task AbandonedPresetEditsStayLocalAndConnectionTestUsesTheClickedDraft()
    {
        var active = new ModbusConfig { Name = "A", Host = "plc-a", Port = 502, RegisterAddress = 11 };
        var preset = new ModbusConfig { Name = "B", Host = "plc-b", Port = 503, RegisterAddress = 22 };
        var settings = new ModbusSetting { ModbusConfig = active, ModbusConfigs = [preset] };
        var drafts = new ModbusConfigurationDraft(settings);
        var selected = drafts.Profiles[1];
        selected.Port = 504;
        selected.RegisterAddress = 33;

        var clickedTarget = ModbusTarget.Capture(selected);
        var completeProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ModbusTarget? probed = null;
        Task<bool> probe = ModbusControl.TestConnectAsync(clickedTarget, async (target, _) =>
        {
            await completeProbe.Task;
            probed = target;
            return [0];
        });
        selected.Host = "edited-after-click";
        selected.Port = 505;
        selected.RegisterAddress = 44;
        drafts.Profiles.Remove(selected);
        drafts.Profiles[0].Name = "edited-current";
        completeProbe.SetResult();

        Assert.True(await probe);
        Assert.Equal<ModbusTarget?>(new ModbusTarget("plc-b", 504, 33), probed);
        Assert.Same(active, settings.ModbusConfig);
        Assert.Equal("A", settings.ModbusConfig.Name);
        Assert.Equal(new ModbusTarget("plc-a", 502, 11), ModbusTarget.Capture(settings.ModbusConfig));
        Assert.Same(preset, Assert.Single(settings.ModbusConfigs));
        Assert.Equal(new ModbusTarget("plc-b", 503, 22), ModbusTarget.Capture(preset));
    }

    [Fact]
    public void ApplyPromotesSelectedProfileAndKeepsRemainingDraftsAsPresets()
    {
        var active = new ModbusConfig { Name = "A", Host = "plc-a", RegisterAddress = 11 };
        var preset = new ModbusConfig { Name = "B", Host = "plc-b", RegisterAddress = 22 };
        var settings = new ModbusSetting { ModbusConfig = active, ModbusConfigs = [preset] };
        var drafts = new ModbusConfigurationDraft(settings);
        var selected = drafts.Profiles[1];
        selected.Name = string.Empty;
        selected.Port = 503;
        selected.RegisterAddress = 33;
        drafts.Profiles.Add(new ModbusConfig { Name = "C", Host = "plc-c" });

        ModbusTarget target = drafts.Apply(settings, selected);
        selected.RegisterAddress = 44;

        Assert.Equal(new ModbusTarget("plc-b", 503, 33), target);
        Assert.Equal(target, ModbusTarget.Capture(settings.ModbusConfig));
        Assert.Equal("plc-b_503", settings.ModbusConfig.Name);
        Assert.Equal(["A", "C"], settings.ModbusConfigs.Select(profile => profile.Name));
        Assert.NotSame(drafts.Profiles[0], settings.ModbusConfigs[0]);
    }
}
