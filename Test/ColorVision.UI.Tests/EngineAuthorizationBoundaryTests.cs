using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Properties;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.Devices.Spectrum.Local;
using ColorVision.Engine.Services.PhyCameras.Calibration.Editing;
using ColorVision.Engine.Services.Terminal;
using ColorVision.Engine.Services.Types;
using ColorVision.Themes;
using ColorVision.UI.Authorizations;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace ColorVision.UI.Tests;

[Collection(AuthorizationStateTestGroup.CollectionName)]
public sealed class EngineAuthorizationBoundaryTests
{
    [Fact]
    public void FirstDeviceChecksBothPermissionsWhileLaterDevicesUseTheExistingParentScope()
    {
        const string deviceAction = "device.create";
        const string serviceAction = "service.create";
        const string typeScope = "service-type:42";
        const string parentScope = "SVR.Camera.Default";
        var directory = Directory.CreateTempSubdirectory("cv-device-create-auth-");
        var previous = AccessControl.Policy;
        bool allowService = false;
        bool allowDevice = true;
        var policy = new RecordingPolicy(request => request.ActionId switch
        {
            serviceAction => allowService && request.ResourceId == typeScope,
            deviceAction => allowDevice && request.ResourceId == parentScope,
            _ => false
        });
        try
        {
            AccessControl.Policy = policy;
            var resources = new SysResourceDao(new LocalTemplateStore(Path.Combine(directory.FullName, "devices.db")), () => false);
            var factory = new DeviceServiceFactory<DeviceServiceConfig>(ServiceTypes.Camera,
                _ => throw new InvalidOperationException("Persistence must not activate a device."));

            Assert.Equal(TerminalDeviceCreation.Status.AccessDenied, TerminalDeviceCreation.Persist(resources,
                null, typeScope, factory, "Camera A", () => true, out _));
            Assert.Empty(resources.GetLocal());

            allowService = true;
            allowDevice = false;
            Assert.Equal(TerminalDeviceCreation.Status.AccessDenied, TerminalDeviceCreation.Persist(resources,
                null, typeScope, factory, "Camera A", () => true, out _));
            Assert.Empty(resources.GetLocal());

            allowDevice = true;
            policy.Requests.Clear();
            Assert.Equal(TerminalDeviceCreation.Status.Saved, TerminalDeviceCreation.Persist(resources,
                null, typeScope, factory, "Camera A", () => true, out _));
            Assert.Equal([(serviceAction, typeScope), (deviceAction, parentScope)],
                policy.Requests.Select(request => (request.ActionId, request.ResourceId)).Distinct().ToArray());

            allowService = false;
            policy.Requests.Clear();
            Assert.Equal(TerminalDeviceCreation.Status.Saved, TerminalDeviceCreation.Persist(resources,
                null, typeScope, factory, "Camera B", () => true, out _));
            Assert.Equal([(deviceAction, parentScope)],
                policy.Requests.Select(request => (request.ActionId, request.ResourceId)).Distinct().ToArray());
            Assert.Equal(2, resources.GetAllByPid(Assert.Single(resources.GetLocal(), row => row.Pid == null).Id).Count);
        }
        finally
        {
            AccessControl.Policy = previous;
            foreach (var file in directory.EnumerateFiles()) file.Delete();
            directory.Delete();
        }
    }

