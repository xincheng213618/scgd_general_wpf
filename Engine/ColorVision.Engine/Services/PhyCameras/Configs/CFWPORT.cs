using ColorVision.Common.MVVM;
using ColorVision.Engine.PropertyEditor;
using ColorVision.Engine.Services.Devices.CfwPort;
using ColorVision.Engine.Utilities;
using cvColorVision;
using Newtonsoft.Json;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;

namespace ColorVision.Engine.Services.PhyCameras.Configs
{
    public enum CfwControlMode
    {
        [LocalizedDescription("本地滤轮设备")] LocalDevice,
        [LocalizedDescription("串口（兼容）")] SerialCompatibility,
        [LocalizedDescription("相机内置滤轮")] CameraBuiltIn
    }

    public class CFWPORT : ViewModelBase
    {
        public CFWPORT CloneForEdit()
        {
            var copy = this.Clone();
            copy.ChannelCfgs = ChannelCfgs?
                .Select(item => new ChannelCfg { Cfwport = item.Cfwport, Chtype = item.Chtype })
                .ToList() ?? new List<ChannelCfg>();
            copy.NDRate = NDRate?.ToList() ?? [];
            copy.NDCaliNameGroups = NDCaliNameGroups?.ToList() ?? [];
            return copy;
        }

        public void EnsureChannelCfgsForEdit()
        {
            ChannelCfgs ??= [];
            if (ChannelCfgs.Count < 3)
                ChannelCfgs = [.. ChannelCfgs, .. DefaultChannels().Skip(ChannelCfgs.Count)];
        }

        internal void ResetChannels() => ChannelCfgs = [.. DefaultChannels(), .. ChannelCfgs.Skip(3)];

        private static ChannelCfg[] DefaultChannels() =>
        [
            new() { Cfwport = 0, Chtype = ImageChannelType.Gray_Y },
            new() { Cfwport = 1, Chtype = ImageChannelType.Gray_X },
            new() { Cfwport = 2, Chtype = ImageChannelType.Gray_Z }
        ];

        public void NormalizeChannelCfgsForSave()
        {
            EnsureChannelCfgsForEdit();
            if (IsLocalWheelEnabled)
            {
                SzComName = string.Empty;
                IsNDPort = false;
                if (ChannelCfgs.Count > 3)
                    ChannelCfgs = ChannelCfgs.GetRange(0, 3);
            }
            else if (!IsBingNDDevice || IsCOM)
                UseLocalBoundWheel = false;
        }

        // Direct control uses the device code. Camera COM and legacy ND options do not apply.
        public bool ShouldSerializeIsBingNDDevice() => !IsLocalWheelEnabled;
        public bool ShouldSerializeIsCOM() => !IsLocalWheelEnabled;
        public bool ShouldSerializeSzComName() => !IsLocalWheelEnabled;
        public bool ShouldSerializeBaudRate() => !IsLocalWheelEnabled;
        public bool ShouldSerializeCFWNum() => !IsLocalWheelEnabled;
        public bool ShouldSerializeIsCFWNum1() => !IsLocalWheelEnabled;
        public bool ShouldSerializeIsCFWNum2() => !IsLocalWheelEnabled;
        public bool ShouldSerializeIsCFWNum3() => !IsLocalWheelEnabled;
        public bool ShouldSerializeEnableResetND() => !IsLocalWheelEnabled;
        public bool ShouldSerializeIsNDPort() => !IsLocalWheelEnabled;
        public bool ShouldSerializeNDMaxExpTime() => !IsLocalWheelEnabled;
        public bool ShouldSerializeNDMinExpTime() => !IsLocalWheelEnabled;
        public bool ShouldSerializeNDRate() => !IsLocalWheelEnabled;
        public bool ShouldSerializeNDCaliNameGroups() => !IsLocalWheelEnabled;

        public bool IsUseCFW
        {
            get => _IsUseCFW;
            set
            {
                SetProperty(ref _IsUseCFW, value);
                NotifyWheelModeChanged();
            }
        }
        private bool _IsUseCFW;

        // PropertyEditSession omits non-browsable values from its snapshots.
        [JsonIgnore, Browsable(false)]
        public bool ShowLegacyFields => false;

        [PropertyVisibility(nameof(ShowLegacyFields))]
        public bool IsBingNDDevice
        {
            get => _IsBingNDDevice;
            set
            {
                if (_IsBingNDDevice == value)
                {
                    return;
                }

                _IsBingNDDevice = value;
                if (value && _IsCOM)
                {
                    _IsCOM = false;
                    OnPropertyChanged(nameof(IsCOM));
                }

                OnPropertyChanged();
                NotifyWheelModeChanged();
            }
        }
        private bool _IsBingNDDevice = true;

        [LocalizedDisplayName("滤轮设备"), PropertyEditorType(typeof(DeviceNameEditor)), DeviceSourceType(typeof(DeviceCfwPort)), PropertyVisibility(nameof(IsLocalWheelEnabled))]
        public string NDBindDeviceCode { get => _NDBindDeviceCode; set { _NDBindDeviceCode = value; OnPropertyChanged(); } }
        private string _NDBindDeviceCode = "";

        [PropertyVisibility(nameof(ShowLegacyFields))]
        public bool UseLocalBoundWheel
        {
            get => useLocalBoundWheel;
            set
            {
                SetProperty(ref useLocalBoundWheel, value);
                NotifyWheelModeChanged();
            }
        }
        private bool useLocalBoundWheel;

