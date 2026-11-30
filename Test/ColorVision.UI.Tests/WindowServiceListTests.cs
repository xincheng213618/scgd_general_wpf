using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.PhyCameras.Licenses;
using ColorVision.Engine.Services.Types;
using ColorVision.Themes;
using ColorVision.UI.Authorizations;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

[Collection(AssemblyDiscoveryCollection.CollectionName)]
public sealed class WindowServiceListTests
{
    [Fact]
    public async Task CreationWizardOpensSelectedTypeOnClickAndKeepsTheNameAndLicenseDraft()
    {
        const string latestLicense = "OFFLINE-CAMERA-1";
        const string alternateLicense = "OFFLINE-CAMERA-2";
        const string expiredLicense = "EXPIRED-LICENSE";
        var previousResources = SysResourceDao.Instance;
        var directory = Directory.CreateTempSubdirectory("cv-create-wizard-");
        var store = new LocalTemplateStore(Path.Combine(directory.FullName, "devices.db"));
        var localResources = new SysResourceDao(store, () => false);
        try
        {
            var licenses = new PhyLicenseDao(store, () => false);
            licenses.Save(CameraLicense(latestLicense, "2200000000"), local: true);
            licenses.Save(CameraLicense(alternateLicense, "2100000000"), local: true);
            licenses.Save(CameraLicense(expiredLicense, "1000"), local: true);
            SysResourceDao.Instance = localResources;
            var manager = WpfTestHost.Invoke(() => new ServiceManager(Dispatcher.CurrentDispatcher));
            var snapshot = new ServiceManager.ServiceHierarchySnapshot(
                [DictionaryEntry(ServiceTypes.None, "Unsupported"), DictionaryEntry(ServiceTypes.Algorithm, "Algorithm"),
                    DictionaryEntry(ServiceTypes.Camera, "Camera")],
                new ServiceManager.ServiceResourceSnapshot([], [], [], []), 0, LocalResourceDao: localResources);
            Assert.True(await WpfTestHost.Invoke(() => manager.ReloadServicesAsync(() => snapshot, () => true))
                .WaitAsync(TimeSpan.FromSeconds(8)));

            WpfTestHost.Invoke(() =>
            {
                var previousAuthorization = Authorization.Instance;
                var theme = ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase)
                    .Select(uri => new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) }).ToArray();
                CreateDeviceWindow? window = null;
                try
                {
                    Authorization.Instance = new Authorization { PermissionMode = PermissionMode.Administrator };
                    foreach (var dictionary in theme) Application.Current.Resources.MergedDictionaries.Add(dictionary);
                    window = new CreateDeviceWindow(manager);
                    var types = Assert.IsAssignableFrom<ListBox>(window.FindName("DeviceTypesList"));
                    var typePage = Assert.IsAssignableFrom<FrameworkElement>(window.FindName("DeviceTypePage"));
                    var configPage = Assert.IsAssignableFrom<FrameworkElement>(window.FindName("DeviceConfigurationPage"));
                    var next = Assert.IsAssignableFrom<Button>(window.FindName("NextButton"));
                    var back = Assert.IsAssignableFrom<Button>(window.FindName("BackButton"));
                    var create = Assert.IsAssignableFrom<Button>(window.FindName("CreateButton"));
                    var name = Assert.IsAssignableFrom<TextBox>(window.FindName("DeviceNameBox"));
                    var settings = Assert.IsAssignableFrom<Panel>(window.FindName("ConfigurationFields"));
                    Assert.Null(window.FindName("DeviceCodeBox"));
                    Assert.Equal(2, types.Items.Count);
                    var cameraChoice = types.SelectedItem;
                    Assert.NotNull(cameraChoice);
                    Assert.Equal(Visibility.Visible, typePage.Visibility);
                    Assert.Equal(Visibility.Collapsed, configPage.Visibility);
                    Assert.True(next.IsEnabled);

                    ClickTypeCard(types, cameraChoice);
                    Assert.Equal(Visibility.Collapsed, typePage.Visibility);
                    Assert.Equal(Visibility.Visible, configPage.Visibility);
                    Assert.Equal("Camera", name.Text);
                    Assert.NotEmpty(settings.Children);
                    Assert.False(name.IsReadOnly);
                    Assert.True(create.IsEnabled);

                    name.Text = "Camera Left";
                    back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.Equal(Visibility.Visible, typePage.Visibility);
                    Assert.Equal(Visibility.Collapsed, configPage.Visibility);
                    Assert.Same(cameraChoice, types.SelectedItem);

                    ClickTypeCard(types, cameraChoice);
                    Assert.Equal("Camera Left", name.Text);

                    back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    var algorithmChoice = Assert.Single(types.Items.Cast<object>(), choice => !ReferenceEquals(choice, cameraChoice));
                    ClickTypeCard(types, algorithmChoice);
                    Assert.Equal("Algorithm", name.Text);
                    Assert.Same(algorithmChoice, types.SelectedItem);

                    var algorithmField = FindAlgorithmSerialEditor(settings);
                    Assert.False(algorithmField.IsEditable);
                    Assert.Equal(2, algorithmField.Items.Count);
                    Assert.Equal(latestLicense, algorithmField.SelectedValue);
                    algorithmField.SetCurrentValue(ComboBox.SelectedValueProperty, alternateLicense);
                    Assert.Equal(alternateLicense, algorithmField.SelectedValue);
                    back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    ClickTypeCard(types, algorithmChoice);
                    Assert.Equal(alternateLicense, FindAlgorithmSerialEditor(settings).SelectedValue);
                }
                finally
                {
                    window?.Close();
                    foreach (var dictionary in theme) Application.Current.Resources.MergedDictionaries.Remove(dictionary);
                    Authorization.Instance = previousAuthorization;
                }
            });
            Assert.Empty(localResources.GetLocal());
        }
        finally
        {
            SysResourceDao.Instance = previousResources;
            foreach (var file in directory.EnumerateFiles()) file.Delete();
            directory.Delete();
        }
    }

    [Fact]
    public void NewDeviceNamesUseTheTypeAndFirstAvailableNumericSuffix()
    {
        Assert.Equal("Camera", CreateDeviceWindow.SuggestDeviceName(ServiceTypes.Camera, ["DEV.Camera.Default"]));
        Assert.Equal("Camera1", CreateDeviceWindow.SuggestDeviceName(ServiceTypes.Camera, ["camera", "Camera2"]));
        Assert.Equal("Camera2", CreateDeviceWindow.SuggestDeviceName(ServiceTypes.Camera, ["Camera", "Camera1"]));
        Assert.Equal("SMU", CreateDeviceWindow.SuggestDeviceName(ServiceTypes.SMU, []));
    }

    [Theory]
    [InlineData("zh-Hans", "滤色轮", "算法")]
    [InlineData("en-US", "Filter wheel", "Algorithm")]
    [InlineData("zh-Hant", "濾色輪", "演算法")]
    public void DeviceTypeLabelsAreLocalizedAndKeepDictionaryData(string culture, string filterName, string algorithmName)
    {
        WpfTestHost.Invoke(() =>
        {
            var previousCulture = CultureInfo.CurrentUICulture;
            try
            {
                CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
                var filter = MakeType(ServiceTypes.FilterWheel, "数据库原始类型名称");
                var algorithm = MakeType(ServiceTypes.Algorithm, "自定义算法类型");
                Assert.Equal(filterName, CreateDeviceWindow.GetDeviceTypeName(filter));
                Assert.Equal(algorithmName, CreateDeviceWindow.GetDeviceTypeName(algorithm));
                Assert.Equal("数据库原始类型名称", filter.Name);
                Assert.Equal("数据库原始类型名称", filter.SysDictionaryModel.Name);
                Assert.Equal((int)ServiceTypes.FilterWheel, filter.SysDictionaryModel.Value);
                Assert.Equal("自定义算法类型", algorithm.Name);
            }
            finally { CultureInfo.CurrentUICulture = previousCulture; }
        });
    }

    private static TypeService MakeType(ServiceTypes type, string name) => new()
    {
        Name = name,
        SysDictionaryModel = DictionaryEntry(type, name)
    };

    private static SysDictionaryModel DictionaryEntry(ServiceTypes type, string name) => new() { Name = name, Value = (int)type };

    private static ComboBox FindAlgorithmSerialEditor(Panel settings) =>
        Assert.Single(settings.Children.OfType<DockPanel>().SelectMany(row => row.Children.OfType<ComboBox>()));

    private static void ClickTypeCard(ListBox types, object choice)
    {
        var size = new Size(460, 240);
        types.Measure(size);
        types.Arrange(new Rect(size));
        types.UpdateLayout();
        var item = Assert.IsAssignableFrom<ListBoxItem>(types.ItemContainerGenerator.ContainerFromItem(choice));
        item.ApplyTemplate();
        var button = Assert.IsAssignableFrom<Button>(item.Template.FindName("TypeCardButton", item));
        Assert.True(button.IsEnabled);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static LicenseModel CameraLicense(string serial, string expires) => new()
    {
        MacAddress = serial,
        LiceType = 0,
        Model = "OFFLINE-TEST",
        LicenseValue = Convert.ToBase64String(Encoding.UTF8.GetBytes($$"""{"device_mode":"OFFLINE-TEST","expiry_date":"{{expires}}"}"""))
    };
}
