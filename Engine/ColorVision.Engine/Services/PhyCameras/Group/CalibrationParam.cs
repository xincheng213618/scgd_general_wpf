#pragma warning disable CS8603,CS0649,CS8604,CS8601
using ColorVision.Database;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Templates;
using cvColorVision;
using SqlSugar;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;


namespace ColorVision.Engine.Services.PhyCameras.Group
{
    public class CalibrationBase : ModelBase
    {

        public CalibrationBase(List<ModDetailModel> detail, string propertyName = "") : base(detail)
        {
            this.propertyName = propertyName;
        }
        private string propertyName = string.Empty;

        public string FilePath { get { if (string.IsNullOrWhiteSpace(propertyName)) return GetValue(_FilePath); else return GetValue(_FilePath, propertyName); } set { if (string.IsNullOrWhiteSpace(propertyName)) { SetProperty(ref _FilePath, value); } else { SetProperty(ref _FilePath, value, propertyName); OnPropertyChanged(); } } }
        private string _FilePath = string.Empty;

        public bool IsSelected { get { if (string.IsNullOrWhiteSpace(propertyName + "IsSelected")) return GetValue(_IsSelected); else return GetValue(_IsSelected, propertyName + "IsSelected"); } set { if (string.IsNullOrWhiteSpace(propertyName + "IsSelected")) SetProperty(ref _IsSelected, value); else SetProperty(ref _IsSelected, value, propertyName + "IsSelected"); OnPropertyChanged(); } }
        private bool _IsSelected;

        public override int Id { get { if (string.IsNullOrWhiteSpace(propertyName + "Id")) return GetValue(_Id); else return GetValue(_Id, propertyName + "Id"); } set { if (string.IsNullOrWhiteSpace(propertyName + "Id")) SetProperty(ref _Id, value); else SetProperty(ref _Id, value, propertyName + "Id"); OnPropertyChanged(); } }
        private int _Id;

        public bool IsExitFile
        {
            get => _IsExitFile;
            set
            {
                if (_IsExitFile == value)
                    return;

                _IsExitFile = value;
                OnPropertyChanged();
            }
        }
        private bool _IsExitFile;
    }



    public class CalibrationNormal
    {

        public CalibrationNormal(List<ModDetailModel> detail, string Type)
        {

            DarkNoise = new CalibrationBase(detail, nameof(DarkNoise) + Type);
            DefectPoint = new CalibrationBase(detail, nameof(DefectPoint) + Type);
            DSNU = new CalibrationBase(detail, nameof(DSNU) + Type);
            Uniformity = new CalibrationBase(detail, nameof(Uniformity) + Type);
            Distortion = new CalibrationBase(detail, nameof(Distortion) + Type);
            ColorShift = new CalibrationBase(detail, nameof(ColorShift) + Type);
            ColorDiff = new CalibrationBase(detail, nameof(ColorDiff) + Type);
            LineArity = new CalibrationBase(detail, nameof(LineArity) + Type);
            AngleShift = new CalibrationBase(detail, nameof(AngleShift) + Type);
        }
        public CalibrationBase DarkNoise { get; set; }
        public CalibrationBase DefectPoint { get; set; }
        public CalibrationBase DSNU { get; set; }
        public CalibrationBase Uniformity { get; set; }
        public CalibrationBase Distortion { get; set; }
        public CalibrationBase ColorShift { get; set; }
        public CalibrationBase ColorDiff { get; set; }
        public CalibrationBase LineArity { get; set; }
        public CalibrationBase AngleShift { get; set; }

        public Dictionary<string, object> ToDictionary()
        {
            Dictionary<string, object> keyValuePairs = new();
            if (DarkNoise.IsSelected && !DSNU.IsSelected)
                keyValuePairs.Add(nameof(DarkNoise), DarkNoise.FilePath);
            if (DefectPoint.IsSelected)
                keyValuePairs.Add(nameof(DefectPoint), DefectPoint.FilePath);
            if (DSNU.IsSelected)
                keyValuePairs.Add(nameof(DSNU), DSNU.FilePath);
            if (DarkNoise.IsSelected && DSNU.IsSelected)
                keyValuePairs.Add(nameof(DarkNoise), DarkNoise.FilePath);
            if (Uniformity.IsSelected)
                keyValuePairs.Add(nameof(Uniformity), Uniformity.FilePath);
            if (ColorShift.IsSelected)
                keyValuePairs.Add(nameof(ColorShift), ColorShift.FilePath);
            if (Distortion.IsSelected)
                keyValuePairs.Add(nameof(Distortion), Distortion.FilePath);
            if (LineArity.IsSelected)
                keyValuePairs.Add(nameof(LineArity), LineArity.FilePath);
            if (ColorDiff.IsSelected)
                keyValuePairs.Add(nameof(ColorDiff), ColorDiff.FilePath);
            if (AngleShift.IsSelected)
                keyValuePairs.Add(nameof(AngleShift), AngleShift.FilePath);
            return keyValuePairs;
        }
    }

