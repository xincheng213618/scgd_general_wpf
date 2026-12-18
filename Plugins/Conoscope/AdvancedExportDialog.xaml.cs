using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Conoscope.ApplicationServices.Export;
using Conoscope.Core;

namespace Conoscope
{
    /// <summary>
    /// AdvancedExportDialog.xaml 的交互逻辑
    /// </summary>
    public partial class AdvancedExportDialog : Window
    {
        public AdvancedExportSettings Settings { get; private set; }
        private bool ready;
        private AdvancedExportSettings? draft;
        private string modelName = string.Empty;
        internal ConoscopeExportPlan? Plan { get; private set; }

        internal void SetSource(ConoscopeSourceGeometry geometry)
        {
            modelName = geometry.ModelName;
            ExportMaxAngle = geometry.MaxAngle;
        }

        private double exportMaxAngle = 80;
        public double ExportMaxAngle
        {
            get => exportMaxAngle;
            set
            {
                if (!double.IsFinite(value) || value <= 0 || value > 90) throw new ArgumentOutOfRangeException(nameof(value));
                exportMaxAngle = value;
                UpdateExportUiState();
            }
        }

        public AdvancedExportDialog(AdvancedExportSettings? initialSettings = null, int defaultDecimalPlaces = 4)
        {
            InitializeComponent();
            ColorVision.Themes.ThemeManagerExtensions.ApplyCaption(this);
            InitializeLocalizedText();
            Settings = NormalizeSettings(initialSettings, defaultDecimalPlaces);
            ApplySettings(Settings);
            foreach (System.Windows.Controls.TextBox field in new[] { txtAzimuthStep, txtRadialStep, txtPolarStep, txtCircumferentialStep,
                txtDecimalPlaces, txtCrossSectionAzimuthAngle, txtCrossSectionPolarAngle })
                field.TextChanged += ExportText_Changed;
            ready = true;
            UpdateExportUiState();
        }

        private void InitializeLocalizedText()
        {
            tbChannelPresets.Text = UiText("Ui_ChannelPresets", "快捷选择：");
            btnPresetAll.Content = UiText("Ui_SelectAll", "全选");
            tbFooterHint.Text = UiText("Ui_ExportFooterHint", "仅会导出上方勾选的通道和模式。");
            AutomationProperties.SetName(btnPresetAll, btnPresetAll.Content?.ToString() ?? string.Empty);
        }

        private void ExportOption_Changed(object sender, RoutedEventArgs e)
        {
            UpdateExportUiState();
        }

        private void ExportText_Changed(object sender, System.Windows.Controls.TextChangedEventArgs e)
        {
            UpdateExportUiState();
        }

        private void btnPresetXyz_Click(object sender, RoutedEventArgs e) =>
            ApplyChannelPreset([ExportChannel.X, ExportChannel.Y, ExportChannel.Z]);

        private void btnPresetChromaticity_Click(object sender, RoutedEventArgs e) =>
            ApplyChannelPreset([ExportChannel.CieX, ExportChannel.CieY, ExportChannel.CieU, ExportChannel.CieV]);

        private void btnPresetAll_Click(object sender, RoutedEventArgs e) =>
            ApplyChannelPreset(Enum.GetValues<ExportChannel>());

        private void ApplyChannelPreset(ICollection<ExportChannel> channels)
        {
            foreach (CheckBox option in channelOptions.Children)
                option.IsChecked = channels.Contains((ExportChannel)option.Tag);
            UpdateExportUiState();
        }

        private void UpdateExportUiState()
        {
            if (!ready) return;

            bool section = chkEnableCrossSection.IsChecked == true;
            bool diameter = rbCrossSectionAzimuth.IsChecked == true;
            panelAzimuthSettings.IsEnabled = chkExportAzimuth.IsChecked == true || (section && diameter);
            panelPolarSettings.IsEnabled = chkExportPolar.IsChecked == true || (section && !diameter);
            txtAzimuthStep.IsEnabled = chkExportAzimuth.IsChecked == true;
            txtPolarStep.IsEnabled = chkExportPolar.IsChecked == true;
            panelCrossSection.IsEnabled = section;
            txtCrossSectionAzimuthAngle.IsEnabled = section && diameter;
            txtCrossSectionPolarAngle.IsEnabled = section && !diameter;
            tbPolarSectionRange.Text = FormattableString.Invariant($"0–{ExportMaxAngle}°");

            draft = ReadSettings(out string? error);
            btnExport.IsEnabled = draft != null;
            if (draft == null)
            {
                Plan = null;
                tbExportSummary.Text = error;
                tbFooterHint.Text = UiText("Ui_ExportFooterHint", "仅会导出上方勾选的通道和模式。");
                return;
            }

            Plan = new ConoscopeExportPlan(draft, modelName, ExportMaxAngle);
            tbExportSummary.Text = CompositeFormatCache.Format(
                UiText("Ui_ExportSummaryFormat", "预计生成 {0} 个 CSV 文件。示例为 {1}"),
                Plan.FileCount, Plan.ExampleName(DateTime.Now));
            double approximateMiB = Plan.SampleCount * (draft.DecimalPlaces + 10.0) / (1024 * 1024);
            tbFooterHint.Text = CompositeFormatCache.Format(Properties.Resources.ExportEstimateFormat, Plan.SampleCount, approximateMiB);
        }

