#pragma warning disable CA1822,CA1826,CA1863,CS8602
using ColorVision.Common.MVVM;
using ColorVision.Database;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.Devices.Camera.Diagnostics;
using ColorVision.Engine.Services.PhyCameras.Configs;
using ColorVision.Engine.Services.PhyCameras.Group;
using ColorVision.Engine.Services.PhyCameras.Licenses;
using ColorVision.Engine.Services.Types;
using cvColorVision;
using Newtonsoft.Json;
using SqlSugar;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Data.Common;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace ColorVision.Engine.Services.PhyCameras
{

    public sealed record LumFourColorCalibrationFileItem(string CameraCode, string RelativePath, string FilePath)
    {
        public string DisplayName => $"{CameraCode} / {RelativePath}";
    }

    public class PhyCameraManager:ViewModelBase
    {
        private static PhyCameraManager _instance;
        private static readonly object Locker = new();
        public static PhyCameraManager GetInstance() { lock (Locker) { return _instance ??= new PhyCameraManager(); } }
        internal static PhyCameraManager? Current { get { lock (Locker) { return _instance; } } }
        public RelayCommand CreateCommand { get; set; }

        public RelayCommand SearchCameraCommand { get; set; }

        public RelayCommand ImportCommand { get; set; }
        public RelayCommand OpenLicenseManagerCommand { get; set; }

        public PhyCameraManager()
        {
            CreateCommand = new RelayCommand(a => Create());
            SearchCameraCommand = new RelayCommand(a => SearchCameraIds());
            ImportCommand = new RelayCommand(a => Import());

            OpenLicenseManagerCommand = new RelayCommand(a => OpenLicenseManager());

            MySqlControl.GetInstance().MySqlConnectChanged += (_, _) =>
            {
                if (!loadedDirectory && WorkstationConfiguration.ConnectedEndpoint != null)
                    Application.Current.Dispatcher.Invoke(LoadPhyCamera);
            };
            LoadPhyCamera();
            PhyCameras.CollectionChanged += (s, e) =>
            {
                RefreshEmptyCamera();
                RefreshCameraSummary();
                RefreshUnconfiguredDetectedCameras();
            };
            if(PhyCameras.Count > 0)
            {
                PhyCameras[0].IsSelected = true;
            }

            OpenMVSLogViewerCommand = new RelayCommand(a => OpenMVSLogViewer());

        }

        public RelayCommand OpenMVSLogViewerCommand { get; set; }
        public void OpenMVSLogViewer()
        {
            string? MVSLogViewer = MvsDiagnosticsPaths.FindLogViewer(MvsDiagnosticsPaths.GetInstallationDirectories());
            if (MVSLogViewer == null)
            {
                MessageBox.Show(
                    Application.Current.GetActiveWindow(),
                    Properties.Resources.MvsLogViewerNotFound,
                    Properties.Resources.PhyCamera_MvsLog,
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            try
            {
                Process.Start(MvsDiagnosticsPaths.CreateLogViewerStartInfo(MVSLogViewer));
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                // 用户取消了 UAC 提示或其他启动失败
                if (ex.NativeErrorCode == 1223) // ERROR_CANCELLED
                {
                    // 用户取消了权限提升，可以选择不显示错误
                    return;
                }

                MessageBox.Show(
                    Application.Current.GetActiveWindow(),
                    string.Format(Properties.Resources.MvsLogViewerStartFailed, ex.Message),
                    Properties.Resources.PhyCamera_MvsLog,
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    Application.Current.GetActiveWindow(),
                    string.Format(Properties.Resources.UnexpectedErrorOccurred, ex.Message),
                    Properties.Resources.PhyCamera_MvsLog,
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }

        public void OpenLicenseManager()
        {
            new LicenseManagerWindow() { Owner = Application.Current.GetActiveWindow(), WindowStartupLocation = WindowStartupLocation.CenterOwner }.ShowDialog();
        }


        public void RefreshEmptyCamera()
        {
            Count = SysResourceDao.Instance.GetAllType(101).Count(a => string.IsNullOrEmpty(a.Value));
        }


        public int Count { get => _Count; set { _Count = value; OnPropertyChanged(); } }
        private int _Count;

        public int OnlineCameraCount => PhyCameras.Count(camera => camera.IsOnline);

        public int AttentionCameraCount => PhyCameras.Count(RequiresAttention);

        public void RefreshCameraSummary()
        {
            OnPropertyChanged(nameof(OnlineCameraCount));
            OnPropertyChanged(nameof(AttentionCameraCount));
        }

        public PhyCamera? GetPhyCamera(string? Code) => PhyCameras.FirstOrDefault(a => a.Code == Code);

        public IReadOnlyList<LumFourColorCalibrationFileItem> GetLumFourColorCalibrationFiles()
        {
            List<LumFourColorCalibrationFileItem> result = new();
            HashSet<string> seenPaths = new(StringComparer.OrdinalIgnoreCase);

            foreach (PhyCamera phyCamera in PhyCameras)
            {
                foreach (CalibrationResource calibrationResource in EnumerateLumFourColorResources(phyCamera))
                {
                    string storedPath = calibrationResource.SysResourceModel.Value ?? string.Empty;
                    if (!CalibrationFilePaths.TryResolve(phyCamera, storedPath, out string filePath)
                        || !File.Exists(filePath) || !seenPaths.Add(filePath))
                    {
                        continue;
                    }

                    string relativePath = Path.IsPathFullyQualified(storedPath) ? Path.GetFileName(filePath) : storedPath;
                    result.Add(new LumFourColorCalibrationFileItem(phyCamera.Code, relativePath, filePath));
                }
            }

            return result;
        }

        public bool TryGetAnyLumFourColorCalibrationFilePath(out string filePath)
        {
            filePath = GetLumFourColorCalibrationFiles().FirstOrDefault()?.FilePath ?? string.Empty;
            return !string.IsNullOrWhiteSpace(filePath);
        }

        private static IEnumerable<CalibrationResource> EnumerateLumFourColorResources(PhyCamera phyCamera)
        {
            foreach (GroupResource groupResource in EnumerateGroupResources(phyCamera))
            {
                groupResource.SetCalibrationResource();
                if (groupResource.LumFourColor is { } fourColor)
                {
                    yield return fourColor;
                }
            }

            foreach (CalibrationResource resource in phyCamera.VisualChildren
                .OfType<CalibrationResource>()
                .Where(resource => resource.SysResourceModel.Type == (int)ServiceTypes.LumFourColor))
            {
                yield return resource;
            }
        }

        private static IEnumerable<GroupResource> EnumerateGroupResources(PhyCamera phyCamera)
        {
            foreach (GroupResource groupResource in phyCamera.VisualChildren.OfType<GroupResource>())
            {
                yield return groupResource;

                foreach (GroupResource childGroup in EnumerateGroupResources(groupResource))
                {
                    yield return childGroup;
                }
            }
        }

        private static IEnumerable<GroupResource> EnumerateGroupResources(GroupResource groupResource)
        {
            foreach (GroupResource childGroup in groupResource.VisualChildren.OfType<GroupResource>())
            {
                yield return childGroup;

                foreach (GroupResource nestedGroup in EnumerateGroupResources(childGroup))
                {
                    yield return nestedGroup;
                }
            }
        }

        private bool _isSearchingCameras;
        private readonly SemaphoreSlim _discoveryGate = new(1, 1);
        private cvCameraCSLib.CameraDiscoverySummary discoverySnapshot = new();
        private IReadOnlyList<cvCameraCSLib.CameraDiscoveryItem> unconfiguredDetectedCameras = [];
        public IReadOnlyList<cvCameraCSLib.CameraDiscoveryItem> UnconfiguredDetectedCameras => unconfiguredDetectedCameras;
        public string CameraSdkRestartMessage { get; private set; } = string.Empty;

        internal static CameraModel[] GetConfiguredDiscoveryModels(IEnumerable<PhyCamera> cameras, bool usbOnly)
        {
            return cameras.Select(camera => camera.Config.CameraModel)
                .Where(model => Enum.IsDefined(model) && (!usbOnly || model is
                    CameraModel.QHY_USB or CameraModel.HK_USB or CameraModel.NN_USB or CameraModel.TOUP_USB))
                .Distinct()
                .ToArray();
        }

        internal async Task RefreshConfiguredCameraStatusAsync(CancellationToken cancellationToken, bool usbOnly)
        {
            var models = GetConfiguredDiscoveryModels(PhyCameras, usbOnly);
            if (models.Length == 0) return;

            var summary = await DiscoverCamerasAsync(models, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            PublishLocalDiscovery(summary);
        }

        private void PublishLocalDiscovery(cvCameraCSLib.CameraDiscoverySummary summary)
        {
            var scannedModels = summary.Models.Select(model => model.CameraModel).ToHashSet();
            discoverySnapshot.Models.RemoveAll(model => scannedModels.Contains(model.CameraModel));
            discoverySnapshot.Cameras.RemoveAll(camera => scannedModels.Contains(camera.CameraModel));
            discoverySnapshot.Models.AddRange(summary.Models);
            discoverySnapshot.Cameras.AddRange(summary.Cameras);
            string restartMessage = string.Join(Environment.NewLine, discoverySnapshot.Models
                .Where(model => model.RestartRequired)
                .Select(model => model.ErrorMessage)
                .Distinct());
            if (restartMessage != CameraSdkRestartMessage)
            {
                CameraSdkRestartMessage = restartMessage;
                OnPropertyChanged(nameof(CameraSdkRestartMessage));
            }
            RefreshOpenedCameraStatus();
            if (ApplyDiscoveryStatus(discoverySnapshot, PhyCameras)) RefreshCameraSummary();
            RefreshUnconfiguredDetectedCameras();
        }

        private void RefreshUnconfiguredDetectedCameras()
        {
            var configured = PhyCameras.Select(camera => camera.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
            unconfiguredDetectedCameras = discoverySnapshot.Cameras
                .Where(camera => !configured.Contains(camera.MD5Id))
                .OrderByDescending(camera => camera.TransportDisplay != null)
                .DistinctBy(camera => camera.MD5Id, StringComparer.OrdinalIgnoreCase)
                .OrderBy(camera => camera.CameraModel).ThenBy(camera => camera.CameraId, StringComparer.Ordinal)
                .ToArray();
            OnPropertyChanged(nameof(UnconfiguredDetectedCameras));
        }

        internal void RefreshOpenedCameraStatus()
        {
            var openedCameras = ServiceManager.Current?.DeviceServices.OfType<DeviceCamera>()
                .Where(device => (device.CameraBackend.VideoOwned && device.DisplayConfig.IsLocalVideoOpen)
                    || device.CameraBackend.Status is DeviceStatusType.Opened or DeviceStatusType.LiveOpened or DeviceStatusType.Busy or DeviceStatusType.Free)
                .Select(device => device.PhyCamera).OfType<PhyCamera>().ToHashSet() ?? [];
            bool changed = false;
            foreach (PhyCamera camera in PhyCameras)
            {
                var status = openedCameras.Contains(camera) ? PhysicalCameraStatus.Opened
                    : camera.PhysicalPresence;
                if (status == camera.ConnectionStatus) continue;

                camera.ConnectionStatus = status;
                changed = true;
            }
            if (changed) RefreshCameraSummary();
        }

        private async Task<cvCameraCSLib.CameraDiscoverySummary> DiscoverCamerasAsync(CameraModel[] models, CancellationToken cancellationToken)
        {
            await _discoveryGate.WaitAsync(cancellationToken);
            try
            {
                return await Task.Run(() => cvCameraCSLib.SearchCameraIds(models, cancellationToken), cancellationToken);
            }
            finally
            {
                _discoveryGate.Release();
            }
        }

        internal void ReportOpenedUsbVersion(CameraModel model, string cameraId, int? version)
        {
            string code = ColorVision.Common.Utilities.Tool.GetMD5(cameraId);
            var camera = PhyCameras.FirstOrDefault(c => c.Config.CameraModel == model &&
                string.Equals(c.Code, code, StringComparison.OrdinalIgnoreCase));
            if (camera == null || (version == null && camera.DetectedUsbVersion == null)) return;

            // Keep a later directory reload from restoring an older scan after a reconnect.
            var observed = discoverySnapshot.Cameras.FirstOrDefault(c => c.CameraModel == model &&
                string.Equals(c.MD5Id, code, StringComparison.OrdinalIgnoreCase));
            if (observed == null)
            {
                observed = new() { CameraModel = model, CameraId = cameraId, MD5Id = code };
                if (discoverySnapshot.Models.Any(result => result.CameraModel == model))
                    discoverySnapshot.Cameras.Add(observed);
            }
            observed.Transport = "USB";
            observed.UsbVersion = version;
            camera.SetDetectedCamera(observed);
        }

        internal static bool ApplyDiscoveryStatus(cvCameraCSLib.CameraDiscoverySummary summary, IEnumerable<PhyCamera> cameras)
        {
            var scannedModels = summary.Models.ToDictionary(result => result.CameraModel);
            var detectedCameras = summary.Cameras.ToLookup(result => result.CameraModel);
            bool changed = false;
            foreach (PhyCamera camera in cameras)
            {
                CameraModel model = camera.Config.CameraModel;
                if (!scannedModels.TryGetValue(model, out var scan)) continue;

                var detected = detectedCameras[model].FirstOrDefault(result => string.Equals(result.MD5Id, camera.Code, StringComparison.OrdinalIgnoreCase));
                var presence = detected != null ? PhysicalCameraStatus.Online
                    : scan.Success && scan.Complete ? PhysicalCameraStatus.Offline : PhysicalCameraStatus.Unknown;
                changed |= camera.PhysicalPresence != presence || camera.ConnectionStatus != PhysicalCameraStatus.Opened && camera.ConnectionStatus != presence;
                camera.SetDetectedCamera(detected);
                camera.PhysicalPresence = presence;
                if (camera.ConnectionStatus != PhysicalCameraStatus.Opened) camera.ConnectionStatus = presence;
            }
            return changed;
        }

        public async void SearchCameraIds()
        {
            if (_isSearchingCameras)
            {
                MessageBox.Show(Application.Current.GetActiveWindow(), Properties.Resources.SearchingOnlineCameras, Properties.Resources.PhysicalCameraManager);
                return;
            }

            var searchTypeWindow = new CameraSearchTypeWindow
            {
                Owner = Application.Current.GetActiveWindow(),
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };

            if (searchTypeWindow.ShowDialog() != true)
            {
                return;
            }

            CameraModel[] selectedCameraModels = searchTypeWindow.SelectedCameraModels;
            if (selectedCameraModels.Length == 0)
            {
                return;
            }

            _isSearchingCameras = true;
            try
            {
                var summary = await DiscoverCamerasAsync(selectedCameraModels, CancellationToken.None);
                if (summary.Cameras.Count != 0)
                {
                    await Task.Run(() =>
                    {
                        try
                        {
                            var successfulModels = summary.Models.Where(result => result.Success).Select(result => result.CameraModel).ToHashSet();
                            PhysicalCameraDiscoveryStore.Local.Save(summary.Cameras.Where(camera => successfulModels.Contains(camera.CameraModel)));
                        }
                        catch (Exception ex) when (ex is IOException or DbException or UnauthorizedAccessException)
                        {
                            log4net.LogManager.GetLogger(typeof(PhyCameraManager)).Warn("Could not cache the manually detected cameras.", ex);
                        }
                    });
                }
                LoadPhyCamera();
                SynchronizeDiscoveredCameraIdentities(summary);

                var resultWindow = new CameraSearchResultWindow(new CameraSearchResultViewModel(summary, this))
                {
                    Owner = Application.Current.GetActiveWindow(),
                    WindowStartupLocation = WindowStartupLocation.CenterOwner
                };
                resultWindow.ShowDialog();
                RefreshEmptyCamera();
            }
            catch (Exception ex)
            {
                MessageBox.Show(Application.Current.GetActiveWindow(), string.Format(Properties.Resources.SearchOnlineCamerasFailed, ex.Message), Properties.Resources.PhysicalCameraManager, MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                _isSearchingCameras = false;
            }
        }

        internal void SynchronizeDiscoveredCameraIdentities(cvCameraCSLib.CameraDiscoverySummary summary)
        {
            PublishLocalDiscovery(summary);
            PhysicalCameraIdentity.SynchronizeDiscovered(summary, PhyCameras, SysResourceDao.Instance.GetAll(),
                ServiceManager.Current?.DeviceServices.AsEnumerable() ?? Enumerable.Empty<DeviceService>(), row => SysResourceDao.Instance.Save(row));
        }

        public void Create()
        {
            if (!SysResourceDao.Instance.UseLocal && !SysResourceDao.Instance.GetAllType(101).Any(a => string.IsNullOrEmpty(a.Value)))
            {
                MessageBox.Show(Application.Current.GetActiveWindow(), Properties.Resources.NoUncreatedCameraFound, Properties.Resources.PhysicalCameraManager);
                SearchCameraIds();
                return;
            }

            var createWindow = new CreateWindow(this)
            {
                Owner = Application.Current.GetActiveWindow(),
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };
            createWindow.ShowDialog();


        }

        public void Import()
        {
            PhysicalCameraCreationBatch creationBatch = new();
            using var openFileDialog = new System.Windows.Forms.OpenFileDialog
            {
                RestoreDirectory = true,
                Multiselect = true,
                Filter = "All files (*.*)|*.zip;*.lic",
                Title = Properties.Resources.SelectLicenseFilePrompt,
                FilterIndex = 1
            };

            if (openFileDialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
            {
                string[] selectedFiles = openFileDialog.FileNames;
                var licenses = PhyLicenseDao.Instance.GetAll();

                foreach (string file in selectedFiles)
                {
                    try
                    {
                        if (Path.GetExtension(file).Equals(".zip", StringComparison.OrdinalIgnoreCase))
                        {
                            ProcessZipFile(file, licenses, creationBatch);
                        }
                        else if (Path.GetExtension(file).Equals(".lic", StringComparison.OrdinalIgnoreCase))
                        {
                            ProcessLicFile(file, licenses, creationBatch);
                        }
                        else
                        {
                            MessageBox.Show(WindowHelpers.GetActiveWindow(), Properties.Resources.UnsupportedLicenseFileExtension, Properties.Resources.LicenseImport);
                        }
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show(WindowHelpers.GetActiveWindow(), string.Format(Properties.Resources.FileProcessFailed, ex.Message), Properties.Resources.LicenseImport);
                    }
                }
            }
            LoadPhyCamera();
            _ = creationBatch.ActivateAsync();
        }

        private void ProcessZipFile(string file, List<LicenseModel> licenses, PhysicalCameraCreationBatch creationBatch)
        {
            using ZipArchive archive = ZipFile.OpenRead(file);
            var licFiles = archive.Entries.Where(entry => Path.GetExtension(entry.FullName).Equals(".lic", StringComparison.OrdinalIgnoreCase)).ToList();

            foreach (var item in licFiles)
            {
                var licenseModel = GetOrCreateLicenseModel(Path.GetFileNameWithoutExtension(item.FullName), licenses);
                using var stream = item.Open();
                using var reader = new StreamReader(stream, Encoding.UTF8);
                licenseModel.LicenseValue = reader.ReadToEnd();

                UpdateLicenseModel(licenseModel, creationBatch);
            }
        }

        private void ProcessLicFile(string file, List<LicenseModel> licenses, PhysicalCameraCreationBatch creationBatch)
        {
            var licenseModel = GetOrCreateLicenseModel(Path.GetFileNameWithoutExtension(file), licenses);
            licenseModel.LicenseValue = File.ReadAllText(file);

            UpdateLicenseModel(licenseModel, creationBatch);
        }

        internal static LicenseModel GetOrCreateLicenseModel(string macAddress, List<LicenseModel> licenses)
        {
            var licenseModel = licenses.Find(a => string.Equals(a.MacAddress, macAddress, StringComparison.OrdinalIgnoreCase));
            if (licenseModel == null)
            {
                licenseModel = new LicenseModel { MacAddress = macAddress };
                licenses.Add(licenseModel);
            }
            return licenseModel;
        }

        private void UpdateLicenseModel(LicenseModel licenseModel, PhysicalCameraCreationBatch creationBatch)
        {
            licenseModel.CusTomerName = licenseModel.ColorVisionLicense.Licensee;
            licenseModel.Model = licenseModel.ColorVisionLicense.DeviceMode;
            licenseModel.ExpiryDate = licenseModel.ColorVisionLicense.ExpiryDateTime;

            int ret = PhyLicenseDao.Instance.Save(licenseModel);
            if (ret == -1)
            {
                return;
            }

            var phyCamera = PhyCameras.FirstOrDefault(a => string.Equals(a.Code, licenseModel.MacAddress, StringComparison.OrdinalIgnoreCase));
            if (phyCamera != null)
            {
                phyCamera.CameraLicenseModel = licenseModel;
            }

            UpdateSysResource(licenseModel, creationBatch);
        }

        private void UpdateSysResource(LicenseModel licenseModel, PhysicalCameraCreationBatch creationBatch)
        {
            var sysDictionaryModel = FindPhysicalCameraResource(SysResourceDao.Instance.GetAll(), licenseModel.MacAddress);
            if (!RequiresPhysicalCameraCreation(sysDictionaryModel))
            {
                return;
            }

            sysDictionaryModel ??= new SysResourceModel
            {
                Code = licenseModel.MacAddress,
                Type = (int)ServiceTypes.PhyCamera
            };
            ConfigPhyCamera config = new() { Code = sysDictionaryModel.Code, CameraID = sysDictionaryModel.Name ?? string.Empty };
            if (PhysicalCameraModelSelection.FindDiscoveredModel(config.Code) is { } discoveredModel)
                config.CameraModel = discoveredModel;
            EnsurePhysicalCameraDirectory(config.FileServerCfg.FileBasePath, sysDictionaryModel.Code);
            sysDictionaryModel.Value = JsonConvert.SerializeObject(config);

            int ret = SysResourceDao.Instance.Save(sysDictionaryModel);
            CompletePhysicalCameraCreation(true, sysDictionaryModel, ret, creationBatch);
            MessageBox.Show(WindowHelpers.GetActiveWindow(), $"{licenseModel.MacAddress} {(ret == -1 ? Properties.Resources.AddPhysicalCameraFailed : Properties.Resources.AddPhysicalCameraSuccess)}", Properties.Resources.PhysicalCameraManager);
        }

        internal static SysResourceModel? FindPhysicalCameraResource(IEnumerable<SysResourceModel> resources, string? cameraCode) =>
            resources.FirstOrDefault(a => a.Type == (int)ServiceTypes.PhyCamera && string.Equals(a.Code, cameraCode, StringComparison.OrdinalIgnoreCase));

        internal static bool RequiresPhysicalCameraCreation(SysResourceModel? resource) =>
            resource == null || string.IsNullOrWhiteSpace(resource.Value);

        internal static void EnsurePhysicalCameraDirectory(string? basePath, string? cameraCode)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(basePath);
            ArgumentException.ThrowIfNullOrWhiteSpace(cameraCode);
            if (cameraCode is "." or ".." || cameraCode.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                throw new ArgumentException("Camera code must be a single directory name.", nameof(cameraCode));
            }

            // Idempotent: creating an existing directory must preserve every calibration file.
            Directory.CreateDirectory(Path.Combine(basePath, cameraCode, "cfg"));
        }

        internal void CompletePhysicalCameraCreation(bool requiresCreation, SysResourceModel resource, int saveResult, PhysicalCameraCreationBatch creationBatch)
        {
            if (saveResult <= 0 || string.IsNullOrWhiteSpace(resource.Code)) return;
            // Legacy PhysicalCamera_Load deletes the camera directory; keep this refresh local.
            LoadPhyCamera();
            creationBatch.RecordSaved(requiresCreation, resource, saveResult);
            if (requiresCreation && PhyCameras.Count == 1)
            {
                string cameraID = resource.Code;
                LicenseModel license = PhyLicenseDao.Instance.GetByMAC(cameraID);
                if (license == null)
                    license = new LicenseModel();
                license.LiceType = 0;
                license.MacAddress = cameraID;
                PhyLicenseDao.Instance.Save(license);

                GetPhyCamera(cameraID).CameraLicenseModel = license;
                PhysicalCameraInitialBinding.BindDevices(requiresCreation, PhyCameras.Count, resource,
                    GetPhyCamera(cameraID).Config, ServiceManager.GetInstance().DeviceServices.ToArray());
            }

        }
        public EventHandler? Loaded { get; set; }

        public ObservableCollection<PhyCamera> PhyCameras { get; set; } = new ObservableCollection<PhyCamera>();

        private bool loadedDirectory;

        public void LoadPhyCamera()
        {
            var resources = SysResourceDao.Instance;
            List<SysResourceModel> list;
            if (resources.UseLocal)
                list = resources.GetAllType((int)ServiceTypes.PhyCamera);
            else if (WorkstationConfiguration.ConnectedEndpoint is { } endpoint)
            {
                try
                {
                    using var db = endpoint.CreateDbClient();
                    list = db.Queryable<SysResourceModel>().Where(row => row.Type == (int)ServiceTypes.PhyCamera && !row.IsDelete).ToList();
                    if (!endpoint.IsCurrent) return;
                }
                catch (Exception error)
                {
                    log4net.LogManager.GetLogger(typeof(PhyCameraManager)).Warn("Could not load the workstation physical camera directory.", error);
                    return;
                }
            }
            else return;
            var phyCameraBackup = PhyCameras.ToDictionary(pc => pc.Id, pc => pc);

            foreach (var stale in PhyCameras.Where(camera => !list.Any(row => row.Id == camera.Id && !string.IsNullOrWhiteSpace(row.Value))).ToArray()) PhyCameras.Remove(stale);
            foreach (var item in list)
            {
                if (!string.IsNullOrWhiteSpace(item.Value))
                {
                    // 创建新的 PhyCamera 对象

                    // 如果备份字典中存在该 PhyCamera 的 Id
                    if (phyCameraBackup.TryGetValue(item.Id, out var existingPhyCamera))
                    {
                        existingPhyCamera.Name = item.Name ?? string.Empty;
                        existingPhyCamera.SysResourceModel = item;
                        existingPhyCamera.Config.CameraID = PhysicalCameraIdentity.ReadCameraId(item, existingPhyCamera.Config.CameraID);
                        existingPhyCamera.RefreshOpticalCenter();
                    }
                    else
                    {
                        var newPhyCamera = new PhyCamera(item);
                        LoadPhyCameraResources(newPhyCamera);
                        newPhyCamera.RefreshOpticalCenter();
                        PhyCameras.Add(newPhyCamera);
                    }
                }
            }

            loadedDirectory = true;
            ApplyDiscoveryStatus(discoverySnapshot, PhyCameras);
            RefreshUnconfiguredDetectedCameras();
            Loaded?.Invoke(this, EventArgs.Empty);
            RefreshCameraSummary();
        }

        private static bool RequiresAttention(PhyCamera camera)
        {
            return !camera.IsOnline || camera.HasLicenseAlert || camera.VisualChildren.Count == 0;
        }

        private static void LoadPhyCameraResources(PhyCamera phyCamera)
        {
            var sysResourceModels = SysResourceDao.Instance.GetAllByPid(phyCamera.SysResourceModel.Id).Where(it => !it.IsDelete && it.IsEnable).ToList();
            foreach (var sysResourceModel in sysResourceModels)
            {
                switch (sysResourceModel.Type)
                {
                    case (int)ServiceTypes.Group:
                        var groupResource = new GroupResource(sysResourceModel);
                        phyCamera.AddChild(groupResource);
                        LoadGroupResource(groupResource);
                        break;
                    case int resourceType when CalibrationSlotDefinitions.IsCalibrationType(resourceType):
                        var calibrationResource = CalibrationResource.EnsureInstance(sysResourceModel);
                        phyCamera.AddChild(calibrationResource);
                        break;
                    default:
                        var baseFileResource = new ServiceFileBase(sysResourceModel);
                        phyCamera.AddChild(baseFileResource);
                        break;
                }
            }
        }

        public static void LoadGroupResource(GroupResource groupResource)
        {
            var sysResourceModels = SysResourceDao.Instance.GetGroupResourceItems(groupResource.SysResourceModel.Id);
            foreach (var sysResourceModel in sysResourceModels)
            {
                switch (sysResourceModel.Type)
                {
                    case (int)ServiceTypes.Group:
                        var nestedGroupResource = new GroupResource(sysResourceModel);
                        LoadGroupResource(nestedGroupResource);
                        groupResource.AddChild(nestedGroupResource);
                        break;
                    case int resourceType when CalibrationSlotDefinitions.IsCalibrationType(resourceType):
                        var calibrationResource = CalibrationResource.EnsureInstance(sysResourceModel);
                        groupResource.AddChild(calibrationResource);
                        break;
                    default:
                        var baseResource = new ServiceBase(sysResourceModel);
                        groupResource.AddChild(baseResource);
                        break;
                }
            }
            groupResource.SetCalibrationResource();
        }
    }
}
