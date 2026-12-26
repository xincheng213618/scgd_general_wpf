#pragma warning disable CA1863,CS0168,CS8602,CS8604,CS8629
using ColorVision.Common.MVVM;
using ColorVision.Common.Utilities;
using ColorVision.Database;
using ColorVision.Engine.Services.Devices.Calibration;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.PhyCameras.Configs;
using ColorVision.Engine.Services.PhyCameras.Group;
using ColorVision.Engine.Services.PhyCameras.Licenses;
using ColorVision.Engine.Services.Types;
using ColorVision.Engine.Services.RC;
using ColorVision.Engine.Templates;
using ColorVision.ImageEditor.Tif;
using ColorVision.Themes.Controls;
using ColorVision.Themes.Controls.Uploads;
using ColorVision.UI;
using ColorVision.UI.Authorizations;
using ColorVision.UI.Extension;
using cvColorVision;
using log4net;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SqlSugar;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ColorVision.Engine.Services.PhyCameras
{

    public enum LicenseState
    {
        Unlicensed,
        Licensed,
        Expired,
        Invalid
    }

    public enum PhysicalCameraStatus
    {
        Unknown,
        Offline,
        Online,
        Opened
    }

    public class PhyCamera : ServiceBase,ITreeViewItem, IUploadMsg
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(PhyCamera));
        private readonly CalibrationUploadRunner _calibrationUploadRunner = new();
        private static readonly int[] CalibrationResetResourceTypes = CalibrationSlotDefinitions.ByServiceType.Keys
            .Select(type => (int)type).Append((int)ServiceTypes.Group).ToArray();

        public ConfigPhyCamera Config { get; set; }

        private bool _opticalCenterResolved;
        private ImageOpticalCenter? _opticalCenter;
        public ImageOpticalCenter? OpticalCenter
        {
            get
            {
                if (!_opticalCenterResolved) RefreshOpticalCenter();
                return _opticalCenter;
            }
        }

        [CommandDisplay("UploadCalibrationFiles", Order =100)]
        public RelayCommand UploadCalibrationCommand { get; set; }
        [CommandDisplay("CalibrationEditCommand", Order =102)]
        public RelayCommand CalibrationEditCommand { get; set; }
        [CommandDisplay("CaliTemplateSet",Order =101)]
        public RelayCommand CalibrationTemplateOpenCommand { get; set; }
        [CommandDisplay("CloneCalibrationTemplates", Order = 102)]
        public RelayCommand CloneCalibrationTemplatesCommand { get; set; }
        public RelayCommand UploadLicenseCommand { get; set; }
        [CommandDisplay("DownLicOnline")]
        public RelayCommand UploadLicenseNetCommand { get; set; }

        public RelayCommand RefreshLicenseCommand { get; set; }
        [CommandDisplay("CopyLicense")]
        public RelayCommand CopyLicenseCommand { get; set; }
        [CommandDisplay("ExportLicense")]
        public RelayCommand ExportLicenseCommand { get; set; }

        [CommandDisplay("ResetCameraCalibration", CommandType = CommandType.Highlighted, Order = 9999)]
        public RelayCommand ResetCommand { get; set; }
        [CommandDisplay("ModifyConfiguration", Order = -99)]
        public RelayCommand EditCommand { get; set; }

        [CommandDisplay("EditFilterWheelConfig", Order = 103)]
        public RelayCommand FilterWheelEditCommand { get; set; }

        public ContextMenu ContextMenu { get; set; }

        public bool IsExpanded { get; set; }
        public bool IsSelected { get; set; }

        public ObservableCollection<TemplateModel<CalibrationParam>> CalibrationParams { get; set; } = new ObservableCollection<TemplateModel<CalibrationParam>>();

        public string Code => SysResourceModel.Code ?? string.Empty;

        internal string? LicenseCameraCode => (string.IsNullOrWhiteSpace(Code) ? CameraLicenseModel?.MacAddress : Code)?.Trim();

        private PhysicalCameraStatus _connectionStatus;
        public PhysicalCameraStatus ConnectionStatus
        {
            get => _connectionStatus;
            internal set
            {
                if (_connectionStatus != value) SetProperty(ref _connectionStatus, value);
            }
        }
        internal bool IsOnline => PhysicalPresence == PhysicalCameraStatus.Online;

        private PhysicalCameraStatus physicalPresence;
        public PhysicalCameraStatus PhysicalPresence
        {
            get => physicalPresence;
            internal set
            {
                if (physicalPresence != value) SetProperty(ref physicalPresence, value);
            }
        }

        public string? DetectedTransport { get; private set; }
        public string? DetectedCameraId { get; private set; }
        public int? DetectedUsbVersion { get; private set; }

        internal void SetDetectedCamera(cvCameraCSLib.CameraDiscoveryItem? observation)
        {
            var previous = (DetectedCameraId, DetectedTransport, DetectedUsbVersion);
            DetectedCameraId = observation?.CameraId;
            DetectedTransport = observation?.TransportDisplay;
            DetectedUsbVersion = observation?.Transport == "USB" ? observation.UsbVersion : null;
            if (previous.DetectedCameraId != DetectedCameraId) OnPropertyChanged(nameof(DetectedCameraId));
            if (previous.DetectedTransport != DetectedTransport) OnPropertyChanged(nameof(DetectedTransport));
            if (previous.DetectedUsbVersion != DetectedUsbVersion) OnPropertyChanged(nameof(DetectedUsbVersion));
        }

        public bool CanShowInManager => AccessControl.Evaluate("physical-camera.manage", PermissionMode.Administrator, Code).Allowed;

        public void ShowInManager()
        {
            if (!CanShowInManager) return;
            new PhyCameraManagerWindow(Code) { Owner = WindowHelpers.GetActiveWindow() }.ShowDialog();
        }

        internal bool CanConfigure => ServiceAuthorization.Can("physical-camera.configure", SysResourceModel);
        internal void DemandConfigurationAccess() => ServiceAuthorization.Demand("physical-camera.configure", SysResourceModel);


        public PhyCamera(SysResourceModel sysResourceModel):base(sysResourceModel)
        {            
            Config = ServiceObjectBaseExtensions.TryDeserializeConfig<ConfigPhyCamera>(SysResourceModel.Value);
            Config.CameraID = PhysicalCameraIdentity.ReadCameraId(SysResourceModel, Config.CameraID);
            DeleteCommand = new RelayCommand(a => DeleteFromCommand(), a => CanDelete);
            EditCommand = new RelayCommand(_ => EditConfiguration(PhysicalCameraModelSelection.FindDiscoveredModel(Code)), _ => CanConfigure);

            UploadCalibrationCommand = new RelayCommand(a => UploadCalibration(a), a => !_calibrationUploadRunner.IsRunning);
            _calibrationUploadRunner.RunningStateChanged += (_, _) => RaiseUploadCalibrationCommandCanExecuteChanged();

            CalibrationParam.LoadResourceParams(CalibrationParams, SysResourceModel.Id);

            ResetCommand = new RelayCommand(_ => Reset(), _ => !_calibrationUploadRunner.IsRunning && ServiceAuthorization.Can("calibration.write", SysResourceModel));

            CalibrationEditCommand = new RelayCommand(a =>
            {
                CalibrationEdit CalibrationEdit = new CalibrationEdit(this);
                CalibrationEdit.Show();
            });

            UploadLicenseCommand = new RelayCommand(a => UploadLicense());
            RefreshLicenseCommand = new RelayCommand(a => RefreshLicense());
            CopyLicenseCommand = new RelayCommand(a => CopyLicense(), a => CameraLicenseModel != null && !string.IsNullOrEmpty(CameraLicenseModel.LicenseValue));
            ExportLicenseCommand = new RelayCommand(a => ExportLicense(), a => CameraLicenseModel != null && !string.IsNullOrEmpty(CameraLicenseModel.LicenseValue));
            RefreshLicense();

            Name = Code ?? string.Empty;

            CalibrationTemplateOpenCommand = new RelayCommand(CalibrationTemplateOpen);
            CloneCalibrationTemplatesCommand = new RelayCommand(a =>
            {
                CalibrationTemplateCloneWindow window = new(this)
                {
                    Owner = Application.Current.GetActiveWindow(),
                    WindowStartupLocation = WindowStartupLocation.CenterOwner
                };
                window.ShowDialog();
            });

            UploadLicenseNetCommand = new RelayCommand(a => _ = UploadLicenseNet());

            FilterWheelEditCommand = new RelayCommand(a =>
            {
                if (!CanConfigure) return;
                var draft = new FilterWheelConfig { HoleMapping = new ObservableCollection<HoleMap>(Config.FilterWheelConfig.HoleMapping.Select(item => item.Clone())) };
                EditFilterWheelConfig window = new EditFilterWheelConfig(draft);
                window.Owner = Application.Current.GetActiveWindow();
                window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
                if (window.ShowDialog() == true)
                {
                    if (!CanConfigure) return;
                    DemandConfigurationAccess();
                    Config.FilterWheelConfig.HoleMapping = draft.HoleMapping;
                    SaveConfig();
                }
            }, a => CanConfigure);

            ContentInit();
        }

        public async Task UploadLicenseNet()
        {
            // 设置请求的URL和数据
            string url = "https://color-vision.picp.net/license/api/v1/license/onlyDownloadLicense";
            var postData = new { macSn = Code };
            string DirLicense = $"{Environments.DirAppData}\\Licenses";
            if (!Directory.Exists(DirLicense))
                Directory.CreateDirectory(DirLicense);

            string fileName = $"{DirLicense}\\{Code}-license.zip";

            using (HttpClient client = new HttpClient())
            {
                try
                {
                    // 发送POST请求
                    HttpResponseMessage response = await client.PostAsJsonAsync(url, postData);
                    // 检查响应状态码
                    response.EnsureSuccessStatusCode();

                    // 确保返回的是一个文件而不是JSON
                    if (response.Content.Headers.ContentType?.MediaType == "application/json")
                    {
                        string errorContent = await response.Content.ReadAsStringAsync();
                    }
                    // 获取文件名
                    fileName = "license.zip"; // 默认文件名
                    if (response.Content.Headers.ContentDisposition != null)
                    {
                        fileName = response.Content.Headers.ContentDisposition.FileName?.Trim('"');
                    }
                    fileName = $"{DirLicense}\\{fileName}";
                    using (FileStream fs = new FileStream(fileName, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        await response.Content.CopyToAsync(fs);
                    }
                    await InvokeOnApplicationDispatcherAsync(() => SetLicense(fileName));
                }
                catch (Exception ex)
                {
                    log.Error(ex);
                }
            }

        }

        internal static async Task<T> InvokeOnApplicationDispatcherAsync<T>(Func<T> action)
        {
            ArgumentNullException.ThrowIfNull(action);
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.CheckAccess())
                return action();

            return await dispatcher.InvokeAsync(action);
        }

        private void CalibrationTemplateOpen(object sender)
        {
            var ITemplate = new TemplateCalibrationParam(this);
            new TemplateEditorWindow(ITemplate) { Owner = Application.Current.GetActiveWindow() }.ShowDialog();
        }

        public async void Reset()
        {
            if (_calibrationUploadRunner.IsRunning || !ServiceAuthorization.Can("calibration.write", SysResourceModel)) return;
            int cameraId = Id;
            bool isLocal = SysResourceDao.IsLocalId(cameraId);
            var endpoint = isLocal ? null : WorkstationConfiguration.ConnectedEndpoint;
            var owner = Application.Current.GetActiveWindow();
            string title = EngineLocalization.Get("ResetCameraCalibration");
            if (MessageBox.Show(owner, Properties.Resources.PhyCameraResetHint, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes
                || !ServiceAuthorization.Can("calibration.write", SysResourceModel)) return;

            try
            {
                bool started = await _calibrationUploadRunner.TryRunAsync(async () =>
                {
                    if (isLocal)
                    {
                        foreach (var resource in SysResourceDao.Instance.GetAllByPid(cameraId).Where(row => CalibrationResetResourceTypes.Contains(row.Type)))
                        {
                            SysResourceDao.Instance.DeleteById(resource.Id);
                            foreach (var child in VisualChildren.OfType<ServiceBase>().Where(child => child.Id == resource.Id).ToArray())
                                RemoveChild(child);
                        }
                    }
                    else
                    {
                        await Task.Run(() =>
                        {
                            if (endpoint?.IsCurrent != true)
                                throw new InvalidOperationException(EngineLocalization.Get("原设备或配置库已失效，请关闭窗口后重新选择设备。"));
                            using var db = endpoint.CreateDbClient();
                            ResetDatabaseCalibration(db, cameraId, () => endpoint.IsCurrent);
                        });
                    }
                    foreach (var child in VisualChildren.OfType<ServiceBase>().Where(child => CalibrationResetResourceTypes.Contains(child.SysResourceModel.Type)).ToArray())
                        RemoveChild(child);
                    CalibrationParams.Clear();
                });
                if (!started) ShowCalibrationUploadBusy();
            }
            catch (Exception ex)
            {
                log.Error("Failed to reset the physical camera calibration.", ex);
                MessageBox.Show(owner, ex.Message, title, MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        internal static void ResetDatabaseCalibration(SqlSugarClient db, int cameraId, Func<bool> isCurrent)
        {
            int[] resourceTypes = CalibrationResetResourceTypes;
            db.Ado.BeginTran();
            try
            {
                var templateIds = db.Queryable<ModMasterModel>()
                    .Where(row => row.ResourceId == cameraId && row.Pid == CalibrationParam.TemplateDictionaryId && row.TenantId == 0)
                    .Select(row => row.Id).ToList();
                if (templateIds.Count > 0)
                {
                    db.Deleteable<ModDetailModel>().Where(row => templateIds.Contains(row.Pid)).ExecuteCommand();
                    db.Deleteable<ModMasterModel>().Where(row => templateIds.Contains(row.Id)).ExecuteCommand();
                }
                db.Deleteable<SysResourceModel>().Where(row => row.Pid == cameraId && resourceTypes.Contains(row.Type)).ExecuteCommand();
                if (!isCurrent())
                    throw new InvalidOperationException(EngineLocalization.Get("原设备或配置库已失效，请关闭窗口后重新选择设备。"));
                db.Ado.CommitTran();
            }
            catch
            {
                db.Ado.RollbackTran();
                throw;
            }
        }

        public override void Delete()
        {
            DemandDeleteAccess();
            if (MessageBox1.Show(Application.Current.GetActiveWindow(), Properties.Resources.ConfirmDelete, Properties.Resources.Delete, MessageBoxButton.OKCancel) == MessageBoxResult.Cancel) return;
            DemandDeleteAccess();
            var endpoint = SysResourceDao.IsLocalId(Id) ? null : WorkstationConfiguration.ConnectedEndpoint;
            if (!SysResourceDao.IsLocalId(Id) && endpoint == null)
            {
                MessageBox.Show(Application.Current.GetActiveWindow(), EngineLocalization.Get("原资源或配置库已变更，请重新选择后再删除。"), Properties.Resources.Delete);
                return;
            }
            CalibrationParams.Clear();
            this.VisualChildren.Clear();

            if (SysResourceDao.IsLocalId(Id))
            {
                foreach (var child in SysResourceDao.Instance.GetAllByPid(Id)) SysResourceDao.Instance.DeleteById(child.Id);
                SysResourceModel.Value = null;
                SysResourceDao.Instance.Save(SysResourceModel);
                PhyCameraManager.GetInstance().PhyCameras.Remove(this);
                return;
            }
            using var Db = endpoint!.CreateDbClient();
            Db.Deleteable<SysResourceModel>().Where(x => x.Pid == SysResourceModel.Id).ExecuteCommand();

            var ModMasterModels = Db.Queryable<ModMasterModel>().Where(x => x.ResourceId == Id).ToList();
            foreach (var item in ModMasterModels)
            {
                Db.Deleteable<ModDetailModel>().Where(x => x.Pid == item.Id).ExecuteCommand();
            }
            Db.Deleteable<ModMasterModel>().Where(x => x.ResourceId == Id).ExecuteCommand();

            SysResourceModel.Value = null;
            SysResourceDao.Instance.Save(SysResourceModel);
            PhyCameraManager.GetInstance().PhyCameras.Remove(this);
        }

        public DeviceCamera? DeviceCamera { get; set; }

        public void ReleaseDeviceCamera()
        {
            DeviceCamera = null;
            if (CameraLicenseModel != null)
            {
                CameraLicenseModel.DevCameraId = null;
                PhyLicenseDao.Instance.Save(CameraLicenseModel, SysResourceDao.IsLocalId(Id));
                RefreshLicense();
            }
        }

        public void SetDeviceCamera(DeviceCamera deviceCamera)
            => SetDeviceCamera(deviceCamera, deviceCamera.CaptureConfigurationTarget());

        internal bool SetDeviceCamera(DeviceCamera deviceCamera, DeviceConfigurationTarget target)
        {
            if (!TrySavePhysicalLicense(deviceCamera, target, calibration: false, deviceCamera.SysResourceModel.Id)) return false;
            DeviceCamera = deviceCamera;
            if (target.IsCurrent(deviceCamera) && CameraLicenseModel?.DevCaliId is int calibrationId)
            {
                var companion = ServiceManager.Current?.DeviceServices.OfType<DeviceCalibration>()
                    .FirstOrDefault(device => device.SysResourceModel.Id == calibrationId
                        && string.Equals(device.Config.CameraCode, Code, StringComparison.OrdinalIgnoreCase)
                        && SharesConfigurationSource(device, target));
                if (target.IsCurrent(deviceCamera)) companion?.RestartRCService();
            }
            return true;
        }

        internal void ReleaseDeviceCamera(DeviceCamera deviceCamera, DeviceConfigurationTarget target)
        {
            if (TrySavePhysicalLicense(deviceCamera, target, calibration: false, deviceId: null)
                && ReferenceEquals(DeviceCamera, deviceCamera)) DeviceCamera = null;
        }
        public DeviceCalibration? DeviceCalibration { get; set; }

        public void SetCalibration(DeviceCalibration deviceCalibration)
            => SetCalibration(deviceCalibration, deviceCalibration.CaptureConfigurationTarget());

        internal bool SetCalibration(DeviceCalibration deviceCalibration, DeviceConfigurationTarget target)
        {
            if (!TrySavePhysicalLicense(deviceCalibration, target, calibration: true, deviceCalibration.SysResourceModel.Id)) return false;
            DeviceCalibration = deviceCalibration;
            if (target.IsCurrent(deviceCalibration) && CameraLicenseModel?.DevCameraId is int cameraId)
            {
                var companion = ServiceManager.Current?.DeviceServices.OfType<DeviceCamera>()
                    .FirstOrDefault(device => device.SysResourceModel.Id == cameraId
                        && string.Equals(device.Config.CameraCode, Code, StringComparison.OrdinalIgnoreCase)
                        && SharesConfigurationSource(device, target));
                if (target.IsCurrent(deviceCalibration)) companion?.RestartRCService();
            }
            return true;
        }

        private static bool SharesConfigurationSource(DeviceService device, DeviceConfigurationTarget target)
        {
            var companion = device.CaptureConfigurationTarget();
            return companion.IsCurrent(device) && ReferenceEquals(companion.Endpoint, target.Endpoint)
                && ReferenceEquals(companion.LocalResources?.LocalResourceStore, target.LocalResources?.LocalResourceStore);
        }

        internal ConfigPhyCamera? ReadOwnedPhysicalConfiguration(DeviceService device, DeviceConfigurationTarget target)
        {
            if (!target.IsCurrent(device)) return null;
            var physical = SysResourceModel;
            string? storedConfiguration = physical.Value;
            if (target.LocalResources is { } local && SysResourceDao.IsLocalId(physical.Id))
                return ReadCurrentSource(local.GetById(physical.Id));
            if (target.Endpoint is not { } endpoint || physical.Id <= 0) return null;

            using var db = endpoint.CreateDbClient();
            return ReadCurrentSource(db.Queryable<SysResourceModel>().First(row => row.Id == physical.Id));

            ConfigPhyCamera? ReadCurrentSource(SysResourceModel? row)
            {
                if (!MatchesPhysicalResource(row, physical) || !string.Equals(row!.Value, storedConfiguration, StringComparison.Ordinal)
                    || !ReferenceEquals(SysResourceModel, physical) || !string.Equals(physical.Value, storedConfiguration, StringComparison.Ordinal)
                    || !target.IsCurrent(device)) return null;

                var configuration = ServiceObjectBaseExtensions.TryDeserializeConfig<ConfigPhyCamera>(row.Value);
                string? liveId = Config.CameraID?.Trim();
                bool ownsLiveId = !string.IsNullOrEmpty(liveId) && string.Equals(Tool.GetMD5(liveId), row.Code, StringComparison.OrdinalIgnoreCase);
                configuration.CameraID = PhysicalCameraIdentity.ReadCameraId(row, ownsLiveId ? liveId : configuration.CameraID);
                return configuration;
            }
        }

        private static bool MatchesPhysicalResource(SysResourceModel? row, SysResourceModel expected) =>
            row is { IsDelete: false } && row.Id == expected.Id && row.Type == (int)ServiceTypes.PhyCamera && row.Type == expected.Type
                && row.TenantId == expected.TenantId && row.Pid == expected.Pid && !string.IsNullOrWhiteSpace(expected.Code)
                && string.Equals(row.Code, expected.Code, StringComparison.OrdinalIgnoreCase);

        private bool TrySavePhysicalLicense(DeviceService device, DeviceConfigurationTarget target, bool calibration, int? deviceId)
        {
            if (!target.IsCurrent(device)) return false;
            if (CameraLicenseModel == null) return true;

            try
            {
                if (TryUpdateOwnedLicenseLink(device, target, calibration, deviceId)) return true;
                if (target.IsCurrent(device))
                    log.Warn($"Device configuration was saved but the linked camera license could not be updated. Device={device.Code}, Camera={Code}.");
            }
            catch (Exception error)
            {
                log.Warn($"Device configuration was saved but updating the linked camera license failed. Device={device.Code}, Camera={Code}.", error);
            }
            return false;
        }

        private bool TryUpdateOwnedLicenseLink(DeviceService device, DeviceConfigurationTarget target, bool calibration, int? deviceId)
        {
            if (!target.IsCurrent(device)) return false;
            var physical = SysResourceModel;
            int physicalId = physical.Id;
            string? code = physical.Code;
            bool IsCurrent() => target.IsCurrent(device) && ReferenceEquals(SysResourceModel, physical)
                && physical.Id == physicalId && string.Equals(physical.Code, code, StringComparison.OrdinalIgnoreCase);

            LicenseModel? license;
            if (target.LocalResources is { } local && SysResourceDao.IsLocalId(physicalId))
            {
                if (!MatchesPhysicalResource(local.GetById(physicalId), physical) || !IsCurrent()) return false;
                var licenses = new PhyLicenseDao(local.LocalResourceStore);
                var matches = licenses.GetLocal().Where(IsCameraLicense).Take(2).ToArray();
                if (matches.Length > 1) return false;
                license = matches.FirstOrDefault();
                if (license != null && ShouldUpdate(license) && !licenses.TryUpdateLocal(license.Id, row =>
                {
                    if (!IsCurrent() || !IsCameraLicense(row) || LinkId(row) != LinkId(license)) return false;
                    SetLink(row);
                    return true;
                })) return false;
            }
            else if (target.Endpoint is { } endpoint && physicalId > 0)
            {
                using var db = endpoint.CreateDbClient();
                if (!IsCurrent() || !MatchesPhysicalResource(db.Queryable<SysResourceModel>().First(row => row.Id == physicalId), physical)) return false;
                var matches = db.Queryable<LicenseModel>().Where(row => row.LiceType == 0 && row.MacAddress == code).Take(2).ToList();
                if (matches.Count > 1) return false;
                license = matches.FirstOrDefault();
                if (license != null && !IsCameraLicense(license)) return false;
                if (license != null && ShouldUpdate(license))
                {
                    if (!IsCurrent()) return false;
                    int? previousLink = LinkId(license);
                    var update = db.Updateable<LicenseModel>().Where(row => row.Id == license.Id && row.LiceType == 0 && row.MacAddress == code);
                    int changed = calibration
                        ? update.SetColumns(row => row.DevCaliId == deviceId).Where(row => row.DevCaliId == previousLink).ExecuteCommand()
                        : update.SetColumns(row => row.DevCameraId == deviceId).Where(row => row.DevCameraId == previousLink).ExecuteCommand();
                    if (changed != 1) return false;
                }
            }
            else return false;

            if (!IsCurrent()) return false;
            if (license != null && ShouldUpdate(license)) SetLink(license);
            CameraLicenseModel = license;
            return IsCurrent();

            bool IsCameraLicense(LicenseModel row) => row.LiceType == 0 && string.Equals(row.MacAddress, code, StringComparison.OrdinalIgnoreCase);
            int? LinkId(LicenseModel row) => calibration ? row.DevCaliId : row.DevCameraId;
            bool ShouldUpdate(LicenseModel row) => LinkId(row) != deviceId && (deviceId.HasValue || LinkId(row) == device.SysResourceModel.Id);
            void SetLink(LicenseModel row)
            {
                if (calibration) row.DevCaliId = deviceId;
                else row.DevCameraId = deviceId;
            }
        }

        #region License

        public LicenseModel? CameraLicenseModel
        {
            get => _CameraLicenseModel;
            set
            {
                _CameraLicenseModel = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsLicensed));
                OnPropertyChanged(nameof(LicenseState));
                OnPropertyChanged(nameof(LicenseSolidColorBrush));
                OnPropertyChanged(nameof(LicenseExpiryText));
                OnPropertyChanged(nameof(LicenseExpiryColor));
                OnPropertyChanged(nameof(LicenseStatusText));
                OnPropertyChanged(nameof(LicenseStatusBadgeText));
                OnPropertyChanged(nameof(LicenseStatusBrush));
                OnPropertyChanged(nameof(LicenseStatusBackgroundBrush));
                OnPropertyChanged(nameof(HasLicenseAlert));
                OnPropertyChanged(nameof(LicenseAlertText));
                OnPropertyChanged(nameof(ShowLicenseListTag));
                OnPropertyChanged(nameof(LicenseListTagText));
                OnPropertyChanged(nameof(LicenseListTagBrush));
                OnPropertyChanged(nameof(DeviceModeDisplayText));
                OnPropertyChanged(nameof(LicenseSummaryMetaText));
            }
        }
        private LicenseModel? _CameraLicenseModel;

        public LicenseState LicenseState { get 
            {
                if (CameraLicenseModel == null || CameraLicenseModel.ColorVisionLicense == null) return LicenseState.Unlicensed;
                if (CameraLicenseModel.ColorVisionLicense.ExpiryDateTime >DateTime.Now) return LicenseState.Licensed;
                if (CameraLicenseModel.ColorVisionLicense.ExpiryDateTime < DateTime.Now) return LicenseState.Expired;
                return LicenseState.Invalid;
            }
        }


        public SolidColorBrush LicenseSolidColorBrush
        {
            get
            {
                switch (LicenseState)
                {
                    case LicenseState.Unlicensed:
                        return new SolidColorBrush(Colors.Red);
                    case LicenseState.Licensed:
                        var expiryDate = CameraLicenseModel.ExpiryDate.Value;
                        if (expiryDate < DateTime.Now)
                            return new SolidColorBrush(Colors.Red);

                        var daysRemaining = (expiryDate - DateTime.Now).Days;
                        if (daysRemaining <= 30)
                            return new SolidColorBrush(Colors.Orange);
                        return new SolidColorBrush(Colors.Green);
                    case LicenseState.Expired:
                        return new SolidColorBrush(Colors.Red);
                    case LicenseState.Invalid:
                        return new SolidColorBrush(Colors.Gray);
                    default:
                        return new SolidColorBrush(Colors.Gray);
                }
            }
        }


        public bool IsLicensed { get => CameraLicenseModel != null;  }

        public string DeviceModeDisplayText
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(CameraLicenseModel?.ColorVisionLicense?.DeviceMode))
                    return CameraLicenseModel.ColorVisionLicense.DeviceMode;

                return Config.CameraModel.ToString();
            }
        }

        public string CameraInfoMetaText => string.Join(" · ", new[]
        {
            Config.CameraModel.ToString(),
            Config.CameraMode.ToString(),
            Config.TakeImageMode.ToString(),
            Config.Channel.ToString(),
            Config.ImageBpp.ToString()
        }.Where(item => !string.IsNullOrWhiteSpace(item)));

        public string CameraListMetaText => $"{Config.CameraModel} · {Config.CameraMode}";

        public string LicenseSummaryMetaText
        {
            get
            {
                string dateRange = GetLicenseDateRangeDisplayText();
                return string.IsNullOrWhiteSpace(dateRange) ? string.Empty : $"· {dateRange}";
            }
        }

        private string GetLicenseDateRangeDisplayText()
        {
            DateTime? createDate = CameraLicenseModel?.CreateDate;
            DateTime? expiryDate = CameraLicenseModel?.ExpiryDate;

            if (createDate is DateTime start && expiryDate is DateTime end)
                return $"{start:yyyy-MM-dd} - {end:yyyy-MM-dd}";

            if (createDate is DateTime onlyStart)
                return $"{onlyStart:yyyy-MM-dd}";

            if (expiryDate is DateTime onlyEnd)
                return $"{onlyEnd:yyyy-MM-dd}";

            return string.Empty;
        }

        public string LicenseStatusText
        {
            get
            {
                return LicenseState switch
                {
                    LicenseState.Unlicensed => Properties.Resources.LicenseStatusUnlicensed,
                    LicenseState.Expired => Properties.Resources.LicenseStatusExpired,
                    LicenseState.Invalid => Properties.Resources.LicenseStatusInvalid,
                    LicenseState.Licensed when CameraLicenseModel?.ExpiryDate is DateTime expiryDate && (expiryDate - DateTime.Now).Days <= 30 => Properties.Resources.LicenseStatusExpiringSoon,
                    LicenseState.Licensed => Properties.Resources.LicenseStatusValid,
                    _ => Properties.Resources.LicenseStatusInvalid,
                };
            }
        }

        public string LicenseStatusBadgeText
        {
            get
            {
                return LicenseState switch
                {
                    LicenseState.Unlicensed => Properties.Resources.LicenseStatusUnlicensed,
                    LicenseState.Expired when CameraLicenseModel?.ExpiryDate is DateTime expiryDate => string.Format(Properties.Resources.LicenseBadgeExpired, $"{expiryDate:yyyy-MM-dd HH:mm:ss}"),
                    LicenseState.Invalid => Properties.Resources.LicenseBadgeInvalid,
                    LicenseState.Licensed when CameraLicenseModel?.ExpiryDate is DateTime expiryDate && (expiryDate - DateTime.Now).Days <= 30 => string.Format(Properties.Resources.LicenseBadgeExpiringSoon, $"{expiryDate:yyyy-MM-dd HH:mm:ss}"),
                    LicenseState.Licensed when CameraLicenseModel?.ExpiryDate is DateTime expiryDate => $"{Properties.Resources.LicenseBadgeValid} {expiryDate:yyyy-MM-dd HH:mm:ss}",
                    LicenseState.Licensed => Properties.Resources.LicenseBadgeValid,
                    _ => Properties.Resources.LicenseBadgeInvalid,
                };
            }
        }

        public SolidColorBrush LicenseStatusBrush
        {
            get
            {
                return LicenseState switch
                {
                    LicenseState.Unlicensed => new SolidColorBrush(Colors.Red),
                    LicenseState.Expired => new SolidColorBrush(Colors.Red),
                    LicenseState.Invalid => new SolidColorBrush(Colors.Gray),
                    LicenseState.Licensed when CameraLicenseModel?.ExpiryDate is DateTime expiryDate && (expiryDate - DateTime.Now).Days <= 30 => new SolidColorBrush(Colors.Orange),
                    LicenseState.Licensed => new SolidColorBrush(Colors.Green),
                    _ => new SolidColorBrush(Colors.Gray),
                };
            }
        }

        public SolidColorBrush LicenseStatusBackgroundBrush
        {
            get
            {
                Color color = LicenseStatusBrush.Color;
                return new SolidColorBrush(Color.FromArgb(36, color.R, color.G, color.B));
            }
        }

        public bool HasLicenseAlert => !string.IsNullOrWhiteSpace(LicenseAlertText);

        public string LicenseAlertText
        {
            get
            {
                return LicenseState switch
                {
                    LicenseState.Unlicensed => Properties.Resources.LicenseAlertNoLicense,
                    LicenseState.Expired when CameraLicenseModel?.ExpiryDate is DateTime expiryDate => string.Format(Properties.Resources.LicenseAlertExpired, $"{expiryDate:yyyy-MM-dd}"),
                    LicenseState.Invalid => Properties.Resources.LicenseAlertInvalid,
                    LicenseState.Licensed when CameraLicenseModel?.ExpiryDate is DateTime expiryDate && (expiryDate - DateTime.Now).Days <= 30 => string.Format(Properties.Resources.LicenseAlertExpiringSoon, $"{expiryDate:yyyy-MM-dd}"),
                    _ => string.Empty,
                };
            }
        }

        public bool ShowLicenseListTag => !string.IsNullOrWhiteSpace(LicenseListTagText);

        public string LicenseListTagText
        {
            get
            {
                return LicenseState switch
                {
                    LicenseState.Unlicensed => Properties.Resources.LicenseStatusUnlicensed,
                    LicenseState.Expired => Properties.Resources.LicenseListTagExpired,
                    LicenseState.Invalid => Properties.Resources.LicenseListTagInvalid,
                    LicenseState.Licensed when CameraLicenseModel?.ExpiryDate is DateTime expiryDate && (expiryDate - DateTime.Now).Days <= 30 => Properties.Resources.LicenseStatusExpiringSoon,
                    _ => string.Empty,
                };
            }
        }

        public SolidColorBrush LicenseListTagBrush => LicenseStatusBrush;

        public string LicenseExpiryText
        {
            get
            {
                if (CameraLicenseModel == null || CameraLicenseModel.ExpiryDate == null)
                    return Properties.Resources.LicenseStatusUnlicensed;

                var expiryDate = CameraLicenseModel.ExpiryDate.Value;
                if (expiryDate < DateTime.Now)
                    return string.Format(Properties.Resources.LicenseExpiryExpired, $"{expiryDate:yyyy-MM-dd}");

                var daysRemaining = (expiryDate - DateTime.Now).Days;
                if (daysRemaining <= 30)
                    return string.Format(Properties.Resources.LicenseExpiryDaysRemaining, daysRemaining, $"{expiryDate:yyyy-MM-dd}");

                return string.Format(Properties.Resources.LicenseExpiryValidUntil, $"{expiryDate:yyyy-MM-dd}");
            }
        }

        public SolidColorBrush LicenseExpiryColor
        {
            get
            {
                if (CameraLicenseModel == null || CameraLicenseModel.ExpiryDate == null)
                    return new SolidColorBrush(Colors.Red);
                
                var expiryDate = CameraLicenseModel.ExpiryDate.Value;
                if (expiryDate < DateTime.Now)
                    return new SolidColorBrush(Colors.Red);
                
                var daysRemaining = (expiryDate - DateTime.Now).Days;
                if (daysRemaining <= 30)
                    return new SolidColorBrush(Colors.Orange);
                
                return new SolidColorBrush(Colors.Green);
            }
        }

        public void RefreshLicense()
        {
            if (SysResourceModel.Code == null)
            {
                return;
            }
            CameraLicenseModel = PhyLicenseDao.Instance.GetByMAC(SysResourceModel.Code, SysResourceDao.IsLocalId(Id));
        }

        private void UploadLicense()
        {
            using var openFileDialog = new System.Windows.Forms.OpenFileDialog();
            openFileDialog.RestoreDirectory = true;
            openFileDialog.Multiselect = true; // 允许多选
            openFileDialog.Filter = "All files (*.*)|*.zip;*.lic"; // 可以设置特定的文件类型过滤器
            openFileDialog.Title = string.Format(Properties.Resources.SelectLicenseFileWithCode, SysResourceModel.Code);
            openFileDialog.FilterIndex = 1;
            
            if (openFileDialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
            {
                string[] selectedFiles = openFileDialog.FileNames;

                foreach (string file in selectedFiles)
                {
                    SetLicense(file);
                }
            }
        }

        public bool SetLicense(string filepath)
        {
            if (!File.Exists(filepath)) return false;
            if (Path.GetExtension(filepath) == ".zip")
            {
                try
                {
                    using ZipArchive archive = ZipFile.OpenRead(filepath);
                    var licFiles = archive.Entries.Where(entry => Path.GetExtension(entry.FullName).Equals(".lic", StringComparison.OrdinalIgnoreCase)).ToList();

                    foreach (var item in licFiles)
                    {
                        string Code = Path.GetFileNameWithoutExtension(item.FullName);
                        if (Code == SysResourceModel.Code)
                        {
                            CameraLicenseModel = PhyLicenseDao.Instance.GetByMAC(SysResourceModel.Code, SysResourceDao.IsLocalId(Id));
                            string? previousLicenseValue = CameraLicenseModel?.LicenseValue;
                            if (CameraLicenseModel == null)
                                CameraLicenseModel = new LicenseModel();
                            CameraLicenseModel.LiceType = 0;
                            CameraLicenseModel.MacAddress = Path.GetFileNameWithoutExtension(item.FullName);
                            using var stream = item.Open();
                            using var reader = new StreamReader(stream, Encoding.UTF8); // 假设文件编码为UTF-8
                            CameraLicenseModel.LicenseValue = reader.ReadToEnd();

                            CameraLicenseModel.CusTomerName = CameraLicenseModel.ColorVisionLicense.Licensee;
                            CameraLicenseModel.Model = CameraLicenseModel.ColorVisionLicense.DeviceMode;
                            CameraLicenseModel.ExpiryDate = CameraLicenseModel.ColorVisionLicense.ExpiryDateTime;

                            int ret = PhyLicenseDao.Instance.Save(CameraLicenseModel, SysResourceDao.IsLocalId(Id));
                            if(ret == 1)
                            {
                                RefreshLicense();
                            }

                            MessageBox.Show(WindowHelpers.GetActiveWindow(), $"{CameraLicenseModel.MacAddress} {(ret == -1 ? Properties.Resources.AddFailed : Properties.Resources.AddSuccess)}", Properties.Resources.ModifyLicense);
                            if (ShouldRestartServicesAfterLicenseUpdate(previousLicenseValue, CameraLicenseModel.LicenseValue, ret)
                                && MessageBox.Show(WindowHelpers.GetActiveWindow(), Properties.Resources.Camera_ConfirmRestartService, Properties.Resources.ModifyLicense, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                            {
                                MqttRCService.GetInstance().RestartServices();
                            }
                            if (ret == -1)
                            {
                                return false;
                            }
                            return true;
                        }
                    }
                }
                catch (Exception ex)
                {
                    MessageBox.Show(WindowHelpers.GetActiveWindow(), $"{Properties.Resources.ExtractionFailed} :{ex.Message}", Properties.Resources.ModifyLicense);
                    return false;
                }
            }
            else if (Path.GetExtension(filepath) == ".lic")
            {
                string Code = Path.GetFileNameWithoutExtension(filepath);
                if (Code == SysResourceModel.Code)
                {
                    CameraLicenseModel = PhyLicenseDao.Instance.GetByMAC(SysResourceModel.Code, SysResourceDao.IsLocalId(Id));
                    string? previousLicenseValue = CameraLicenseModel?.LicenseValue;
                    if (CameraLicenseModel == null)
                        CameraLicenseModel = new LicenseModel();
                    CameraLicenseModel.LiceType = 0;
                    CameraLicenseModel.MacAddress = Path.GetFileNameWithoutExtension(filepath);
                    CameraLicenseModel.LicenseValue = File.ReadAllText(filepath);
                    CameraLicenseModel.CusTomerName = CameraLicenseModel.ColorVisionLicense.Licensee;
                    CameraLicenseModel.Model = CameraLicenseModel.ColorVisionLicense.DeviceMode;
                    CameraLicenseModel.ExpiryDate = CameraLicenseModel.ColorVisionLicense.ExpiryDateTime;

                    int ret = PhyLicenseDao.Instance.Save(CameraLicenseModel, SysResourceDao.IsLocalId(Id));
                    if (ret == 1)
                    {
                        RefreshLicense();
                    }
                    MessageBox.Show(WindowHelpers.GetActiveWindow(), $"{CameraLicenseModel.MacAddress} {(ret == -1 ? Properties.Resources.AddFailed : Properties.Resources.UpdateSuccess)}", Properties.Resources.ModifyLicense);
                    if (ShouldRestartServicesAfterLicenseUpdate(previousLicenseValue, CameraLicenseModel.LicenseValue, ret)
                        && MessageBox.Show(WindowHelpers.GetActiveWindow(), Properties.Resources.Camera_ConfirmRestartService, Properties.Resources.ModifyLicense, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                    {
                        MqttRCService.GetInstance().RestartServices();
                    }
                    if (ret == -1)
                    {
                        return false;
                    }
                    return true;
                }
                else
                {
                    MessageBox.Show(WindowHelpers.GetActiveWindow(), Properties.Resources.LicenseNotSupportedForCamera, Properties.Resources.ModifyLicense);
                }
            }
            else
            {
                MessageBox.Show(WindowHelpers.GetActiveWindow(), Properties.Resources.UnsupportedLicenseFileExtension, Properties.Resources.ModifyLicense);
            }
            return false;
        }

        internal static bool ShouldRestartServicesAfterLicenseUpdate(string? previousLicenseValue, string? currentLicenseValue, int saveResult)
        {
            if (saveResult != 1)
                return false;

            return !string.Equals(previousLicenseValue?.Trim(), currentLicenseValue?.Trim(), StringComparison.Ordinal);
        }

        public void CopyLicense()
        {
            if (CameraLicenseModel == null || string.IsNullOrEmpty(CameraLicenseModel.LicenseValue))
            {
                MessageBox.Show(WindowHelpers.GetActiveWindow(), Properties.Resources.NoLicenseAvailable, Properties.Resources.CopyLicense);
                return;
            }

            try
            {
                Common.Clipboard.SetText(CameraLicenseModel.LicenseValue);
                MessageBox.Show(WindowHelpers.GetActiveWindow(), Properties.Resources.LicenseCopiedToClipboard, Properties.Resources.CopyLicense);
            }
            catch (Exception ex)
            {
                MessageBox.Show(WindowHelpers.GetActiveWindow(), $"{Properties.Resources.CopyLicenseFailed}: {ex.Message}", Properties.Resources.CopyLicense);
            }
        }

        public void ExportLicense()
        {
            if (CameraLicenseModel == null || string.IsNullOrEmpty(CameraLicenseModel.LicenseValue))
            {
                MessageBox.Show(WindowHelpers.GetActiveWindow(), Properties.Resources.NoLicenseAvailable, Properties.Resources.ExportLicense);
                return;
            }

            try
            {
                using var saveFileDialog = new System.Windows.Forms.SaveFileDialog
                {
                    Filter = "License files (*.lic)|*.lic|All files (*.*)|*.*",
                    Title = Properties.Resources.ExportLicenseToFile,
                    FileName = $"{Code}.lic",
                    RestoreDirectory = true
                };

                if (saveFileDialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                {
                    File.WriteAllText(saveFileDialog.FileName, CameraLicenseModel.LicenseValue, Encoding.UTF8);
                    MessageBox.Show(WindowHelpers.GetActiveWindow(), Properties.Resources.LicenseExportedSuccessfully, Properties.Resources.ExportLicense);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(WindowHelpers.GetActiveWindow(), $"{Properties.Resources.ExportLicenseFailed}: {ex.Message}", Properties.Resources.ExportLicense);
            }
        }


        #endregion



        public void UploadCalibration(object sender)
        {
            if (_calibrationUploadRunner.IsRunning)
            {
                ShowCalibrationUploadBusy();
                return;
            }

            UploadWindow uploadwindow = new UploadWindow(Properties.Resources.CalibrationFileFilter) { WindowStartupLocation = WindowStartupLocation.CenterScreen };
            uploadwindow.OnUpload += async (s, e) =>
            {
                await UploadDataAsync(null, e.UploadFilePath);
            };
            uploadwindow.ShowDialog();
        }

        public string Msg { get => _Msg; set { _Msg = value; Application.Current.Dispatcher.Invoke(() => OnPropertyChanged()); } }
        private string _Msg;

        public event EventHandler UploadClosed;
        public ObservableCollection<FileUploadInfo> UploadList { get; set; } = new ObservableCollection<FileUploadInfo>();

        internal void NotifyUploadClosed()
        {
            void RaiseUploadClosed()
            {
                try
                {
                    UploadClosed?.Invoke(this, EventArgs.Empty);
                }
                catch (Exception ex)
                {
                    log.Error("Failed to notify calibration upload completion.", ex);
                }
            }

            try
            {
                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher is null || dispatcher.CheckAccess())
                {
                    RaiseUploadClosed();
                }
                else if (!dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
                {
                    dispatcher.Invoke(RaiseUploadClosed);
                }
            }
            catch (Exception ex)
            {
                log.Error("Failed to dispatch calibration upload completion.", ex);
            }
        }

        public void UploadData(string DesPath, string UploadFilePath) => _ = UploadDataAsync(DesPath, UploadFilePath);

        public async Task UploadDataAsync(string? DesPath, string UploadFilePath)
        {
            bool started = await _calibrationUploadRunner.TryRunAsync(async () =>
            {
                try
                {
                    Application.Current.Dispatcher.Invoke(() =>
                    {
                        UploadList.Clear();
                        new UploadMsg(this)
                        {
                            WindowStartupLocation = WindowStartupLocation.CenterScreen,
                            Title = Properties.Resources.CalibrationFileManagement
                        }.Show();
                    });
                    await Task.Run(() => UploadDataCoreAsync(DesPath, UploadFilePath));
                }
                catch (Exception ex)
                {
                    log.Error(ex);
                    Msg = ex.Message;
                    Application.Current.Dispatcher.Invoke(() =>
                    {
                        MessageBox.Show(Application.Current.GetActiveWindow(), ex.Message, Properties.Resources.CalibrationFileManagement);
                    });
                    NotifyUploadClosed();
                }
            });

            if (!started)
            {
                ShowCalibrationUploadBusy();
            }
        }

        private static void ShowCalibrationUploadBusy()
        {
            Application.Current.Dispatcher.Invoke(() =>
                MessageBox.Show(Application.Current.GetActiveWindow(), Properties.Resources.AlreadySentPleaseWait, Properties.Resources.CalibrationFileManagement));
        }

        internal void RaiseUploadCalibrationCommandCanExecuteChanged()
        {
            RaiseCanExecuteChangedOnUiThread(() =>
            {
                try
                {
                    UploadCalibrationCommand.RaiseCanExecuteChanged();
                    ResetCommand.RaiseCanExecuteChanged();
                }
                catch (Exception ex)
                {
                    log.Error("Failed to update calibration upload command state.", ex);
                }
            });
        }

        internal static void RaiseCanExecuteChangedOnUiThread(Action raiseCanExecuteChanged)
        {
            ArgumentNullException.ThrowIfNull(raiseCanExecuteChanged);

            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.CheckAccess())
            {
                raiseCanExecuteChanged();
            }
            else if (!dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
            {
                dispatcher.Invoke(raiseCanExecuteChanged);
            }
        }

        internal async Task UploadDataCoreAsync(string? DesPath, string UploadFilePath)
        {
            Msg = Properties.Resources.ExtractingFilePleaseWait;
            await Task.Delay(10);
            if (!File.Exists(UploadFilePath))
                throw new FileNotFoundException(Properties.Resources.ExtractionFailedMessage, UploadFilePath);

            using CalibrationUploadWorkspace workspace = CalibrationUploadWorkspace.Create();
            string path = workspace.DirectoryPath;
            CalibrationExportArchive.ExtractToDirectory(
                UploadFilePath,
                path,
                new DelegateProgress<CalibrationExportProgress>(value =>
                {
                    Msg = string.IsNullOrWhiteSpace(value.EntryPath)
                        ? $"正在解压 {value.Percent}%…"
                        : $"正在解压 {value.Percent}%：{Path.GetFileName(value.EntryPath)}";
                }));
            Msg = Properties.Resources.ParsingCalibrationFilePleaseWait;

            ServiceAuthorization.Demand("calibration.write", SysResourceModel);
            var dao = SysResourceDao.Instance;
            if (!SysResourceDao.IsLocalId(Id) && (Id <= 0 || dao.UseLocal))
                throw new InvalidOperationException(EngineLocalization.Get("服务器相机校正导入需要连接 MySQL。"));
            bool useDefaultDestination = DesPath == null;
            string? newImportDirectory = useDefaultDestination ? CalibrationFilePaths.GetDefaultImportDirectory(this) : null;
            DesPath ??= newImportDirectory ?? CalibrationFilePaths.GetLegacyDirectory(this);
            Directory.CreateDirectory(DesPath);

            try
            {
                    string Calibrationcfg = path + "\\Calibration.cfg";

                    Dictionary<string, List<ZipCalibrationItem>> AllCalFiles = JsonConvert.DeserializeObject<Dictionary<string, List<ZipCalibrationItem>>>(ReadCalibrationPackageText(Calibrationcfg));

                    Dictionary<CalibrationPackageResourceKey, CalibrationResource> importedResources = new();
                    List<string> importedDistortionFiles = new();

                    CalibrationPackageManifest manifest = new(AllCalFiles.SelectMany(item => item.Value));
                    var uploads = manifest.Items.Select(item => (Item: item, Progress: new FileUploadInfo { FileName = item.Title })).ToList();

                    Application.Current.Dispatcher.Invoke(() =>
                    {
                        foreach (var upload in uploads)
                            UploadList.Add(upload.Progress);
                    });

                    foreach (var (item, uploadMeta) in uploads)
                    {
                        string FilePath = string.Empty;
                        if (string.IsNullOrWhiteSpace(item.FileName) || item.FileName is "." or ".."
                            || item.FileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                            || item.FileName.TrimEnd('.', ' ') != item.FileName)
                        {
                            uploadMeta.UploadStatus = UploadStatus.Failed;
                            log.Warn($"校正包包含无效文件名：{item.FileName}");
                            continue;
                        }
                        switch (item.CalibrationType)
                        {
                            case CalibrationType.DarkNoise:
                                FilePath = path + "\\Calibration\\" + "DarkNoise\\" + item.FileName;
                                break;
                            case CalibrationType.DefectWPoint:
                                FilePath = path + "\\Calibration\\" + "DefectPoint\\" + item.FileName;
                                break;
                            case CalibrationType.DefectBPoint:
                                FilePath = path + "\\Calibration\\" + "DefectPoint\\" + item.FileName;
                                break;
                            case CalibrationType.DefectPoint:
                                FilePath = path + "\\Calibration\\" + "DefectPoint\\" + item.FileName;
                                break;
                            case CalibrationType.DSNU:
                                FilePath = path + "\\Calibration\\" + "DSNU\\" + item.FileName;
                                break;
                            case CalibrationType.Uniformity:
                                FilePath = path + "\\Calibration\\" + "Uniformity\\" + item.FileName;
                                break;
                            case CalibrationType.Luminance:
                                FilePath = path + "\\Calibration\\" + "Luminance\\" + item.FileName;
                                break;
                            case CalibrationType.LumOneColor:
                                FilePath = path + "\\Calibration\\" + "LumOneColor\\" + item.FileName;
                                break;
                            case CalibrationType.LumFourColor:
                                FilePath = path + "\\Calibration\\" + "LumFourColor\\" + item.FileName;
                                break;
                            case CalibrationType.LumMultiColor:
                                FilePath = path + "\\Calibration\\" + "LumMultiColor\\" + item.FileName;
                                break;
                            case CalibrationType.LumColor:
                                break;
                            case CalibrationType.Distortion:
                                FilePath = path + "\\Calibration\\" + "Distortion\\" + item.FileName;
                                break;
                            case CalibrationType.ColorShift:
                                FilePath = path + "\\Calibration\\" + "ColorShift\\" + item.FileName;
                                break;
                            case CalibrationType.ColorDiff:
                                FilePath = path + "\\Calibration\\" + "ColorDiff\\" + item.FileName;
                                break;
                            case CalibrationType.LineArity:
                                FilePath = path + "\\Calibration\\" + "LineArity\\" + item.FileName;
                                break;
                            case CalibrationType.AngleShift:
                                FilePath = path + "\\Calibration\\" + "AngleShift\\" + item.FileName;
                                break;
                            case CalibrationType.Empty_Num:
                                break;
                            default:
                                break;
                        }

                        uploadMeta.FilePath = FilePath;
                        if (string.IsNullOrWhiteSpace(FilePath) || !File.Exists(FilePath))
                        {
                            string missingSourceMessage = string.Format(Properties.Resources.Calibration_PackageFileNotFound, item.Title, FilePath);
                            uploadMeta.FileSize = "0 B";
                            uploadMeta.UploadStatus = UploadStatus.Failed;
                            Msg = missingSourceMessage;
                            log.Warn(missingSourceMessage);
                            continue;
                        }

                        uploadMeta.FileSize = MemorySize.MemorySizeText(MemorySize.FileSize(FilePath));
                        uploadMeta.UploadStatus = UploadStatus.Uploading;
                        Msg = string.Format(Properties.Resources.UploadingCalibrationFilePleaseWait, item.Title);
                        await Task.Delay(10);

                        try
                        {
                            string FileName = Path.GetFileName(FilePath);
                            int resourceType = (int)item.CalibrationType.ToResouceType();
                            List<SysResourceModel> cameraResources = dao.GetAllByPid(Id)
                                .Where(row => !row.IsDelete && row.IsEnable).OrderBy(row => row.Id).ToList();
                            var candidates = cameraResources.Where(row => row.Type == resourceType && row.Name == item.Title).ToArray();
                            SysResourceModel? existing = manifest.FindExistingResource(item, candidates, FileName);

                            string? newFile = null;
                            SysResourceModel model;
                            string destination;
                            var config = JsonConvert.DeserializeObject<CalibrationFileConfig>(JsonConvert.SerializeObject(item))!;
                            using (var source = File.OpenRead(FilePath))
                            {
                                bool reuse = CalibrationFilePaths.TryResolve(this, existing?.Value, out destination)
                                    && GroupResource.MatchesFileContents(source, destination);
                                string? storedPath = existing?.Value;
                                if (!reuse)
                                {
                                    destination = GroupResource.PublishImportedFile(this, cameraResources, (ServiceTypes)resourceType,
                                        source, FilePath, DesPath, FileName);
                                    newFile = destination;
                                    storedPath = !useDefaultDestination || newImportDirectory != null
                                        ? destination : Path.GetFileName(destination);
                                }

                                config.FileName = Path.GetFileName(destination);
                                config.ImportedFileName = string.Equals(config.FileName, FileName, StringComparison.OrdinalIgnoreCase) ? null : FileName;
                                model = existing ?? new SysResourceModel
                                {
                                    Name = item.Title,
                                    Type = resourceType,
                                    Pid = Id,
                                    TenantId = SysResourceModel.TenantId,
                                };
                                if (string.IsNullOrWhiteSpace(model.Code))
                                    model.Code = $"{Id}_{resourceType}_{Guid.NewGuid():N}";
                                model.Value = storedPath;
                                model.Remark = JsonConvert.SerializeObject(config);
                                try
                                {
                                    if (dao.Save(model, local: SysResourceDao.IsLocalId(Id)) <= 0 || model.Id is 0 or -1)
                                        throw new IOException(Properties.Resources.SaveResourceRecordFailed);
                                }
                                catch
                                {
                                    if (newFile != null)
                                        File.Delete(newFile);
                                    throw;
                                }
                            }

                            CalibrationResource calibrationResource = Application.Current.Dispatcher.Invoke(() =>
                            {
                                var resource = CalibrationResource.EnsureInstance(model);
                                resource.SysResourceModel.Code = model.Code;
                                resource.SysResourceModel.Value = model.Value;
                                resource.SysResourceModel.Remark = model.Remark;
                                resource.Config = config;
                                if (!VisualChildren.OfType<CalibrationResource>().Any(child => child.Id == resource.Id))
                                    AddChild(resource);
                                return resource;
                            });

                            importedResources.Add(item.ResourceKey, calibrationResource);
                            if (item.CalibrationType == CalibrationType.Distortion)
                                importedDistortionFiles.Add(destination);
                            uploadMeta.UploadStatus = UploadStatus.Completed;
                        }
                        catch (Exception ex)
                        {
                            uploadMeta.UploadStatus = UploadStatus.Failed;
                            log.Error(ex);
                        }
                    }


                    string CalibrationFile = path + "\\" + "Calibration";
                    DirectoryInfo directoryInfo = new(CalibrationFile);
                    foreach (var groupFile in directoryInfo.Exists ? directoryInfo.GetFiles("*.cfg") : [])
                    {
                        string groupName = Path.GetFileNameWithoutExtension(groupFile.Name);
                        if (Application.Current.Dispatcher.Invoke(() => VisualChildren.OfType<GroupResource>().Any(group => group.Name == groupName)))
                            continue;

                        var groupProgress = new FileUploadInfo { FileName = groupName, FilePath = groupFile.FullName };
                        Application.Current.Dispatcher.Invoke(() => UploadList.Add(groupProgress));
                        try
                        {
                            JToken groupJson = JToken.Parse(ReadCalibrationPackageText(groupFile.FullName));
                            ZipCalibrationGroup group = groupJson.Type == JTokenType.Array
                                ? new ZipCalibrationGroup { List = groupJson.ToObject<List<ZipCalibrationItem>>()! }
                                : groupJson.ToObject<ZipCalibrationGroup>() ?? throw new InvalidDataException(EngineLocalization.Get("校正组清单为空。"));
                            if (group.List == null || (groupJson is JObject groupObject && groupObject.GetValue(nameof(group.List), StringComparison.OrdinalIgnoreCase)?.Type != JTokenType.Array))
                                throw new InvalidDataException(EngineLocalization.Get("校正组清单缺少资源列表。"));

                            List<CalibrationResource> resources = new();
                            foreach (var reference in group.List)
                            {
                                ZipCalibrationItem? item = manifest.ResolveGroupItem(reference);
                                if (item == null || !importedResources.TryGetValue(item.ResourceKey, out var resource))
                                    throw new InvalidDataException(EngineLocalization.Format($"校正组 {groupName} 的资源 {reference.Title} 导入失败或无法确定。"));
                                resources.Add(resource);
                            }

                            Application.Current.Dispatcher.Invoke(() =>
                            {
                                var model = new SysResourceModel
                                {
                                    Name = groupName,
                                    Type = (int)ServiceTypes.Group,
                                    Pid = Id,
                                    TenantId = SysResourceModel.TenantId,
                                };
                                var resourceGroup = new GroupResource(model);
                                if (group.Config != null)
                                    resourceGroup.Config = group.Config;
                                // Group links share the camera's resources and must keep their existing parents.
                                foreach (var resource in resources)
                                    resourceGroup.VisualChildren.Add(resource);
                                resourceGroup.SetCalibrationResource(initializeFromFileName: group.Config == null);
                                if (group.Config == null && groupJson is JObject legacy)
                                    ApplyLegacyCalibrationGroupConfig(resourceGroup.Config, legacy);
                                model.Value = JsonConvert.SerializeObject(resourceGroup.Config);
                                var selectedIds = CalibrationSlotDefinitions.AllSlots
                                    .Select(slot => slot.GroupGetter(resourceGroup))
                                    .OfType<CalibrationResource>().Select(resource => resource.Id);
                                if (dao.TryCreateImportedGroup(SysResourceModel, model, selectedIds))
                                    AddChild(resourceGroup);
                            });
                            groupProgress.UploadStatus = UploadStatus.Completed;
                        }
                        catch (Exception ex)
                        {
                            groupProgress.UploadStatus = UploadStatus.Failed;
                            log.Error($"校正组 {groupName} 导入失败。", ex);
                        }
                    }
                    bool completed = !UploadList.Any(a => a.UploadStatus == UploadStatus.Failed);
                    Msg = completed ? Properties.Resources.UploadFinished : EngineLocalization.Get("部分校正资源或组导入失败，请查看失败项后重试。");
                    if (completed)
                    {
                        Application.Current.Dispatcher.Invoke(() => RefreshOpticalCenter(
                            importedDistortionFiles.Count > 0 ? importedDistortionFiles : null));
                        await Task.Delay(500);
                        NotifyUploadClosed();
                    }
                }
                catch(Exception ex)
                {
                    log.Error(ex);
                    Msg = ex.Message;

                    Application.Current.Dispatcher.Invoke(() => 
                    {
                        MessageBox.Show(Application.Current.GetActiveWindow(), ex.Message, Properties.Resources.CalibrationFileManagement);
                    } );
                    NotifyUploadClosed();
                    return;
                }
        }

        private static void ApplyLegacyCalibrationGroupConfig(ConfigGroup config, JObject legacy)
        {
            // Historical object manifests used Aperturein for the group's aperture.
            if (legacy.GetValue("Aperturein", StringComparison.OrdinalIgnoreCase) is { } aperture)
                config.Aperture = aperture.Value<double>();
            using var reader = legacy.CreateReader();
            JsonSerializer.CreateDefault().Populate(reader, config);
        }

        private static string ReadCalibrationPackageText(string filePath)
        {
            byte[] bytes = File.ReadAllBytes(filePath);
            try
            {
                return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                return Encoding.GetEncoding("gbk").GetString(bytes);
            }
        }

        private sealed class DelegateProgress<T>(Action<T> report) : IProgress<T>
        {
            public void Report(T value) => report(value);
        }

        public UserControl GetDeviceInfo()
        {
            return new InfoPhyCamera(this);
        }

        public void ContentInit()
        {
            ContextMenu = new ContextMenu();
            ContextMenu.Items.Add(new MenuItem() { Header = Properties.Resources.Edit, Command = EditCommand });
            ContextMenu.Items.Add(new MenuItem() { Header = Properties.Resources.Delete, Command = DeleteCommand });
        }

        internal bool EditConfiguration(CameraModel? discoveredModel, Window? owner = null, bool selectMotorSettings = false)
        {
            if (!CanConfigure) return false;
            var window = new EditConfigPhyCamera(this, discoveredModel)
            {
                Owner = owner ?? Application.Current.GetActiveWindow(),
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };
            if (selectMotorSettings) window.SelectMotorSettings();
            if (window.ShowDialog() != true || !CanConfigure) return false;
            DemandConfigurationAccess();
            Save();
            return true;
        }

        public event EventHandler<ConfigPhyCamera> ConfigChanged;

        public void RefreshOpticalCenter(IEnumerable<string>? importedDistortionFiles = null)
        {
            if (importedDistortionFiles != null || Config.CameraCfg.GetOpticalCenter() == null)
            {
                var candidate = new PhyCameraCfg();
                foreach (string file in importedDistortionFiles ?? EnumerateDistortionFiles(this).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    try { candidate.TryImportOpticalCenter(ReadCalibrationPackageText(file)); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        log.Warn("无法读取畸变校正的光心参数。", error);
                    }
                }
                if (candidate.GetOpticalCenter() is { } center && center != Config.CameraCfg.GetOpticalCenter())
                {
                    Config.CameraCfg.OpticalCenterX = center.X;
                    Config.CameraCfg.OpticalCenterY = center.Y;
                    // Optical metadata refresh does not reset exposure/gain or restart the bound service.
                    PersistConfig();
                }
            }
            _opticalCenter = Config.CameraCfg.GetOpticalCenter();
            _opticalCenterResolved = true;
            OnPropertyChanged(nameof(OpticalCenter));
        }

        private static IEnumerable<string> EnumerateDistortionFiles(ServiceObjectBase parent)
        {
            foreach (ServiceObjectBase child in parent.VisualChildren)
            {
                if (child is CalibrationResource resource && resource.SysResourceModel.Type == (int)ServiceTypes.Distortion
                    && resource.TryGetFilePath(out string file)) yield return file;
                else if (child is GroupResource group)
                    foreach (string nestedFile in EnumerateDistortionFiles(group)) yield return nestedFile;
            }
        }

        public void SaveConfig()
        {
            //加这个是因为陈宏那边没有解析IsUseCFW，要清除掉ChannelCfgs,以及IsCOM的配置。具体的是因为SDK中串口和滤轮是分离的，所以在配置中需要单独处理
            if (!Config.CFW.IsUseCFW)
            {
                Config.CFW.ChannelCfgs.Clear();
                Config.CFW.IsCOM = false;
            }
            else
            {
                Config.CFW.NormalizeChannelCfgsForSave();
            }

            if (Config.CFW.IsBingNDDevice)
            {
                Config.CFW.SzComName = string.Empty;
            }
            else
            {
                Config.CFW.NDBindDeviceCode = string.Empty;
            }

            PersistConfig();
            RefreshOpticalCenter();

            OnPropertyChanged(nameof(DeviceModeDisplayText));
            OnPropertyChanged(nameof(CameraInfoMetaText));
            OnPropertyChanged(nameof(CameraListMetaText));

            ConfigChanged?.Invoke(this, Config);
        }

        private void PersistConfig()
        {
            SysResourceModel.Name = Config.CameraID;
            SysResourceModel.Value = JsonConvert.SerializeObject(Config);
            if (SysResourceDao.Instance.Save(SysResourceModel) <= 0)
                throw new InvalidOperationException($"保存物理相机 {Code} 的配置失败。");
        }
        public override void Save()
        {
            SaveConfig();
        }

    }
}
