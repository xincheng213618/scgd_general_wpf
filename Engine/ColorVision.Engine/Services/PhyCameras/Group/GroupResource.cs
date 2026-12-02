#pragma warning disable CA1863,CS8625
using ColorVision.Common.MVVM;
using ColorVision.Common.Utilities;
using ColorVision.Engine.Services.Types;
using ColorVision.UI;
using Newtonsoft.Json;
using SqlSugar;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace ColorVision.Engine.Services.PhyCameras.Group
{

    public class ConfigGroup : ViewModelBase
    {
        public bool IsInit { get => _IsInit; set { _IsInit = value; OnPropertyChanged(); } }
        private bool _IsInit;

        /// <summary>
        /// 增益
        /// </summary>
        public int Gain { get => _Gain; set { _Gain = value; OnPropertyChanged(); } }
        private int _Gain;

        public int ExpTime { get => _ExpTime; set { _ExpTime = value; OnPropertyChanged(); } }
        private int _ExpTime = 10;

        /// <summary>
        /// 光圈 
        /// </summary>
        public double Aperture{ get => _Aperture; set { _Aperture = value; OnPropertyChanged(); OnPropertyChanged(nameof(ApertureShow)); } }
        private double _Aperture;

        public string ApertureShow { get => $"F{_Aperture}";  set { } } 

        /// <summary>
        ///  ND 滤镜
        /// </summary>
        public double ND { get => _ND; set { _ND = value; OnPropertyChanged(); OnPropertyChanged(nameof(NDShow)); } }
        private double _ND;
        public string NDShow { get => $"ND{_ND}"; set { } }


        public double ShotType { get => _ShotType; set { _ShotType = value; OnPropertyChanged(); } }
        private double _ShotType;

        /// <summary>
        /// 焦距
        /// </summary>
        public double FocalLength { get => _FocalLength; set { _FocalLength = value; OnPropertyChanged(); } }
        private double _FocalLength = 95;
        public string FocalLengthShow { get => $"{_FocalLength}mm"; set { } }

        /// <summary>
        /// 对焦距离 
        /// </summary>
        public double? FocusDistance { get => _FocusDistance; set { _FocusDistance = value; OnPropertyChanged(); OnPropertyChanged(nameof(FocusDistanceShow)); } }
        private double? _FocusDistance;
        public string FocusDistanceShow { get => $"{_FocusDistance}m"; set { } } 



        public double GetImgMode { get => _GetImgMode; set { _GetImgMode = value; OnPropertyChanged(); } }
        private double _GetImgMode;

        public double ImgBpp { get => _ImgBpp; set { _ImgBpp = value; OnPropertyChanged(); } }
        private double _ImgBpp;
    }

    public class GroupResource : ServiceFileBase, IEditable
    {
        public static void LoadgroupResource(GroupResource groupResource)
        {
            List<SysResourceModel> sysResourceModels = SysResourceDao.Instance.GetGroupResourceItems(groupResource.SysResourceModel.Id);
            foreach (var sysResourceModel in sysResourceModels)
            {
                if (sysResourceModel.Type == (int)ServiceTypes.Group)
                {
                    GroupResource groupResource1 = new(sysResourceModel);
                    LoadgroupResource(groupResource1);
                    groupResource.AddChild(groupResource);
                }
                else if (CalibrationSlotDefinitions.IsCalibrationType(sysResourceModel.Type))
                {
                    CalibrationResource calibrationResource = CalibrationResource.EnsureInstance(sysResourceModel);
                    groupResource.AddChild(calibrationResource);
                }
                else
                {
                    ServiceBase calibrationResource = new(sysResourceModel);
                    groupResource.AddChild(calibrationResource);
                }
            }
            groupResource.SetCalibrationResource();
        }

        public static GroupResource? AddGroupResource(PhyCamera deviceService, string Name)
        {
            ServiceAuthorization.Demand("calibration.write", deviceService.SysResourceModel);
            SysResourceModel sysResourceModel = new() { Name = Name, Type = (int)ServiceTypes.Group };
            sysResourceModel.Pid = deviceService.SysResourceModel.Id;
            sysResourceModel.TenantId = deviceService.SysResourceModel.TenantId;

            SysResourceDao.Instance.Save(sysResourceModel);

            int pkId = sysResourceModel.Id;
            if ((pkId > 0 || SysResourceDao.IsLocalId(pkId)) && SysResourceDao.Instance.GetById(pkId) is SysResourceModel model)
            {
                GroupResource groupResource = new(model);
                Application.Current.Dispatcher.Invoke(() =>
                {
                    deviceService.AddChild(groupResource);
                });
                return groupResource;
            }
            return null;
        }

        public ConfigGroup Config { get; set; }

        public override string Name { get => base.Name; set { base.Name = value; OnPropertyChanged(); } }

        public virtual bool IsEditMode { get => _IsEditMode; set { _IsEditMode = value; OnPropertyChanged(); } }
        private bool _IsEditMode;

        public RelayCommand ReNameCommand { get; set; }
        public RelayCommand UploadCalibrationItemCommand { get; set; }
        public ContextMenu ContextMenu { get; set; }
        public GroupResource(SysResourceModel sysResourceModel) : base(sysResourceModel)
        {
            SysResourceModel = sysResourceModel;
            Name = sysResourceModel.Name ?? sysResourceModel.Id.ToString();
            ReNameCommand = new RelayCommand(a => IsEditMode = true);
            UploadCalibrationItemCommand = new RelayCommand(a => UploadCalibrationItem(a), _ => ServiceAuthorization.Can("calibration.write", SysResourceModel));
            Config = ServiceObjectBaseExtensions.TryDeserializeConfig<ConfigGroup>(SysResourceModel.Value);
            ContextMenu = new ContextMenu();
            ContextMenu.Items.Add(new MenuItem() { Header = Properties.Resources.MenuRename, InputGestureText = "F2", Command = ReNameCommand });
            ContextMenu.Items.Add( new MenuItem() { Header = Properties.Resources.Delete, Command = ApplicationCommands.Delete });
            ContextMenu.CommandBindings.Add(new CommandBinding(ApplicationCommands.Delete, (s, e) => DeleteFromCommand(), (s, e) => e.CanExecute = CanDelete));
        }

        /// <summary>
        /// 针对单个校正项（如 DarkNoise / DSNU ...）的上传：
        /// 选择本地文件 → 拷贝到 PhyCamera 的 cfg 目录 → 在数据库中注册 SysResourceModel
        /// → 添加到 PhyCamera.VisualChildren（触发 CalibrationEdit 刷新 ComboBox）
        /// → 赋值到当前 GroupResource 的对应属性并保存。
        /// CommandParameter 需传入 CalibrationSlotDefinitions 中定义的槽位 Key。
        /// </summary>
        private void UploadCalibrationItem(object parameter)
        {
            if (!ServiceAuthorization.Can("calibration.write", SysResourceModel)) return;
            if (parameter is not string typeName || string.IsNullOrWhiteSpace(typeName))
            {
                MessageBox.Show(Application.Current.GetActiveWindow(), Properties.Resources.NoCalibrationTypeSpecified, Properties.Resources.CalibrationFileManagement);
                return;
            }

            if (!CalibrationSlotDefinitions.TryGet(typeName, out var slot))
            {
                MessageBox.Show(Application.Current.GetActiveWindow(), string.Format(Properties.Resources.UnknownCalibrationType, typeName), Properties.Resources.CalibrationFileManagement);
                return;
            }

            var serviceType = slot.ServiceType;

            if (this.GetAncestor<PhyCamera>() is not PhyCamera phyCamera)
            {
                MessageBox.Show(Application.Current.GetActiveWindow(), Properties.Resources.PhysicalCameraNotFound, Properties.Resources.CalibrationFileManagement);
                return;
            }

            using var openFileDialog = new System.Windows.Forms.OpenFileDialog
            {
                Title = string.Format(Properties.Resources.SelectCalibrationFileDialog, typeName),
                RestoreDirectory = true,
                Multiselect = false,
                Filter = Properties.Resources.SelectCalibrationFileFilter,
            };
            if (openFileDialog.ShowDialog() != System.Windows.Forms.DialogResult.OK)
                return;

            string srcFile = openFileDialog.FileName;
            if (!File.Exists(srcFile))
                return;

            try { ImportCalibrationFile(typeName, srcFile, overwrite: true); }
            catch (Exception ex)
            {
                MessageBox.Show(Application.Current.GetActiveWindow(), ex.Message, Properties.Resources.CalibrationFileManagement, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        /// <summary>Registers a generated or imported file and selects it in this group. Generated files never replace an existing camera file.</summary>
        internal CalibrationResource? ImportCalibrationFile(string slotKey, string srcFile, bool overwrite = false)
        {
            ServiceAuthorization.Demand("calibration.write", SysResourceModel);
            if (!CalibrationSlotDefinitions.TryGet(slotKey, out var slot)) throw new ArgumentException(EngineLocalization.Get("未知校正类型。"), nameof(slotKey));
            if (this.GetAncestor<PhyCamera>() is not PhyCamera phyCamera) throw new InvalidOperationException(Properties.Resources.PhysicalCameraNotFound);
            if (!File.Exists(srcFile)) throw new FileNotFoundException(EngineLocalization.Get("找不到生成的校正文件。"), srcFile);
            var serviceType = slot.ServiceType;
            string desDir = Path.Combine(phyCamera.Config.FileServerCfg.FileBasePath, phyCamera.Code, "cfg");
            Directory.CreateDirectory(desDir);

            string fileName = Path.GetFileName(srcFile);
            string desFile = Path.Combine(desDir, fileName);
            if (!string.Equals(Path.GetFullPath(srcFile), Path.GetFullPath(desFile), StringComparison.OrdinalIgnoreCase))
            {
                if (!overwrite && File.Exists(desFile))
                {
                    fileName = Path.GetFileNameWithoutExtension(fileName) + "_" + Guid.NewGuid().ToString("N")[..8] + Path.GetExtension(fileName);
                    desFile = Path.Combine(desDir, fileName);
                }
                File.Copy(srcFile, desFile, overwrite);
            }

            string title = Path.GetFileNameWithoutExtension(fileName);
            string md5 = Tool.CalculateMD5(desFile);

            // 同名 + 同 MD5 的资源已存在则复用
            SysResourceModel? existing = SysResourceDao.Instance.GetAllByPid(phyCamera.Id)
                .Where(a => a.Pid == phyCamera.SysResourceModel.Id
                            && a.Type == (int)serviceType
                            && a.Name == title
                            && a.Code != null
                            && a.Code.Contains(md5))
                .FirstOrDefault();

            CalibrationResource calibrationResource;
            if (existing != null)
            {
                calibrationResource = CalibrationResource.EnsureInstance(existing);
            }
            else
            {
                var sysResourceModel = new SysResourceModel
                {
                    Name = title,
                    Code = phyCamera.Id + md5 + title,
                    Type = (int)serviceType,
                    Pid = phyCamera.SysResourceModel.Id,
                    TenantId = phyCamera.SysResourceModel.TenantId,
                    Value = fileName,
                    CreateDate = DateTime.Now,
                    Remark = JsonConvert.SerializeObject(new CalibrationFileConfig
                    {
                        CalibrationType = serviceType.ToCalibrationType(),
                        FileName = fileName,
                        Title = title,
                    }),
                };

                int ret = SysResourceDao.Instance.Save(sysResourceModel);
                if (ret < 0 || sysResourceModel.Id == -1 || sysResourceModel.Id == 0)
                {
                    MessageBox.Show(Application.Current.GetActiveWindow(), Properties.Resources.SaveResourceRecordFailed, Properties.Resources.CalibrationFileManagement);
                    return null;
                }

                var saved = SysResourceDao.Instance.GetById(sysResourceModel.Id) ?? sysResourceModel;
                calibrationResource = CalibrationResource.EnsureInstance(saved);
            }

            // 添加到 PhyCamera 顶层（若尚未添加），CalibrationEdit 会通过 CollectionChanged 刷新 ComboBox
            if (calibrationResource.Parent != phyCamera)
            {
                Application.Current.Dispatcher.Invoke(() => phyCamera.AddChild(calibrationResource));
            }

            // 赋值到当前组的对应槽位
            slot.GroupSetter(this, calibrationResource);
            Save();
            if (serviceType == ServiceTypes.Distortion) phyCamera.RefreshOpticalCenter([desFile]);
            return calibrationResource;
        }

        public override void Delete()
        {
            DemandDeleteAccess();
            SysResourceDao.Instance.DeleteById(Id);
            this.Parent?.RemoveChild(this);
        }

        public override void Save()
        {
            ServiceAuthorization.Demand("calibration.write", SysResourceModel);
            SysResourceModel.Name = Name;
            SysResourceModel.Value = JsonConvert.SerializeObject(Config);
            SysResourceDao.Instance.Save(SysResourceModel);



            VisualChildren.Clear();
            foreach (var slot in CalibrationSlotDefinitions.AllSlots)
            {
                var calibrationResource = slot.GroupGetter(this);
                if (calibrationResource != null)
                {
                    VisualChildren.Add(calibrationResource);
                }
            }

            SysResourceDao.Instance.ReplaceGroupResources(Id, VisualChildren.OfType<CalibrationResource>().Select(item => item.Id));
            base.Save();
        }
        public void SetCalibrationResource()
        {
            foreach (var slot in CalibrationSlotDefinitions.AllSlots)
            {
                slot.GroupSetter(this, null);
            }

            foreach (var item in VisualChildren.OfType<CalibrationResource>())
            {
                if (CalibrationSlotDefinitions.TryGet((ServiceTypes)item.SysResourceModel.Type, out var slot))
                {
                    slot.GroupSetter(this, item);
                }
            }

            if (!Config.IsInit)
            {
                Config.IsInit = true;
                if (Uniformity != null)
                {
                    ParseFileName(Uniformity.Name);
                }
            }
        }


        public CalibrationResource DarkNoise { get => _DarkNoise; set { _DarkNoise = value; OnPropertyChanged(); } }
        private CalibrationResource _DarkNoise;
        public CalibrationResource DefectPoint { get => _DefectPoint; set { _DefectPoint = value; OnPropertyChanged(); } }
        private CalibrationResource _DefectPoint;
        public CalibrationResource DSNU { get => _DSNU; set { _DSNU = value; OnPropertyChanged(); } }
        private CalibrationResource _DSNU;
        public CalibrationResource Uniformity { get => _Uniformity; set { _Uniformity = value; OnPropertyChanged();  } }
        private CalibrationResource _Uniformity;
        public CalibrationResource Distortion { get => _Distortion; set { _Distortion = value; OnPropertyChanged(); } }
        private CalibrationResource _Distortion;
        public CalibrationResource ColorShift { get => _ColorShift; set { _ColorShift = value; OnPropertyChanged(); } }
        private CalibrationResource _ColorShift;
        public CalibrationResource LineArity { get => _LineArity; set { _LineArity = value; OnPropertyChanged(); } }
        private CalibrationResource _LineArity;
        public CalibrationResource ColorDiff { get => _ColorDiff; set { _ColorDiff = value; OnPropertyChanged(); } }
        private CalibrationResource _ColorDiff;
        /// <summary>
        /// 色差校正（AngleShift）：ColorDiff 的变种，使用 ServiceTypes.AngleShift = 43。
        /// </summary>
        public CalibrationResource AngleShift { get => _AngleShift; set { _AngleShift = value; OnPropertyChanged(); } }
        private CalibrationResource _AngleShift;

        public CalibrationResource Luminance { get => _Luminance; set { _Luminance = value; OnPropertyChanged(); } }
        private CalibrationResource _Luminance;
        public CalibrationResource LumOneColor { get => _LumOneColor; set { _LumOneColor = value; OnPropertyChanged(); } }
        private CalibrationResource _LumOneColor;
        public CalibrationResource LumFourColor { get => _LumFourColor; set { _LumFourColor = value; OnPropertyChanged(); } }
        private CalibrationResource _LumFourColor;
        public CalibrationResource LumMultiColor { get => _LumMultiColor; set {    _LumMultiColor = value;  OnPropertyChanged(); } }
        private CalibrationResource _LumMultiColor;

        

        public void ParseFileName(string fileName)
        {
            // 提取焦距并转换为 double
            var focalLengthMatch = Regex.Match(fileName, @"(\d+)mm");
            if (focalLengthMatch.Success && double.TryParse(focalLengthMatch.Groups[1].Value, out double focalLength))
            {
                Config.FocalLength = focalLength;
            }
            // 提取 ND 滤镜（如果有），并转换为 int
            var ndFilterMatch = Regex.Match(fileName, @"ND(\d+)");
            if (ndFilterMatch.Success && int.TryParse(ndFilterMatch.Groups[1].Value, out int ndFilter))
            {
                Config.ND = ndFilter;
            }
            // 提取光圈并转换为 double
            var apertureMatch = Regex.Match(fileName, @"F(\d+\.?\d*)");
            if (apertureMatch.Success && double.TryParse(apertureMatch.Groups[1].Value, out double aperture))
            {
                Config.Aperture = aperture;
            }
            // 提取对焦距离并转换为 double
            var focusDistanceMatch = Regex.Match(fileName, @"F\d+\.?\d*_?(\d+\.?\d*)m");
            if (focusDistanceMatch.Success && double.TryParse(focusDistanceMatch.Groups[1].Value, out double focusDistance))
            {
                Config.FocusDistance = focusDistance;
            }
            // 提取增益并转换为 double
            var gainMatch = Regex.Match(fileName, @"(\d+\.?\d*)gain");
            if (gainMatch.Success && int.TryParse(gainMatch.Groups[1].Value, out int gain))
            {
                Config.Gain = gain;
            }
        }
    }
}
