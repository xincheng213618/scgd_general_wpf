using Newtonsoft.Json;
using ColorVision.Common.MVVM;
using ColorVision.Engine.Properties;
using ColorVision.Engine.Utilities;
using ColorVision.ImageEditor.Tif;
using cvColorVision;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Windows;

namespace ColorVision.Engine.Services.PhyCameras.Configs
{

    [LocalizedDisplayName(nameof(Resources.CameraParam))]
    public class PhyCameraCfg : ViewModelBase
    {
        public const int HkRoiAlignment = 32;

        /// <summary>
        /// 不参与计算的区域，左
        /// </summary>
        [Browsable(false)]
        [JsonProperty("ob")]
        public int Ob { get => _Ob; set { _Ob = value; OnPropertyChanged();  } }
        private int _Ob = 4;

        /// <summary>
        /// 不参与计算的区域，右
        /// </summary>
        [Browsable(false)]
        [JsonProperty("obR")]
        public int ObR { get => _ObR; set { _ObR = value; OnPropertyChanged(); } }
        private int _ObR;

        /// <summary>
        /// 不参与计算的区域，Top
        /// </summary>
        [Browsable(false)]
        [JsonProperty("obT")]
        public int ObT { get => _ObT; set { _ObT = value; OnPropertyChanged();} }
        private int _ObT;

        /// <summary>
        /// 不参与计算的区域，下
        /// </summary>
        [Browsable(false)]
        [JsonProperty("obB")]
        public int ObB { get => _ObB; set { _ObB = value; OnPropertyChanged(); } }
        private int _ObB;


        [Browsable(false), JsonIgnore]
        public bool ShowTemperatureControl { get; private set; } = true;

        [Browsable(false), JsonIgnore]
        public bool ShowTemperatureSettings => ShowTemperatureControl && TempCtlChecked;

        internal void UpdateTemperatureControlVisibility(CameraModel model)
        {
            ShowTemperatureControl = model == CameraModel.QHY_USB;
            OnPropertyChanged(nameof(ShowTemperatureControl));
            OnPropertyChanged(nameof(ShowTemperatureSettings));
        }

        /// <summary>
        /// 温控
        /// </summary>
        [JsonProperty("tempCtlChecked")]
        [LocalizedDisplayName(nameof(Resources.TemperatureCtrl)), PropertyVisibility(nameof(ShowTemperatureControl))]
        public bool TempCtlChecked { get => _TempCtlChecked; set { _TempCtlChecked = value; OnPropertyChanged(); OnPropertyChanged(nameof(ShowTemperatureSettings)); } }
        private bool _TempCtlChecked;

        /// <summary>
        /// 目标温度
        /// </summary>
        [JsonProperty("targetTemp")]
        [LocalizedDisplayName(nameof(Resources.TemperatureTarget)), PropertyVisibility(nameof(ShowTemperatureSettings))]
        public float TargetTemp { get => _TargetTemp; set { _TargetTemp = value; OnPropertyChanged(); } }
        private float _TargetTemp = 10.0f;
        /// <summary>
        /// 温度查询时间间隔
        /// </summary>
        [LocalizedDisplayName(nameof(Resources.TempQuaryInterval_S)), PropertyVisibility(nameof(ShowTemperatureSettings))]
        public int TempSpanTime { get; set; } = 60;

        /// <summary>
        /// 传输速率
        /// </summary>
        [JsonProperty("usbTraffic")]
        [Browsable(false)]
        public float UsbTraffic { get => _UsbTraffic; set { _UsbTraffic = value; OnPropertyChanged(); } }
        private float _UsbTraffic;

        /// <summary>
        /// 偏移
        /// </summary>
        [JsonProperty("offset")]
        [Browsable(false)]
        public int Offset { get => _Offset; set { _Offset = value; OnPropertyChanged(); } }
        private int _Offset;

        /// <summary>
        /// 增益
        /// </summary>
        [JsonProperty("gain")]
        [Browsable(false)]
        public int Gain { get => _Gain; set { _Gain = value; OnPropertyChanged(); } }
        private int _Gain = 10;

        [Browsable(false)]
        public double? OpticalCenterX { get => _OpticalCenterX; set { _OpticalCenterX = value; OnPropertyChanged(); } }
        private double? _OpticalCenterX;

        [Browsable(false)]
        public double? OpticalCenterY { get => _OpticalCenterY; set { _OpticalCenterY = value; OnPropertyChanged(); } }
        private double? _OpticalCenterY;

