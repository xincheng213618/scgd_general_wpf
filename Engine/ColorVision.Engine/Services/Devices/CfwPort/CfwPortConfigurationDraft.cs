using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;

namespace ColorVision.Engine.Services.Devices.CfwPort;

[DisplayName("滤色轮配置")]
public sealed class CfwPortConfigurationDraft : ConfigCfwPort
{
    private JObject initialServiceSettings = null!;
    private bool initialUseLocalCfwPort;
    private bool initialLocalAutoConnect;
    private (int Count, int Start, string First, string Second) initialLayout;

    [JsonIgnore]
    public int WheelCount { get => wheelCount; set { wheelCount = value; OnPropertyChanged(); } }
    private int wheelCount = 1;

    [JsonIgnore]
    public int SecondWheelStart { get; set; }

    [JsonIgnore]
    public string FirstWheelName { get; set; } = string.Empty;

    [JsonIgnore]
    public string SecondWheelName { get; set; } = string.Empty;

    [JsonIgnore]
    [DisplayName("使用本地滤色轮"), Description("当前电脑直连串口。关闭当前连接后切换生效。本地模式不使用 SN 授权或服务连接。")]
    public bool UseLocalCfwPort { get => useLocalCfwPort; set { useLocalCfwPort = value; OnPropertyChanged(); } }
    private bool useLocalCfwPort;

    [JsonIgnore, DisplayName("AutoConnect"), Description("LocalAutoConnectHint"), PropertyVisibility(nameof(UseLocalCfwPort))]
    public bool LocalAutoConnect { get => localAutoConnect; set => SetProperty(ref localAutoConnect, value); }
    private bool localAutoConnect;

    internal static CfwPortConfigurationDraft From(ConfigCfwPort config, DisplayCfwPortConfig display)
    {
        var draft = JsonConvert.DeserializeObject<CfwPortConfigurationDraft>(JsonConvert.SerializeObject(config))!;
        draft.initialServiceSettings = JObject.FromObject(draft);
        draft.UseLocalCfwPort = draft.initialUseLocalCfwPort = display.UseLocalCfwPort;
        draft.LocalAutoConnect = draft.initialLocalAutoConnect = display.LocalAutoConnect;
        draft.WheelCount = display.WheelCount;
        draft.SecondWheelStart = display.SecondWheelStart;
        draft.FirstWheelName = display.FirstWheelName;
        draft.SecondWheelName = display.SecondWheelName;
        draft.initialLayout = (draft.WheelCount, draft.SecondWheelStart, draft.FirstWheelName, draft.SecondWheelName);
        return draft;
    }

    internal string? ValidateWheelLayout(IEnumerable<int>? mappedHoles)
    {
        if (WheelCount == 1) return null;
        if (WheelCount != 2) return EngineLocalization.Get("滤轮数量只能为 1 或 2。");
        if (string.IsNullOrWhiteSpace(FirstWheelName) || string.IsNullOrWhiteSpace(SecondWheelName))
            return EngineLocalization.Get("请填写两只滤轮的名称。");
        if (SecondWheelStart < 1 || SecondWheelStart >= Ports)
            return EngineLocalization.Get("第二轮起始孔位必须大于 0 且小于总孔位数。");
        if (mappedHoles != null && (!mappedHoles.Any(i => i >= 0 && i < SecondWheelStart) || !mappedHoles.Any(i => i >= SecondWheelStart && i < Ports)))
            return EngineLocalization.Get("按当前孔位映射，每只滤轮至少需要一个有效孔位。");
        return null;
    }

    internal (bool ServiceChanged, bool DisplayChanged) Apply(ConfigCfwPort config, DisplayCfwPortConfig display)
    {
        var serviceSettings = JObject.FromObject(this);
        bool serviceChanged = !JToken.DeepEquals(initialServiceSettings, serviceSettings);
        bool displayChanged = UseLocalCfwPort != initialUseLocalCfwPort && display.UseLocalCfwPort != UseLocalCfwPort;
        if (serviceChanged) JsonConvert.PopulateObject(serviceSettings.ToString(Formatting.None), config);
        if (displayChanged) display.UseLocalCfwPort = UseLocalCfwPort;
        if (LocalAutoConnect != initialLocalAutoConnect && display.LocalAutoConnect != LocalAutoConnect)
        {
            display.LocalAutoConnect = LocalAutoConnect;
            displayChanged = true;
        }
        // Preserve live changes to fields the operator did not edit, including the hidden single-wheel settings.
        if (WheelCount == 2)
        {
            if (FirstWheelName != initialLayout.First && display.FirstWheelName != FirstWheelName.Trim())
            {
                display.FirstWheelName = FirstWheelName.Trim();
                displayChanged = true;
            }
            if (SecondWheelName != initialLayout.Second && display.SecondWheelName != SecondWheelName.Trim())
            {
                display.SecondWheelName = SecondWheelName.Trim();
                displayChanged = true;
            }
            if (SecondWheelStart != initialLayout.Start && display.SecondWheelStart != SecondWheelStart)
            {
                display.SecondWheelStart = SecondWheelStart;
                displayChanged = true;
            }
        }
        if (WheelCount != initialLayout.Count && display.WheelCount != WheelCount)
        {
            display.WheelCount = WheelCount;
            displayChanged = true;
        }
        return (serviceChanged, displayChanged);
    }
}