        private void btnExport_Click(object sender, RoutedEventArgs e)
        {
            UpdateExportUiState();
            if (draft == null) return;
            Settings = draft;
            DialogResult = true;
        }

        private AdvancedExportSettings? ReadSettings(out string? error)
        {
            error = null;
            var channels = CollectSelectedChannels();
            bool exportAzimuth = chkExportAzimuth.IsChecked == true;
            bool exportPolar = chkExportPolar.IsChecked == true;
            bool section = chkEnableCrossSection.IsChecked == true;
            bool diameter = rbCrossSectionAzimuth.IsChecked == true;

            double azimuth = ParseDoubleOrDefault(txtAzimuthStep.Text, double.NaN);
            double radial = ParseDoubleOrDefault(txtRadialStep.Text, double.NaN);
            double polar = ParseDoubleOrDefault(txtPolarStep.Text, double.NaN);
            double circular = ParseDoubleOrDefault(txtCircumferentialStep.Text, double.NaN);
            double azimuthAngle = ParseDoubleOrDefault(txtCrossSectionAzimuthAngle.Text, double.NaN);
            double polarAngle = ParseDoubleOrDefault(txtCrossSectionPolarAngle.Text, double.NaN);
            bool hasDigits = int.TryParse(txtDecimalPlaces.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int digits);

            if (channels.Count == 0 || (!exportAzimuth && !exportPolar && !section))
                error = UiText("Ui_ExportNoSelectionSummary", "请选择至少一个通道和一种导出模式。");
            else if (string.IsNullOrWhiteSpace(txtFilePrefix.Text) || txtFilePrefix.Text.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                error = Properties.Resources.ExportInvalidPrefix;
            else if (exportAzimuth && !ValidStep(azimuth, 180))
                error = Properties.Resources.MsgInvalidAzimuthStep;
            else if ((exportAzimuth || (section && diameter)) && !ValidStep(radial, 80))
                error = Properties.Resources.MsgInvalidRadialStep;
            else if (exportPolar && !ValidStep(polar, 80))
                error = Properties.Resources.MsgInvalidRingStep;
            else if ((exportPolar || (section && !diameter)) && !ValidStep(circular, 360))
                error = Properties.Resources.MsgInvalidCircularStep;
            else if (!hasDigits || digits is < 0 or > 8)
                error = Properties.Resources.MsgInvalidDecimalPlaces;
            else if (section && diameter && !(azimuthAngle >= 0 && azimuthAngle <= 180))
                error = Properties.Resources.MsgInvalidAzimuthSection;
            else if (section && !diameter && !(polarAngle >= 0 && polarAngle <= ExportMaxAngle))
                error = CompositeFormatCache.Format(Properties.Resources.MsgInvalidPolarSection, ExportMaxAngle);
            if (error != null) return null;

            return new AdvancedExportSettings
            {
                FilePrefix = txtFilePrefix.Text.Trim(),
                Channels = channels,
                ExportAzimuth = exportAzimuth,
                ExportPolar = exportPolar,
                AzimuthStep = ValidStep(azimuth, 180) ? azimuth : Settings.AzimuthStep,
                RadialStep = ValidStep(radial, 80) ? radial : Settings.RadialStep,
                PolarStep = ValidStep(polar, 80) ? polar : Settings.PolarStep,
                CircumferentialStep = ValidStep(circular, 360) ? circular : Settings.CircumferentialStep,
                DecimalPlaces = digits,
                EnableCrossSection = section,
                CrossSectionType = diameter ? CrossSectionType.Azimuth : CrossSectionType.Polar,
                CrossSectionAzimuthAngle = azimuthAngle is >= 0 and <= 180 ? azimuthAngle : Settings.CrossSectionAzimuthAngle,
                CrossSectionPolarAngle = polarAngle is >= 0 and <= 90 ? polarAngle : Settings.CrossSectionPolarAngle
            };
        }

        private static bool ValidStep(double value, double maximum) =>
            value >= ConoscopeExportService.MinimumStepDegrees && value <= maximum;

        private void ApplySettings(AdvancedExportSettings settings)
        {
            txtFilePrefix.Text = settings.FilePrefix;
            txtDecimalPlaces.Text = settings.DecimalPlaces.ToString(CultureInfo.InvariantCulture);
            txtAzimuthStep.Text = settings.AzimuthStep.ToString(CultureInfo.InvariantCulture);
            txtRadialStep.Text = settings.RadialStep.ToString(CultureInfo.InvariantCulture);
            txtPolarStep.Text = settings.PolarStep.ToString(CultureInfo.InvariantCulture);
            txtCircumferentialStep.Text = settings.CircumferentialStep.ToString(CultureInfo.InvariantCulture);
            txtCrossSectionAzimuthAngle.Text = settings.CrossSectionAzimuthAngle.ToString(CultureInfo.InvariantCulture);
            txtCrossSectionPolarAngle.Text = settings.CrossSectionPolarAngle.ToString(CultureInfo.InvariantCulture);

            ApplyChannelPreset(settings.Channels);

            chkExportAzimuth.IsChecked = settings.ExportAzimuth;
            chkExportPolar.IsChecked = settings.ExportPolar;
            chkEnableCrossSection.IsChecked = settings.EnableCrossSection;
            rbCrossSectionAzimuth.IsChecked = settings.CrossSectionType == CrossSectionType.Azimuth;
            rbCrossSectionPolar.IsChecked = settings.CrossSectionType == CrossSectionType.Polar;
            UpdateExportUiState();
        }

        private static AdvancedExportSettings NormalizeSettings(AdvancedExportSettings? settings, int defaultDecimalPlaces)
        {
            List<Core.ExportChannel> channels = settings?.Channels is { Count: > 0 }
                ? new List<Core.ExportChannel>(settings.Channels)
                : new List<Core.ExportChannel> { Core.ExportChannel.Y };

            bool exportAzimuth = settings?.ExportAzimuth ?? true;
            bool exportPolar = settings?.ExportPolar ?? false;
            CrossSectionType crossSectionType = settings?.CrossSectionType ?? CrossSectionType.Azimuth;
            double azimuthCrossSectionAngle = NormalizeValue(settings?.CrossSectionAzimuthAngle ?? 0, 0, 180, 0);
            double polarCrossSectionAngle = NormalizeValue(settings?.CrossSectionPolarAngle ?? 45, 0, 90, 45);

            return new AdvancedExportSettings
            {
                FilePrefix = string.IsNullOrWhiteSpace(settings?.FilePrefix) ? "Conoscope_Export" : settings.FilePrefix.Trim(),
                Channels = channels,
                ExportAzimuth = exportAzimuth,
                ExportPolar = exportPolar,
                AzimuthStep = NormalizeValue(settings?.AzimuthStep ?? 1, 0.1, 180, 1),
                RadialStep = NormalizeValue(settings?.RadialStep ?? 1, 0.1, 80, 1),
                PolarStep = NormalizeValue(settings?.PolarStep ?? 1, 0.1, 80, 1),
                CircumferentialStep = NormalizeValue(settings?.CircumferentialStep ?? 1, 0.1, 360, 1),
                DecimalPlaces = Math.Clamp(settings?.DecimalPlaces ?? defaultDecimalPlaces, 0, 8),
                EnableCrossSection = settings?.EnableCrossSection ?? false,
                CrossSectionType = crossSectionType,
                CrossSectionAzimuthAngle = azimuthCrossSectionAngle,
                CrossSectionPolarAngle = polarCrossSectionAngle
            };
        }

        private List<ExportChannel> CollectSelectedChannels()
        {
            List<ExportChannel> channels = new();
            foreach (CheckBox option in channelOptions.Children)
                if (option.IsChecked == true) channels.Add((ExportChannel)option.Tag);
            return channels;
        }

        private static bool TryParseDouble(string? text, out double value)
        {
            return (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
                || double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value)) && double.IsFinite(value);
        }

        private static double ParseDoubleOrDefault(string? text, double fallback)
        {
            if (TryParseDouble(text, out double value))
            {
                return value;
            }

            return fallback;
        }

        private static double NormalizeValue(double value, double min, double max, double fallback)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
            {
                return fallback;
            }

            return Math.Max(min, Math.Min(value, max));
        }

        private static string UiText(string key, string fallback)
        {
            return Properties.Resources.ResourceManager.GetString(key, CultureInfo.CurrentUICulture) ?? fallback;
        }

    }
}