        [JsonIgnore]
        [Category("光学参数"), DisplayName("光心 (px)")]
        [Description("未翻转图像的光心坐标。缺失时读取已有畸变校正，无可用畸变时使用图像中心。")]
        [PropertyEditorType(typeof(OpticalCenterPropertiesEditor))]
        public (double? X, double? Y) OpticalCenterCoordinates
        {
            get => (OpticalCenterX, OpticalCenterY);
            set
            {
                OpticalCenterX = value.X;
                OpticalCenterY = value.Y;
            }
        }

        public ImageOpticalCenter? GetOpticalCenter()
            => OpticalCenterX is double x && OpticalCenterY is double y
                && double.IsFinite(x) && double.IsFinite(y) && x >= 0 && y >= 0
                ? new ImageOpticalCenter(x, y) : null;

        internal bool TryImportOpticalCenter(string distortionJson)
        {
            try
            {
                if (JObject.Parse(distortionJson.TrimStart('\uFEFF'))["cameraMatrix"] is not JArray { Count: 9 } matrix
                    || matrix[2].Type is not (JTokenType.Integer or JTokenType.Float)
                    || matrix[5].Type is not (JTokenType.Integer or JTokenType.Float)) return false;
                double x = matrix[2].Value<double>(), y = matrix[5].Value<double>();
                if (!double.IsFinite(x) || !double.IsFinite(y) || x < 0 || y < 0) return false;
                OpticalCenterX = x;
                OpticalCenterY = y;
                return true;
            }
            catch (JsonException) { return false; }
        }

        [JsonIgnore]
        [Browsable(true)]
        [DisplayName("ROI")]
        [PropertyEditorType(typeof(RoiPropertiesEditor))]
        public Int32Rect ROI
        {
            get => new(PointX, PointY, Width, Height);
            set
            {
                PointX = value.X;
                PointY = value.Y;
                Width = value.Width;
                Height = value.Height;
                OnPropertyChanged();
            }
        }

        [JsonIgnore]
        [Browsable(false)]
        public bool IsRoiConfigured => Width > 0 && Height > 0;

        [JsonProperty("sensorWidth")]
        [Browsable(false)]
        public int SensorWidth
        {
            get => _SensorWidth;
            set
            {
                _SensorWidth = value <= 0 ? 1 : value;
                OnPropertyChanged();
            }
        }
        private int _SensorWidth = 9568;

        [JsonProperty("sensorHeight")]
        [Browsable(false)]
        public int SensorHeight
        {
            get => _SensorHeight;
            set
            {
                _SensorHeight = value <= 0 ? 1 : value;
                OnPropertyChanged();
            }
        }
        private int _SensorHeight = 6380;

        /// <summary>
        /// FindLightArea X
        /// </summary>
        [JsonProperty("ex")]
        [Browsable(false)]
        public int PointX { get => _PointX; set { _PointX = value; OnPropertyChanged(); OnPropertyChanged(nameof(ROI)); } }
        private int _PointX;
        /// <summary>
        /// FindLightArea Y
        /// </summary>
        [JsonProperty("ey")]
        [Browsable(false)]
        public int PointY { get => _PointY; set { _PointY = value; OnPropertyChanged(); OnPropertyChanged(nameof(ROI)); } }
        private int _PointY;
        /// <summary>
        /// FindLightArea W
        /// </summary>
        [JsonProperty("ew")]
        [Browsable(false)]
        public int Width { get => _Width; set { _Width = value; OnPropertyChanged(); OnPropertyChanged(nameof(ROI)); } }
        private int _Width;
        /// <summary>
        /// FindLightArea H
        /// </summary>
        [JsonProperty("eh")]
        [Browsable(false)]
        public int Height { get => _Height; set { _Height = value; OnPropertyChanged(); OnPropertyChanged(nameof(ROI)); } }
        private int _Height;

        public List<string> GetRoiSizeMisalignedFields(int alignment = HkRoiAlignment)
        {
            List<string> fields = new();
            AddMisalignedField(fields, "Width", Width, alignment);
            AddMisalignedField(fields, "Height", Height, alignment);
            return fields;
        }

        private static void AddMisalignedField(List<string> fields, string name, int value, int alignment)
        {
            if (alignment <= 0 || value % alignment == 0)
            {
                return;
            }

            fields.Add($"{name}={value}");
        }

    }
}
