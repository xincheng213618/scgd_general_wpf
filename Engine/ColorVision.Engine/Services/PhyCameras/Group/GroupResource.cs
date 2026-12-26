#pragma warning disable CA1863,CS8625
using ColorVision.Common.MVVM;
using ColorVision.Common.Utilities;
using ColorVision.Engine.Services.Types;
using ColorVision.UI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SqlSugar;
using System;
using System.Collections.Generic;
using System.Globalization;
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
        public string NDShow { get => $"ND{FormatNumber(_ND, CultureInfo.CurrentCulture)}"; set { } }


        public double ShotType { get => _ShotType; set { _ShotType = value; OnPropertyChanged(); } }
        private double _ShotType;

        /// <summary>
        /// 焦距
        /// </summary>
        public double FocalLength { get => _FocalLength; set { _FocalLength = value; OnPropertyChanged(); OnPropertyChanged(nameof(FocalLengthShow)); } }
        private double _FocalLength = 95;
        public string FocalLengthShow { get => $"{FormatNumber(_FocalLength, CultureInfo.CurrentCulture)}mm"; set { } }

        // 旧校正包可能将单精度数值扩展成 double。仅按原精度显示，保留配置中的原值。
        internal static string FormatNumber(double value, CultureInfo culture)
        {
            float single = (float)value;
            return value == single ? single.ToString(culture) : value.ToString(culture);
        }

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
        public static void LoadgroupResource(GroupResource groupResource) => PhyCameraManager.LoadGroupResource(groupResource);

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

            try { ImportCalibrationFile(typeName, srcFile, isImport: true); }
            catch (Exception ex)
            {
                MessageBox.Show(Application.Current.GetActiveWindow(), ex.Message, Properties.Resources.CalibrationFileManagement, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        /// <summary>Registers a generated or imported file and selects it in this group without replacing a camera file.</summary>
        internal CalibrationResource? ImportCalibrationFile(string slotKey, string srcFile, bool isImport = false)
        {
            ServiceAuthorization.Demand("calibration.write", SysResourceModel);
            if (!CalibrationSlotDefinitions.TryGet(slotKey, out var slot)) throw new ArgumentException(EngineLocalization.Get("未知校正类型。"), nameof(slotKey));
            if (this.GetAncestor<PhyCamera>() is not PhyCamera phyCamera) throw new InvalidOperationException(Properties.Resources.PhysicalCameraNotFound);
            if (!File.Exists(srcFile)) throw new FileNotFoundException(EngineLocalization.Get("找不到生成的校正文件。"), srcFile);
            var serviceType = slot.ServiceType;
            string? importDirectory = isImport ? CalibrationFilePaths.GetDefaultImportDirectory(phyCamera) : null;
            string desDir = importDirectory ?? CalibrationFilePaths.GetLegacyDirectory(phyCamera);

            string fileName = Path.GetFileName(srcFile);
            string desFile = Path.Combine(desDir, fileName);
            string sourcePath = Path.GetFullPath(srcFile);
            string title = Path.GetFileNameWithoutExtension(fileName);
            string md5;
            string storedPath;
            SysResourceModel? existing;
            var cameraResources = SysResourceDao.Instance.GetAllByPid(phyCamera.Id);
            if (isImport)
            {
                using var source = File.OpenRead(sourcePath);
                existing = cameraResources.FirstOrDefault(row =>
                    row.Type == (int)serviceType
                    && IsMatchingImportName(row, fileName, title)
                    && CalibrationFilePaths.TryResolve(phyCamera, row.Value, out string path)
                    && MatchesFileContents(source, path));
                if (existing != null)
                {
                    md5 = string.Empty;
                    storedPath = existing.Value!;
                    CalibrationFilePaths.TryResolve(phyCamera, storedPath, out desFile);
                }
                else
                {
                    md5 = Tool.CalculateMD5(sourcePath);
                    desFile = PublishImportedFile(phyCamera, cameraResources, serviceType, source, sourcePath, desDir, fileName);
                    storedPath = importDirectory == null ? Path.GetFileName(desFile) : desFile;
                }
            }
            else
            {
                if (File.Exists(desFile) && !string.Equals(sourcePath, Path.GetFullPath(desFile), StringComparison.OrdinalIgnoreCase))
                    desFile = Path.Combine(desDir, title + "_" + Guid.NewGuid().ToString("N")[..8] + Path.GetExtension(fileName));
                storedPath = Path.GetFileName(desFile);
                title = Path.GetFileNameWithoutExtension(storedPath);
                md5 = Tool.CalculateMD5(sourcePath);
                existing = cameraResources.FirstOrDefault(row =>
                    row.Type == (int)serviceType && row.Name == title && row.Code?.Contains(md5) == true);
                Directory.CreateDirectory(Path.GetDirectoryName(desFile)!);
                if (!string.Equals(sourcePath, Path.GetFullPath(desFile), StringComparison.OrdinalIgnoreCase))
                    File.Copy(sourcePath, desFile);
            }

            CalibrationResource calibrationResource;
            if (existing != null)
            {
                calibrationResource = CalibrationResource.EnsureInstance(existing);
            }
            else
            {
                string registeredFileName = Path.GetFileName(desFile);
                title = Path.GetFileNameWithoutExtension(registeredFileName);
                var sysResourceModel = new SysResourceModel
                {
                    Name = title,
                    Code = phyCamera.Id + md5 + title,
                    Type = (int)serviceType,
                    Pid = phyCamera.SysResourceModel.Id,
                    TenantId = phyCamera.SysResourceModel.TenantId,
                    Value = storedPath,
                    CreateDate = DateTime.Now,
                    Remark = JsonConvert.SerializeObject(new CalibrationFileConfig
                    {
                        CalibrationType = serviceType.ToCalibrationType(),
                        FileName = registeredFileName,
                        Title = title,
                        ImportedFileName = isImport && registeredFileName != fileName ? fileName : null,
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

        private static bool IsMatchingImportName(SysResourceModel row, string fileName, string title)
        {
            if (string.Equals(row.Name, title, StringComparison.OrdinalIgnoreCase))
                return true;
            if (string.IsNullOrWhiteSpace(row.Remark))
                return false;
            try
            {
                return string.Equals(JObject.Parse(row.Remark).Value<string>(nameof(CalibrationFileConfig.ImportedFileName)),
                    fileName, StringComparison.OrdinalIgnoreCase);
            }
            catch (JsonException)
            {
                return false;
            }
        }

        internal static bool MatchesFileContents(FileStream source, string path)
        {
            if (!File.Exists(path))
                return false;
            using var candidate = File.OpenRead(path);
            if (candidate.Length != source.Length)
                return false;

            source.Position = 0;
            Span<byte> sourceBuffer = stackalloc byte[8192];
            Span<byte> candidateBuffer = stackalloc byte[8192];
            while (source.Position < source.Length)
            {
                int count = (int)Math.Min(sourceBuffer.Length, source.Length - source.Position);
                source.ReadExactly(sourceBuffer[..count]);
                candidate.ReadExactly(candidateBuffer[..count]);
                if (!sourceBuffer[..count].SequenceEqual(candidateBuffer[..count]))
                    return false;
            }
            return true;
        }

        internal static string PublishImportedFile(PhyCamera camera, List<SysResourceModel> cameraResources,
            ServiceTypes serviceType, FileStream source, string sourcePath, string directory, string fileName)
        {
            var occupiedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in cameraResources.Where(row => CalibrationSlotDefinitions.IsCalibrationType(row.Type)))
            {
                if (CalibrationFilePaths.TryResolve(camera, row.Value, out string path))
                    occupiedPaths.Add(Path.GetFullPath(path));
            }
            var occupiedNames = cameraResources.Where(row => row.Type == (int)serviceType)
                .Select(row => row.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

            directory = Directory.CreateDirectory(directory).FullName;
            string title = Path.GetFileNameWithoutExtension(fileName);
            string extension = Path.GetExtension(fileName);
            string destination = Path.Combine(directory, fileName);
            bool IsOccupied(string path) => occupiedPaths.Contains(path)
                || occupiedNames.Contains(Path.GetFileNameWithoutExtension(path)) || Directory.Exists(path);
            if (!IsOccupied(destination) && string.Equals(sourcePath, destination, StringComparison.OrdinalIgnoreCase))
                return destination;

            // Publish complete files without replacing an existing path, including competing copies.
            string stagedFile = Path.Combine(directory, $".calibration-{Guid.NewGuid():N}.tmp");
            bool ownsStagedFile = false;
            try
            {
                using (var staged = new FileStream(stagedFile, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    ownsStagedFile = true;
                    source.Position = 0;
                    source.CopyTo(staged);
                }

                while (true)
                {
                    if (!IsOccupied(destination) && !File.Exists(destination))
                    {
                        try
                        {
                            File.Move(stagedFile, destination);
                            ownsStagedFile = false;
                            return destination;
                        }
                        catch (IOException) when (File.Exists(destination) || Directory.Exists(destination))
                        {
                            // The destination was claimed after the existence check.
                        }
                    }
                    destination = Path.Combine(directory, title + "_" + Guid.NewGuid().ToString("N")[..8] + extension);
                }
            }
            finally
            {
                if (ownsStagedFile)
                    File.Delete(stagedFile);
            }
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

        internal static void RefreshSavedOptics(PhyCamera camera)
        {
            Dictionary<int, SysResourceModel> saved;
            try
            {
                saved = SysResourceDao.Instance.GetAllByParam(new()
                {
                    ["pid"] = camera.Id,
                    ["type"] = (int)ServiceTypes.Group
                }, local: SysResourceDao.IsLocalId(camera.Id)).ToDictionary(row => row.Id);
            }
            catch (Exception ex)
            {
                log4net.LogManager.GetLogger(typeof(GroupResource)).Warn($"无法读取相机 {camera.Id} 的校正组，保留当前参数。", ex);
                return;
            }

            foreach (var group in camera.VisualChildren.OfType<GroupResource>())
            {
                var model = group.SysResourceModel;
                if (!saved.TryGetValue(group.Id, out var row) || row.IsDelete || !row.IsEnable
                    || row.Pid != model.Pid || row.TenantId != model.TenantId || row.Name != model.Name || row.Code != model.Code
                    || string.IsNullOrWhiteSpace(row.Value) || row.Value == model.Value)
                    continue;

                try
                {
                    // 以最近一次读取或保存的配置为准，逐项保留当前窗口尚未保存的输入。
                    var previous = string.IsNullOrWhiteSpace(model.Value) ? new ConfigGroup() : JsonConvert.DeserializeObject<ConfigGroup>(model.Value);
                    if (previous == null) continue;
                    var latest = JsonConvert.DeserializeAnonymousType(row.Value, new { ND = (double?)null, FocalLength = (double?)null });
                    if (group.Config.ND == previous.ND && latest?.ND is double nd && double.IsFinite(nd) && nd != previous.ND)
                        group.Config.ND = nd;
                    if (group.Config.FocalLength == previous.FocalLength && latest?.FocalLength is double focal && double.IsFinite(focal) && focal != previous.FocalLength)
                        group.Config.FocalLength = focal;
                    model.Value = row.Value;
                }
                catch (JsonException ex)
                {
                    log4net.LogManager.GetLogger(typeof(GroupResource)).Warn($"无法刷新校正组 {group.Id} 的 ND 和焦距。", ex);
                }
            }
        }

        public void SetCalibrationResource() => SetCalibrationResource(initializeFromFileName: true);

        internal void SetCalibrationResource(bool initializeFromFileName)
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
                if (initializeFromFileName && Uniformity != null)
                {
                    ParseFileName(Uniformity.Name);
                }
            }

            // 部分旧配置把单精度光圈直接存成了双精度。只修正与均匀场文件名吻合的转换痕迹。
            if (Uniformity != null && TryReadAperture(Uniformity.Name, out double aperture))
            {
                float legacyAperture = (float)aperture;
                if (float.IsFinite(legacyAperture) && Config.Aperture == (double)legacyAperture && Config.Aperture != aperture)
                    Config.Aperture = aperture;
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
            if (TryReadAperture(fileName, out double aperture))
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

        private static bool TryReadAperture(string fileName, out double aperture)
        {
            var match = Regex.Match(fileName, @"F(\d+(?:\.\d+)?)");
            return double.TryParse(match.Groups[1].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out aperture)
                && double.IsFinite(aperture);
        }
    }
}
