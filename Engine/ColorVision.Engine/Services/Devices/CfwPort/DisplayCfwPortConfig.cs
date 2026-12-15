using System.ComponentModel;

namespace ColorVision.Engine.Services.Devices.CfwPort;

public sealed class DisplayCfwPortConfig : IDisplayConfigBase
{
    [DisplayName("使用本地滤色轮"), Description("由当前电脑通过串口直接连接。请先关闭当前连接再切换；本地设置仅保存在当前电脑。")]
    public bool UseLocalCfwPort { get => useLocalCfwPort; set => SetProperty(ref useLocalCfwPort, value); }
    private bool useLocalCfwPort;

    public bool EnableCameraCompatibility { get => enableCameraCompatibility; set => SetProperty(ref enableCameraCompatibility, value); }
    private bool enableCameraCompatibility;

    public string CameraCompatibilityPort { get => cameraCompatibilityPort; set => SetProperty(ref cameraCompatibilityPort, value ?? string.Empty); }
    private string cameraCompatibilityPort = string.Empty;

    public int WheelCount { get => wheelCount; set { if (wheelCount != value) SetProperty(ref wheelCount, value); } }
    private int wheelCount = 1;

    public int SecondWheelStart { get => secondWheelStart; set { if (secondWheelStart != value) SetProperty(ref secondWheelStart, value); } }
    private int secondWheelStart = 5;

    public string FirstWheelName { get => firstWheelName; set => SetProperty(ref firstWheelName, value ?? string.Empty); }
    private string firstWheelName = "ND 1";

    public string SecondWheelName { get => secondWheelName; set => SetProperty(ref secondWheelName, value ?? string.Empty); }
    private string secondWheelName = "ND 2";

    public int? FirstWheelTargetPortNum { get => firstWheelTargetPortNum; set => SetProperty(ref firstWheelTargetPortNum, value); }
    private int? firstWheelTargetPortNum;

    public int? SecondWheelTargetPortNum { get => secondWheelTargetPortNum; set => SetProperty(ref secondWheelTargetPortNum, value); }
    private int? secondWheelTargetPortNum;

    internal bool UsesTwoWheels(int ports) => WheelCount == 2 && SecondWheelStart > 0 && SecondWheelStart < ports;

    public int? PortNum { get => portNum; set { if (portNum == value) return; portNum = value; OnPropertyChanged(); } }
    private int? portNum;

    public int? TargetPortNum { get => targetPortNum; set => SetProperty(ref targetPortNum, value); }
    private int? targetPortNum;
}