    [Fact]
    public void RevokedConfigurationPermissionCancelsBeforeCopyingTheDraftOrSaving()
    {
        WpfTestHost.Invoke(() =>
        {
            Authorization previous = Authorization.Instance;
            List<ResourceDictionary> dictionaries = [];
            PropertyEditorWindow? editor = null;
            try
            {
                Authorization.Instance = new Authorization { PermissionMode = PermissionMode.Administrator };
                foreach (string uri in ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase))
                {
                    ResourceDictionary dictionary = new() { Source = new Uri(uri, UriKind.RelativeOrAbsolute) };
                    dictionaries.Add(dictionary);
                    Application.Current.Resources.MergedDictionaries.Add(dictionary);
                }
                using var device = new OfflineDevice();
                editor = new PropertyEditorWindow(device.Config, PropertyEditorEditMode.Transactional);
                device.ProtectConfigurationEditor(editor);
                int submitted = 0;
                editor.Submitted += (_, _) => { submitted++; device.CommitConfiguration(); };
                ((DeviceServiceConfig)editor.EditConfig).Name = "Changed";
                Authorization.Instance.PermissionMode = PermissionMode.User;
                ((Button)editor.FindName("ConfirmButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                Assert.Equal("Original", device.Config.Name);
                Assert.Equal(0, device.Saves);
                Assert.Equal(0, submitted);
                Assert.Equal(Visibility.Visible, ((TextBlock)editor.FindName("SubmissionError")).Visibility);

                Authorization.Instance.PermissionMode = PermissionMode.Administrator;
                ((Button)editor.FindName("ConfirmButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal("Changed", device.Config.Name);
                Assert.Equal(1, device.Saves);
                Assert.Equal(1, submitted);
            }
            finally
            {
                editor?.Close();
                foreach (ResourceDictionary dictionary in dictionaries) Application.Current.Resources.MergedDictionaries.Remove(dictionary);
                Authorization.Instance = previous;
            }
        });
    }

    [Fact]
    public void ResourcePolicyDenialProtectsTheBusinessCommitBeforeAnyPreparation()
    {
        WpfTestHost.Invoke(() =>
        {
            IAccessPolicy previous = AccessControl.Policy;
            var policy = new RecordingPolicy();
            try
            {
                AccessControl.Policy = policy;
                using var device = new OfflineDevice();
                int prepared = 0;
                Assert.False(device.CanConfigure);
                Assert.Throws<AccessDeniedException>(() => device.CommitConfiguration(() => prepared++));
                Assert.Equal(0, prepared);
                Assert.Equal(0, device.Saves);
                Assert.All(policy.Requests, request =>
                {
                    Assert.Equal("device.configure", request.ActionId);
                    Assert.Equal("DEV.Authorization.Test", request.ResourceId);
                });
            }
            finally { AccessControl.Policy = previous; }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExperimentalModeSkipsApplicationLicenseExpiryChecks(bool enabled)
    {
        IConfigService previous = ConfigService.Instance;
        try
        {
            TestEnvironment.SetConfig(new MemoryConfiguration());
            ExperimentalFeaturesConfig.Instance.IsEnabled = enabled;
            bool skipValidation = ExperimentalFeaturesConfig.Instance.IsEnabled;
            DateTime now = new(2026, 10, 28, 12, 0, 0);
            foreach (DateTime? expiry in new DateTime?[] { null, now.AddSeconds(-1), now })
            {
                if (enabled)
                {
                    LocalCameraLicense.EnsureAvailable(expiry, skipValidation, now);
                    LocalSpectrumLicense.EnsureNotExpired(expiry, skipValidation, now);
                }
                else
                {
                    string expectedMessage = expiry.HasValue ? Resources.LicenseListTagExpired : Resources.DeviceStatusUnauthorized;
                    var cameraError = Assert.Throws<LocalCameraLicenseException>(() => LocalCameraLicense.EnsureAvailable(expiry, skipValidation, now));
                    var spectrumError = Assert.Throws<LocalSpectrumLicenseException>(() => LocalSpectrumLicense.EnsureNotExpired(expiry, skipValidation, now));
                    Assert.Equal(expectedMessage, cameraError.Message);
                    Assert.Equal(expectedMessage, spectrumError.Message);
                }
            }
            LocalCameraLicense.EnsureAvailable(now.AddSeconds(1), skipValidation, now);
            LocalSpectrumLicense.EnsureNotExpired(now.AddSeconds(1), skipValidation, now);
        }
        finally { TestEnvironment.SetConfig(previous); }
    }

    [Fact]
    public void RevocationAfterOpeningCalibrationFilesWritesNoReplacementBackupOrNewFile()
    {
        Authorization previous = Authorization.Instance;
        string directory = Path.Combine(Path.GetTempPath(), "ColorVisionAuthorizationTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            Authorization.Instance = new Authorization { PermissionMode = PermissionMode.Administrator };
            string json = Path.Combine(directory, "source.json"), binary = Path.Combine(directory, "source.dat");
            File.WriteAllText(json, "{\"a\":1}");
            byte[] original = [0, 0, 0, 0, 77];
            File.WriteAllBytes(binary, original);
            var jsonSnapshot = CalibrationJsonFileStore.Load(json);
            var binarySnapshot = CalibrationBinaryFileStore.Load(binary);

            Authorization.Instance.PermissionMode = PermissionMode.User;
            Assert.Throws<AccessDeniedException>(() => CalibrationJsonFileStore.Save(jsonSnapshot, "{\"a\":2}"));
            Assert.Throws<AccessDeniedException>(() => CalibrationJsonFileStore.SaveAs(Path.Combine(directory, "copy.json"), "{}", jsonSnapshot));
            Assert.Throws<AccessDeniedException>(() => CalibrationBinaryFileStore.Save(binarySnapshot, [0, 0, 0, 0, 99]));
            Assert.Throws<AccessDeniedException>(() => CalibrationBinaryFileStore.SaveAs(Path.Combine(directory, "copy.dat"), original, binarySnapshot));
            Assert.Equal("{\"a\":1}", File.ReadAllText(json));
            Assert.Equal(original, File.ReadAllBytes(binary));
            Assert.Equal(2, Directory.GetFiles(directory).Length);
        }
        finally { Authorization.Instance = previous; Directory.Delete(directory, true); }
    }

    private sealed class OfflineDevice : DeviceService<DeviceServiceConfig>
    {
        internal int Saves { get; private set; }
        internal OfflineDevice() : base(new SysResourceModel { Id = -2, Code = "DEV.Authorization.Test", Name = "Original", Value = "{}" }) { }
        public override void Save() => Saves++;
    }

    private sealed class RecordingPolicy(Func<AccessRequest, bool>? allowed = null) : IAccessPolicy
    {
        internal List<AccessRequest> Requests { get; } = [];
        public AccessDecision Evaluate(AccessRequest request)
        {
            Requests.Add(request);
            return new(allowed?.Invoke(request) == true, "resource_policy");
        }
    }

    private sealed class MemoryConfiguration : IConfigService
    {
        private readonly Dictionary<Type, IConfig> values = [];
        public IConfig GetRequiredService(Type type) => values.TryGetValue(type, out var value) ? value : values[type] = (IConfig)Activator.CreateInstance(type)!;
        public T GetRequiredService<T>() where T : IConfig => (T)GetRequiredService(typeof(T));
        public void SaveConfigs() { }
        public void LoadConfigs() { }
        public void Save<T>() where T : IConfig { }
    }
}