    public class CalibrationColor
    {
        public CalibrationColor(List<ModDetailModel> detail)
        {
            Luminance = new CalibrationBase(detail, nameof(Luminance));
            LumOneColor = new CalibrationBase(detail, nameof(LumOneColor));
            LumFourColor = new CalibrationBase(detail, nameof(LumFourColor));
            LumMultiColor = new CalibrationBase(detail, nameof(LumMultiColor));

            Luminance.PropertyChanged += (s, e) =>
            {
                if (Luminance.IsSelected)
                {
                    LumOneColor.IsSelected = false;
                    LumFourColor.IsSelected = false;
                    LumMultiColor.IsSelected = false;
                }
            };
            LumOneColor.PropertyChanged += (s, e) =>
            {
                if (LumOneColor.IsSelected)
                {
                    Luminance.IsSelected = false;
                    LumFourColor.IsSelected = false;
                    LumMultiColor.IsSelected = false;
                }
            };
            LumFourColor.PropertyChanged += (s, e) =>
            {
                if (LumFourColor.IsSelected)
                {
                    Luminance.IsSelected = false;
                    LumOneColor.IsSelected = false;
                    LumMultiColor.IsSelected = false;
                }
            };
            LumMultiColor.PropertyChanged += (s, e) =>
            {
                if (LumMultiColor.IsSelected)
                {
                    Luminance.IsSelected = false;
                    LumFourColor.IsSelected = false;
                    LumOneColor.IsSelected = false;
                }
            };
        }
        public CalibrationType CalibrationType
        {
            get
            {
                if (Luminance.IsSelected)
                    return CalibrationType.Luminance;
                else if (LumOneColor.IsSelected)
                    return CalibrationType.LumOneColor;
                else if (LumFourColor.IsSelected)
                    return CalibrationType.LumFourColor;
                else if (LumMultiColor.IsSelected)
                    return CalibrationType.LumMultiColor;
                else
                    return CalibrationType.Empty_Num;
            }
        }
        public CalibrationBase Luminance { get; set; }
        public CalibrationBase LumOneColor { get; set; }

        public CalibrationBase LumFourColor { get; set; }

        public CalibrationBase LumMultiColor { get; set; }
    }

    public class TemplateCalibrationParam : ITemplate<CalibrationParam>
    {
        public TemplateCalibrationParam(PhyCamera device)
        {
            if (device.CalibrationParams.Count > 0)
            {
                CalibrationControl = new CalibrationControl(device, device.CalibrationParams[0].Value);
            }
            else
            {
                CalibrationControl = new CalibrationControl(device);
            }
            CalibrationControl.TemplateUpdated += SetSaveIndex;
            Name = $"camera,calibration,{device.Code}";
            TemplateDicId = CalibrationParam.TemplateDictionaryId;
            Title = ColorVision.Engine.Properties.Resources.CaliberationParamSet;
            Device = device;
            IsUserControl = true;
            Code = "calibration";
            TemplateParams = Device.CalibrationParams;
        }

        public CalibrationControl CalibrationControl { get; set; }
        public override UserControl GetUserControl() => CalibrationControl;

        public override void SetUserControlDataContext(int index)
        {
            if (index < 0 || index >= TemplateParams.Count) return;
            CalibrationControl.Initializedsss(TemplateParams[index].Value);
        }

        public PhyCamera Device { get; set; }

        public override void Load()
        {
            CalibrationParam.LoadResourceParams(TemplateParams, Device.SysResourceModel.Id);
        }
        public override void Create(string templateName)
        {
            CalibrationParam? param = AddParamMode(templateName, Device.SysResourceModel.Id);
            if (param != null)
            {
                var a = new TemplateModel<CalibrationParam>(templateName, param);
                TemplateParams.Add(a);
            }
            else
            {
                MessageBox.Show(Application.Current.GetActiveWindow(), ColorVision.Engine.Properties.Resources.CreateDataBase+$"{typeof(CalibrationParam)} "+ ColorVision.Engine.Properties.Resources.TemplateFailed, ColorVision.Engine.Properties.Resources.CalibrationTemplate);
            }
        }
    }



    public class CalibrationParam : ParamModBase
    {
        internal const int TemplateDictionaryId = 2;

        public static void LoadResourceParams<T>(ObservableCollection<TemplateModel<T>> ResourceParams, int resourceId) where T : ParamModBase, new()
        {
            if (SysResourceDao.IsLocalId(resourceId) || WorkstationConfiguration.ConnectedEndpoint is not { } endpoint)
                return;
            var existingParams = ResourceParams.ToDictionary(rp => rp.Id, rp => rp);
            using var Db = endpoint.CreateDbClient();

            List<ModMasterModel> smus = Db.Queryable<ModMasterModel>().Where(x => x.Pid == TemplateDictionaryId).Where(x => x.ResourceId == resourceId).Where(x => x.TenantId == 0).Where(x => x.IsDelete == false).ToList();
            foreach (var dbModel in smus)
            {

                List<ModDetailModel> smuDetails = Db.Queryable<ModDetailModel>() .Where(x => x.Pid == dbModel.Id).ToList();
                foreach (var dbDetail in smuDetails)
                {
                    dbDetail.ValueA = dbDetail?.ValueA?.Replace("\\r", "\r");
                }

                var newParam = (T)Activator.CreateInstance(typeof(T), new object[] { dbModel, smuDetails });

                if (existingParams.TryGetValue(dbModel.Id, out var existingModel))
                {
                    // Update the existing model
                    existingModel.Value = newParam;
                    existingModel.Key = dbModel.Name ?? "default";
                }
                else
                {
                    // Add new model
                    ResourceParams.Add(new TemplateModel<T>(dbModel.Name ?? "default", newParam));
                }
            }
        }


        public string CalibrationMode { get { return GetValue(_CalibrationMode); } set { SetProperty(ref _CalibrationMode, value); } }
        private string _CalibrationMode;

        public CalibrationNormal Normal { get; set; }
        public CalibrationColor Color { get; set; }

        public DeviceCamera DeviceCamera { get; set; }

        public CalibrationParam()
        {
            Id = -1;
            Normal = new CalibrationNormal(new List<ModDetailModel>(), "");
            Color = new CalibrationColor(new List<ModDetailModel>());
        }

        public CalibrationParam(ModMasterModel modMaster, List<ModDetailModel> modDetails) : base(modMaster, modDetails)
        {
            Normal = new CalibrationNormal(modDetails, "");
            Color = new CalibrationColor(modDetails);
        }
    }


}
