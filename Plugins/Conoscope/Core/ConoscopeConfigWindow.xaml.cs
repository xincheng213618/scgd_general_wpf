using ColorVision.Core;
using ColorVision.UI;
using Conoscope.Presentation.Formatters;
using System;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace Conoscope.Core
{
    public partial class ConoscopeConfigWindow : Window
    {
        private readonly ConoscopeSettingsEdit edit;
        private static readonly DisplayMetadataProvider MetadataProvider = new DisplayMetadataProvider();

        public bool CurrentModelGeometryChanged => edit.CurrentModelGeometryChanged;
        public bool CurrentModelViewSettingsChanged => edit.CurrentModelViewSettingsChanged;

        public ConoscopeConfigWindow(ConoscopeConfig config)
        {
            edit = new ConoscopeSettingsEdit(config);

            InitializeComponent();
            ColorVision.Themes.ThemeManagerExtensions.ApplyCaption(this);
            InitializeLocalizedText();
            InitializeOptions();

            basicSettingsPanel.DataContext = edit.Draft;
            PreprocessSettingsHost.Content = new ConoscopePreprocessSettingsControl(edit.Draft);
            cbCurrentModel.SelectedItem = edit.Draft.CurrentModel;
            RefreshModelEditors();
        }

        public void SelectPreprocessTab()
        {
            tabPreprocess.IsSelected = true;
        }

        private void InitializeLocalizedText()
        {
            tabBasic.Header = UiText("Ui_BasicSettings", "常用设置");
            tabAdvanced.Header = UiText("Ui_AdvancedSettings", "高级设置");
            groupDisplayExport.Header = UiText("Ui_DisplayAndExport", "显示与导出");
            groupModelBasic.Header = UiText("Ui_ModelAndCamera", "型号与观察相机");
            btnRestoreDefaults.Content = UiText("Ui_RestoreDefaults", "恢复默认");
            btnRestoreDefaults.ToolTip = UiText("Ui_RestoreDefaultsHint", "恢复本窗口中的显示、预处理、导出和当前型号参数；取消可放弃。 ");
            btnApply.Content = UiText("Ui_ApplyAndSave", "应用并保存");
            tbPendingHint.Text = UiText("Ui_SettingsPendingHint", "修改仅保留在本窗口中，单击“应用并保存”后才会生效。");
            txtFullScalePixels.ToolTip = UiText("Con_Model_Pixels_Description", "0 表示自动使用图像短边的一半。");

            AutomationProperties.SetName(tabBasic, tabBasic.Header?.ToString() ?? string.Empty);
            AutomationProperties.SetName(tabAdvanced, tabAdvanced.Header?.ToString() ?? string.Empty);
            AutomationProperties.SetName(btnRestoreDefaults, btnRestoreDefaults.Content?.ToString() ?? string.Empty);
            AutomationProperties.SetName(btnApply, btnApply.Content?.ToString() ?? string.Empty);
        }

        private void InitializeOptions()
        {
            cbCurrentModel.ItemsSource = Enum.GetValues<ConoscopeModelType>();
            cbDisplayChannel.ItemsSource = Enum.GetValues<ExportChannel>()
                .Select(value => new NamedOption<ExportChannel>(GetChannelName(value), value))
                .ToArray();
            cbPseudoColorMap.ItemsSource = Enum.GetValues<ColormapTypes>()
                .Select(value => new NamedOption<ColormapTypes>(ColormapNameFormatter.Format(value), value))
                .ToArray();
        }

        private void cbCurrentModel_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (cbCurrentModel.SelectedItem is not ConoscopeModelType modelType)
            {
                return;
            }

            edit.Draft.CurrentModel = modelType;
            RefreshModelEditors();
        }

        private void RefreshModelEditors()
        {
            ConoscopeModelProfile profile = edit.Draft.CurrentModelProfile;
            modelBasicPanel.DataContext = profile;
            AdvancedProfileHost.Content = PropertyEditorHelper.GenPropertyEditorControl(
                profile,
                Properties.Resources.ResourceManager,
                showCategoryHeader: true,
                metadataProvider: MetadataProvider);
            CoordinateAxisHost.Content = PropertyEditorHelper.GenPropertyEditorControl(
                profile.CoordinateAxisParam,
                Properties.Resources.ResourceManager,
                showCategoryHeader: true,
                metadataProvider: MetadataProvider);
        }

        private void btnRestoreDefaults_Click(object sender, RoutedEventArgs e)
        {
            edit.RestoreDefaults();

            basicSettingsPanel.DataContext = null;
            basicSettingsPanel.DataContext = edit.Draft;
            RefreshModelEditors();
            tbSettingsStatus.Text = UiText("Ui_DefaultsLoaded", "已载入默认值；应用并保存后才会生效。");
        }

        private void btnApply_Click(object sender, RoutedEventArgs e)
        {
            UpdateBindingSources(this);
            if (HasValidationError(this))
            {
                MessageBox.Show(
                    UiText("Ui_InvalidSettings", "部分输入不是有效数值，请检查红色标记的输入框。"),
                    Properties.Resources.TitleHint,
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            try
            {
                var status = edit.Apply(ConfigService.Instance, out string error);
                if (status == ConfigSavePublicationStatus.PersistedAndPublished)
                {
                    DialogResult = true;
                    return;
                }

                bool written = status == ConfigSavePublicationStatus.PersistedButPublishFailed;
                string format = written ? Properties.Resources.ConfigPublishFailed : Properties.Resources.MsgSaveConfigFailedDetail;
                MessageBox.Show(this, CompositeFormatCache.Format(format, error), Properties.Resources.TitleError, MessageBoxButton.OK,
                    written ? MessageBoxImage.Warning : MessageBoxImage.Error);
                if (written) DialogResult = false;
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, CompositeFormatCache.Format(Properties.Resources.MsgSaveConfigFailedDetail, ex.Message),
                    Properties.Resources.TitleError, MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void btnCancel_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
        }

        private static void UpdateBindingSources(DependencyObject root)
        {
            if (root is TextBox textBox)
            {
                textBox.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            }

            int childCount = VisualTreeHelper.GetChildrenCount(root);
            for (int index = 0; index < childCount; index++)
            {
                UpdateBindingSources(VisualTreeHelper.GetChild(root, index));
            }
        }

        private static bool HasValidationError(DependencyObject root)
        {
            if (Validation.GetHasError(root))
            {
                return true;
            }

            int childCount = VisualTreeHelper.GetChildrenCount(root);
            for (int index = 0; index < childCount; index++)
            {
                if (HasValidationError(VisualTreeHelper.GetChild(root, index)))
                {
                    return true;
                }
            }

            return false;
        }

        private static string GetChannelName(ExportChannel channel)
        {
            return channel switch
            {
                ExportChannel.X => Properties.Resources.ChannelX,
                ExportChannel.Y => Properties.Resources.ChannelY,
                ExportChannel.Z => Properties.Resources.ChannelZ,
                ExportChannel.CieX => Properties.Resources.ChannelCieX,
                ExportChannel.CieY => Properties.Resources.ChannelCieY,
                ExportChannel.CieU => Properties.Resources.ChannelCieU,
                ExportChannel.CieV => Properties.Resources.ChannelCieV,
                ExportChannel.ColorDifference => Properties.Resources.ChannelDeltaUV,
                ExportChannel.Contrast => Properties.Resources.ChannelContrast,
                _ => ConoscopeColorimetry.GetChannelLabel(channel)
            };
        }

        private static string UiText(string key, string fallback)
        {
            return Properties.Resources.ResourceManager.GetString(key, CultureInfo.CurrentUICulture) ?? fallback;
        }

        private sealed record NamedOption<T>(string Name, T Value);

        private sealed class DisplayMetadataProvider : IPropertyEditorMetadataProvider
        {
            public bool IsPropertyManaged(PropertyInfo propertyInfo) =>
                propertyInfo.GetCustomAttribute<DisplayAttribute>() != null
                || propertyInfo.GetCustomAttribute<DisplayNameAttribute>() != null;

            public bool IsBrowsable(PropertyInfo propertyInfo) => propertyInfo.GetCustomAttribute<BrowsableAttribute>()?.Browsable ?? true;

            public Type? GetEditorType(PropertyInfo propertyInfo) => null;

            public string? GetDisplayName(PropertyInfo propertyInfo) =>
                propertyInfo.GetCustomAttribute<DisplayNameAttribute>()?.DisplayName
                ?? propertyInfo.GetCustomAttribute<DisplayAttribute>()?.Name;

            public string? GetDescription(PropertyInfo propertyInfo) =>
                propertyInfo.GetCustomAttribute<DescriptionAttribute>()?.Description
                ?? propertyInfo.GetCustomAttribute<DisplayAttribute>()?.Description;

            public string? GetCategory(PropertyInfo propertyInfo) =>
                propertyInfo.GetCustomAttribute<CategoryAttribute>()?.Category
                ?? propertyInfo.GetCustomAttribute<DisplayAttribute>()?.GroupName;
        }
    }
}