        [JsonIgnore, LocalizedDisplayName("控制方式"), PropertyVisibility(nameof(IsUseCFW))]
        public CfwControlMode ControlMode
        {
            get => IsCOM ? CfwControlMode.SerialCompatibility
                : IsBingNDDevice && UseLocalBoundWheel ? CfwControlMode.LocalDevice : CfwControlMode.CameraBuiltIn;
            set
            {
                // Copying an old service binding must not convert it into a direct connection.
                if (ControlMode == value) return;
                _IsBingNDDevice = useLocalBoundWheel = value == CfwControlMode.LocalDevice;
                _IsCOM = value == CfwControlMode.SerialCompatibility;
                OnPropertyChanged(nameof(IsBingNDDevice));
                OnPropertyChanged(nameof(UseLocalBoundWheel));
                OnPropertyChanged(nameof(IsCOM));
                NotifyWheelModeChanged();
            }
        }

        [JsonIgnore, Browsable(false)]
        public bool IsLocalWheelEnabled => IsUseCFW && IsBingNDDevice && !IsCOM && UseLocalBoundWheel;

        [JsonIgnore, Browsable(false)]
        public bool IsRestorePositionVisible => IsSerialPortVisible || IsLocalWheelEnabled;

        private void NotifyWheelModeChanged()
        {
            OnPropertyChanged(nameof(ControlMode));
            OnPropertyChanged(nameof(IsSerialPortVisible));
            OnPropertyChanged(nameof(IsLocalWheelEnabled));
            OnPropertyChanged(nameof(IsRestorePositionVisible));
        }

        [PropertyVisibility(nameof(ShowLegacyFields))]
        public bool IsCOM
        {
            get => _IsCOM;
            set
            {
                if (_IsCOM == value)
                {
                    return;
                }

                _IsCOM = value;
                if (value && _IsBingNDDevice)
                {
                    _IsBingNDDevice = false;
                    OnPropertyChanged(nameof(IsBingNDDevice));
                }

                OnPropertyChanged();
                NotifyWheelModeChanged();
            }
        }
        private bool _IsCOM;

        [JsonIgnore, Browsable(false)]
        public bool IsSerialPortVisible => IsUseCFW && IsCOM && !IsBingNDDevice;

        [PropertyEditorType(typeof(TextSerialPortPropertiesEditor)), PropertyVisibility(nameof(IsSerialPortVisible))]
        public string SzComName { get => _szComName; set { _szComName = value; OnPropertyChanged(); } }
        private string _szComName = "COM1";

        [PropertyEditorType(typeof(TextBaudRatePropertiesEditor)), PropertyVisibility(nameof(IsSerialPortVisible))]
        public int BaudRate { get => _BaudRate; set { _BaudRate = value; OnPropertyChanged(); } }
        private int _BaudRate = 9600;

        [LocalizedDisplayName("拍照后恢复原孔位"), PropertyVisibility(nameof(IsRestorePositionVisible))]
        [LocalizedDescription("本地 CV 测量通过串口或直连本地滤轮时，拍照前读取当前孔位，拍照后恢复该孔位并读回确认。")]
        public bool RestorePositionAfterCapture { get => restorePositionAfterCapture; set => SetProperty(ref restorePositionAfterCapture, value); }
        private bool restorePositionAfterCapture;

        [PropertyVisibility(nameof(ShowLegacyFields))]
        public int CFWNum
        {
            get => _CFWNum; set
            {
                if (_CFWNum == value) return;
                if (value > 3)
                {
                    _CFWNum = 3;
                    OnPropertyChanged();
                    return;
                }

                if (value < 1)
                {
                    _CFWNum = 1;
                    OnPropertyChanged();
                    return;
                }
                _CFWNum = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsCFWNum1));
                OnPropertyChanged(nameof(IsCFWNum2));
                OnPropertyChanged(nameof(IsCFWNum3));
            }
        }
        private int _CFWNum = 1;

        public bool IsCFWNum1 => CFWNum == 1;
        public bool IsCFWNum2 => CFWNum >= 2;
        public bool IsCFWNum3 => CFWNum >= 3;

        public List<ChannelCfg> ChannelCfgs { get => _ChannelCfgs; set { _ChannelCfgs = value; OnPropertyChanged(); } }

        private List<ChannelCfg> _ChannelCfgs = [];

        [PropertyVisibility(nameof(ShowLegacyFields))]
        public bool EnableResetND { get => _EnableResetND; set { _EnableResetND = value; OnPropertyChanged(); } }
        private bool _EnableResetND;

        [PropertyVisibility(nameof(ShowLegacyFields))]
        public bool IsNDPort { get => _IsNDPort; set { _IsNDPort = value; OnPropertyChanged(); } }
        private bool _IsNDPort;

        [PropertyVisibility(nameof(ShowLegacyFields))]
        public double NDMaxExpTime { get => _NDMaxExpTime; set { _NDMaxExpTime = value; OnPropertyChanged(); } }
        private double _NDMaxExpTime;
        [PropertyVisibility(nameof(ShowLegacyFields))]
        public double NDMinExpTime { get => _NDMinExpTime; set { _NDMinExpTime = value; OnPropertyChanged(); } }
        private double _NDMinExpTime;

        [PropertyVisibility(nameof(ShowLegacyFields))]
        public List<int> NDRate { get; set; } = new List<int>();

        [PropertyVisibility(nameof(ShowLegacyFields))]
        public List<string> NDCaliNameGroups { get; set; } = new List<string>();

    }
}
