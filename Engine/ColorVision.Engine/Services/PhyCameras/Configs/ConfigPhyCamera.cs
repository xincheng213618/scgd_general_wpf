using ColorVision.Common.MVVM;
using ColorVision.Engine.Properties;
using ColorVision.Engine.Services.Devices.Camera.Configs;
using ColorVision.Engine.Utilities;
using cvColorVision;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.ComponentModel;

namespace ColorVision.Engine.Services.PhyCameras.Configs
{
    /// <summary>
    /// 相机配置
    /// </summary>
    public class ConfigPhyCamera : ViewModelBase
    {

        public string CameraID { get => _CameraID; set { _CameraID = value; OnPropertyChanged(); } }
        private string _CameraID;
        public string Code { get => _Code; set { _Code = value; OnPropertyChanged(); } }
        private string _Code;

        public CameraType CameraType { get => _CameraType; set { if (_CameraType == value) return; _CameraType = value; OnPropertyChanged(); } }
        private CameraType _CameraType = CameraType.BV_Q;

        public CameraMode CameraMode { get => _CameraMode; set { if (_CameraMode == value) return; _CameraMode = value; OnPropertyChanged(); OnPropertyChanged(nameof(Channel)); } }
        private CameraMode _CameraMode = CameraMode.BV_MODE;

        public CameraModel CameraModel
        {
            get => _CameraModel;
            set
            {
                if (_CameraModel == value) return;
                _CameraModel = value;
                CameraCfg?.UpdateTemperatureControlVisibility(value);
                OnPropertyChanged();
            }
        }
        private CameraModel _CameraModel = CameraModel.QHY_USB;

        public TakeImageMode TakeImageMode { get => _TakeImageMode; set { _TakeImageMode = value; OnPropertyChanged(); } }
        private TakeImageMode _TakeImageMode = TakeImageMode.Measure_Normal;

        public ImageBpp ImageBpp { get => _ImageBpp; set { _ImageBpp = value; OnPropertyChanged(); } }
        private ImageBpp _ImageBpp = ImageBpp.bpp16;
        [ReadOnly(true)]
        public ImageChannel Channel { get => CameraChannels.Resolve(CameraMode, _Channel); set { _Channel = value; OnPropertyChanged(); } }
        private ImageChannel _Channel = ImageChannel.Three;

        public MotorConfig MotorConfig { get => _motorConfig; set => SetProperty(ref _motorConfig, value); }
        private MotorConfig _motorConfig = new();
        public PhyCameraCfg CameraCfg
        {
            get => _cameraCfg;
            set
            {
                _cameraCfg = value;
                _cameraCfg?.UpdateTemperatureControlVisibility(CameraModel);
                OnPropertyChanged();
            }
        }
        private PhyCameraCfg _cameraCfg = new();
        public CFWPORT CFW { get; set; } = new CFWPORT();
        [Browsable(false)]
        public FileSeviceConfig FileServerCfg { get => _FileServerCfg; set { _FileServerCfg = value; OnPropertyChanged(); } } 
        private FileSeviceConfig _FileServerCfg = new FileSeviceConfig();

        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public CameraParameterLimit CameraParameterLimit { get; set; } = new CameraParameterLimit();

        public FilterWheelConfig FilterWheelConfig { get; set; } = new FilterWheelConfig();

        public int Fileversion { get => _Fileversion; set { _Fileversion = value; OnPropertyChanged(); } }
        private int _Fileversion = 2;

        public bool TryGetHkRoiAlignmentWarning(out string warning)
        {
            warning = string.Empty;
            if (CameraCfg == null || !RequiresHkRoiAlignment())
            {
                return false;
            }

            var invalidFields = CameraCfg.GetRoiSizeMisalignedFields();
            if (invalidFields.Count == 0)
            {
                return false;
            }

            warning = string.Format(
                Properties.Resources.Camera_HkRoiAlignmentWarning,
                PhyCameraCfg.HkRoiAlignment,
                CameraCfg.Width,
                CameraCfg.Height,
                string.Join(", ", invalidFields));
            return true;
        }

        private bool RequiresHkRoiAlignment()
        {
            return CameraModel is CameraModel.HK_USB or CameraModel.HK_CARD or CameraModel.HK_FG_CARD;
        }

        /// <summary>
        /// Applies shared physical-camera parameters to a device configuration.
        /// The physical camera owns CameraID; logical configurations keep a compatibility mirror.
        /// </summary>
        public void ApplyTo(ConfigCamera target, bool includeCameraId = true, bool includeCameraType = true)
        {
            ArgumentNullException.ThrowIfNull(target);

            target.Channel = Channel;
            target.CFW.CopyFrom(CFW);
            // Apply persisted settings without replacing runtime position or WPF subscribers.
            var serializer = JsonSerializer.CreateDefault();
            using var motorSettings = JObject.FromObject(MotorConfig, serializer).CreateReader();
            serializer.Populate(motorSettings, target.MotorConfig);

            if (includeCameraId)
            {
                target.CameraID = CameraID;
            }

            if (includeCameraType)
            {
                target.CameraType = CameraType;
            }

            target.CameraMode = CameraMode;
            target.CameraModel = CameraModel;
            target.TakeImageMode = TakeImageMode;
            target.ImageBpp = ImageBpp;
            ApplyParameterLimitsTo(target);
        }

        internal void ApplyParameterLimitsTo(ConfigCamera target)
        {
            var exposure = CameraParameterLimit.GetEffectiveExposure();
            target.ExpTimeMax = exposure.Maximum;
            target.ExpTimeMin = exposure.Minimum;
            target.GainRange = CameraParameterLimit.GetEffectiveGain().Clone();
        }
    }

    [LocalizedDisplayName(nameof(Resources.SectionFileService))]
    public class FileSeviceConfig :ViewModelBase
    {
        internal const string DefaultFileBasePath = @"D:\CVTest";

        [LocalizedDisplayName(nameof(Resources.DataSavePath)), PropertyEditorType(typeof(TextSelectFolderPropertiesEditor))]
        public string FileBasePath { get => _FileBasePath; set { _FileBasePath = value; OnPropertyChanged(); } }
        private string _FileBasePath = DefaultFileBasePath;
        /// <summary>
        /// 端口地址
        /// </summary>
        [Browsable(false), LocalizedDisplayName(nameof(Resources.PortAddress))]
        public string Endpoint { get => _Endpoint; set { _Endpoint = value; OnPropertyChanged(); } }
        private string _Endpoint = "127.0.0.1";
        /// <summary>
        /// 端口范围
        /// </summary>
        [Browsable(false), LocalizedDisplayName(nameof(Resources.PortRange))]
        public string PortRange { get => _PortRange; set { _PortRange = value; OnPropertyChanged(); } }
        private string _PortRange = ((Func<string>)(() => { int fromPort = Math.Abs(new Random().Next()) % 99 + 6600; return string.Format("{0}-{1}", fromPort, fromPort + 5); }))();


    }
}
