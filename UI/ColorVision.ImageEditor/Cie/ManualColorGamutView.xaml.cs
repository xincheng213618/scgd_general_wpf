using LocalizedText = global::ColorVision.ImageEditor.DisplayText;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace ColorVision.ImageEditor.Cie
{
    public partial class ManualColorGamutView : UserControl
    {
        private readonly List<StandardOption> standardOptions = new();
        private readonly ObservableCollection<ManualColorGamutResultRow> resultRows = new();
        private bool isInitialized;
        private bool isUpdatingText;
        private bool isUpdatingSelection;
        private CieDiagramKind CalculationPlane => GamutPlane.SelectedIndex == 1 ? CieDiagramKind.Cie1976uv : CieDiagramKind.Cie1931xy;

        public ManualColorGamutView()
        {
            InitializeComponent();
            SetBinding(BackgroundProperty, new Binding(nameof(Background)) { Source = CieDiagram, Mode = BindingMode.OneWay });
        }

        public void SetPrimary(string primary, CieChromaticity xy)
        {
            if (!xy.IsFinite || xy.X < 0 || xy.Y <= 0 || xy.X + xy.Y > 1)
                throw new ArgumentException("原色色坐标无效。");
            (TextBox x, TextBox y) = primary switch
            {
                "R" => (TextBoxRedX, TextBoxRedY),
                "G" => (TextBoxGreenX, TextBoxGreenY),
                "B" => (TextBoxBlueX, TextBoxBlueY),
                _ => throw new ArgumentException("请选择 R、G 或 B 原色。")
            };
            isUpdatingText = true;
            try
            {
                x.Text = xy.X.ToString("G17", CultureInfo.InvariantCulture);
                y.Text = xy.Y.ToString("G17", CultureInfo.InvariantCulture);
            }
            finally { isUpdatingText = false; }
            UpdateResult();
        }

        private void View_Initialized(object sender, EventArgs e)
        {
            standardOptions.AddRange(CieColorGamutStandards.All.Select(item => new StandardOption(item)));
            StandardOption? defaultOption = standardOptions.FirstOrDefault(item => string.Equals(item.Standard.Name, CieGamuts.SRgb.Name, StringComparison.Ordinal))
                ?? standardOptions.FirstOrDefault();
            if (defaultOption != null)
            {
                defaultOption.IsSelected = true;
            }

            ListBoxStandards.ItemsSource = standardOptions;
            ListBoxStandards.SelectedItem = defaultOption;
            ResultGrid.ItemsSource = resultRows;

            CieDiagram.SetDiagram(CieDiagramKind.Cie1931xy);
            CieDiagram.ShowCctReference = false;
            CieDiagram.ShowDaylightReference = false;
            CieDiagram.SetReferenceMarkers(Array.Empty<CieMarker>());

            ApplySelectedStandardToInputs();
            isInitialized = true;
            UpdateResult();
        }

        private void ListBoxStandards_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
        }

        private void GamutPlane_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (!isInitialized) return;
            CieDiagram.SetDiagram(CalculationPlane);
            UpdateResult();
        }

        private void ResultGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (isInitialized) RenderDiagram(resultRows.Select(r => r.Result).ToArray(), GetSelectedStandards());
        }

        private void StandardCheckBox_Changed(object sender, RoutedEventArgs e)
        {
            if (!isUpdatingSelection)
            {
                UpdateResult();
            }
        }

        private void CoordinateTextBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            UpdateResult();
        }

        private void ButtonSelectAll_Click(object sender, RoutedEventArgs e)
        {
            SetAllStandardsSelected(true);
        }

        private void ButtonClearSelection_Click(object sender, RoutedEventArgs e)
        {
            SetAllStandardsSelected(false);
        }

        private void ButtonApplyStandard_Click(object sender, RoutedEventArgs e)
        {
            ApplySelectedStandardToInputs();
            UpdateResult();
        }

        private void ButtonCalculate_Click(object sender, RoutedEventArgs e)
        {
            UpdateResult();
        }

        private void ButtonFit_Click(object sender, RoutedEventArgs e) => CieDiagram.ZoomUniform();

        private void ButtonZoomIn_Click(object sender, RoutedEventArgs e) => CieDiagram.Zoom(1.25);

        private void ButtonZoomOut_Click(object sender, RoutedEventArgs e) => CieDiagram.Zoom(0.8);

        private void ButtonExport_Click(object sender, RoutedEventArgs e)
        {
            ExportResults();
        }

        private void SetAllStandardsSelected(bool isSelected)
        {
            isUpdatingSelection = true;
            try
            {
                foreach (StandardOption option in standardOptions)
                {
                    option.IsSelected = isSelected;
                }
            }
            finally
            {
                isUpdatingSelection = false;
            }

            UpdateResult();
        }

        private void ApplySelectedStandardToInputs()
        {
            StandardOption? option = ListBoxStandards.SelectedItem as StandardOption
                ?? standardOptions.FirstOrDefault(item => item.IsSelected)
                ?? standardOptions.FirstOrDefault();
            if (option == null)
            {
                return;
            }

            isUpdatingText = true;
            try
            {
                SetPrimaryText(TextBoxRedX, TextBoxRedY, option.Standard.Red);
                SetPrimaryText(TextBoxGreenX, TextBoxGreenY, option.Standard.Green);
                SetPrimaryText(TextBoxBlueX, TextBoxBlueY, option.Standard.Blue);
            }
            finally
            {
                isUpdatingText = false;
            }
        }

        private void UpdateResult()
        {
            if (!isInitialized || isUpdatingText)
            {
                return;
            }

            CieColorGamutStandard[] standards = GetSelectedStandards();
            if (standards.Length == 0)
            {
                ClearResult("请选择至少一个标准色域。", standards);
                return;
            }

            if (!TryReadInput(out CieGamutPrimary red, out CieGamutPrimary green, out CieGamutPrimary blue, out string error))
            {
                ClearResult(error, standards);
                return;
            }

            try
            {
                List<CieColorGamutCalculationResult> results = standards
                    .Select(standard => DefaultCieColorGamutCalculator.Calculate(red, green, blue, standard))
                    .ToList();

                resultRows.Clear();
                for (int index = 0; index < results.Count; index++)
                {
                    resultRows.Add(new ManualColorGamutResultRow(index + 1, results[index], CalculationPlane));
                }

                double sampleArea = resultRows[0].Comparison.SampleArea;
                TextBlockSampleArea.Text = sampleArea.ToString("F6", CultureInfo.InvariantCulture);
                TextBlockResultCount.Text = resultRows.Count.ToString(CultureInfo.InvariantCulture);
                TextBlockCoverageRange.Text = resultRows.Count == 0
                    ? "-"
                    : $"{resultRows.Min(item => item.Comparison.AreaRatioPercent):F2}% - {resultRows.Max(item => item.Comparison.AreaRatioPercent):F2}%";
                TextBlockStatus.Foreground = Brushes.Gray;
                TextBlockStatus.Text = LocalizedText.Format($"{(CalculationPlane == CieDiagramKind.Cie1931xy ? "xy" : "u′v′")} 平面：面积比可超过 100%；覆盖率为交集 / 标准面积。选中结果行查看交集填充。");
                ButtonExport.IsEnabled = resultRows.Count > 0;
                RenderDiagram(results, standards);
                if (ResultGrid.SelectedItem == null && resultRows.Count > 0) ResultGrid.SelectedIndex = 0;
            }
            catch (Exception ex)
            {
                ClearResult(ex.Message, standards);
            }
        }

        private void ClearResult(string message, IReadOnlyList<CieColorGamutStandard> standards)
        {
            resultRows.Clear();
            TextBlockSampleArea.Text = "-";
            TextBlockResultCount.Text = "0";
            TextBlockCoverageRange.Text = "-";
            TextBlockStatus.Foreground = Brushes.IndianRed;
            TextBlockStatus.Text = message;
            ButtonExport.IsEnabled = false;
            RenderDiagram(Array.Empty<CieColorGamutCalculationResult>(), standards);
        }

        private CieColorGamutStandard[] GetSelectedStandards()
        {
            return standardOptions
                .Where(item => item.IsSelected)
                .Select(item => item.Standard)
                .ToArray();
        }

        private bool TryReadInput(
            out CieGamutPrimary red,
            out CieGamutPrimary green,
            out CieGamutPrimary blue,
            out string error)
        {
            red = default;
            green = default;
            blue = default;
            error = string.Empty;

            return TryReadPrimary("R", TextBoxRedX, TextBoxRedY, out red, out error)
                && TryReadPrimary("G", TextBoxGreenX, TextBoxGreenY, out green, out error)
                && TryReadPrimary("B", TextBoxBlueX, TextBoxBlueY, out blue, out error);
        }

        private static bool TryReadPrimary(string channel, TextBox xBox, TextBox yBox, out CieGamutPrimary primary, out string error)
        {
            primary = default;
            error = string.Empty;

            if (!TryParseDouble(xBox.Text, out double x) || !TryParseDouble(yBox.Text, out double y))
            {
                error = $"{channel} 坐标格式无效。";
                return false;
            }

            primary = new CieGamutPrimary(x, y);
            if (!primary.IsFinite)
            {
                error = $"{channel} 坐标不是有效数字。";
                return false;
            }

            // Standard colour spaces may contain imaginary primaries (e.g. ACEScg red).
            // Their finite coordinates are valid gamut geometry, not measured sample chromaticities.
            return true;
        }

        private static bool TryParseDouble(string? text, out double value)
        {
            if (double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value))
            {
                return true;
            }

            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }

        private static void SetPrimaryText(TextBox xBox, TextBox yBox, CieGamutPrimary primary)
        {
            xBox.Text = primary.X.ToString("F4", CultureInfo.InvariantCulture);
            yBox.Text = primary.Y.ToString("F4", CultureInfo.InvariantCulture);
        }

        private void RenderDiagram(IReadOnlyList<CieColorGamutCalculationResult> results, IReadOnlyList<CieColorGamutStandard> standards)
        {
            List<CieGamut> gamuts = new();
            foreach (CieColorGamutStandard standard in standards)
            {
                gamuts.Add(CreateStandardGamut(standard));
            }

            List<CieMarker> markers = new();
            CieColorGamutCalculationResult? firstResult = results.Count > 0 ? results[0] : null;
            if (firstResult != null)
            {
                gamuts.Add(CreateManualGamut(firstResult));
                markers.Add(new CieMarker("R", firstResult.Red.ToChromaticity(), Color.FromRgb(222, 71, 64)));
                markers.Add(new CieMarker("G", firstResult.Green.ToChromaticity(), Color.FromRgb(56, 166, 82)));
                markers.Add(new CieMarker("B", firstResult.Blue.ToChromaticity(), Color.FromRgb(60, 123, 246)));
            }

            if (ResultGrid.SelectedItem is ManualColorGamutResultRow selected && selected.Comparison.IntersectionXy.Count >= 3)
                gamuts.Add(new CieGamut("交集", selected.Comparison.IntersectionXy, Brushes.Teal, new SolidColorBrush(Color.FromArgb(65, 0, 128, 128))));

            CieDiagram.SetGamuts(gamuts);
            CieDiagram.SetMarkers(markers);
            CieDiagram.ClearSelection();
        }

        private void ExportResults()
        {
            if (resultRows.Count == 0)
            {
                ShowMessage("没有可导出的计算结果。", MessageBoxImage.Information);
                return;
            }

            SaveFileDialog dialog = new()
            {
                Filter = "CSV files (*.csv)|*.csv|All files (*.*)|*.*",
                DefaultExt = "csv",
                FileName = $"ManualColorGamut_{DateTime.Now:yyyyMMdd_HHmmss}.csv"
            };

            Window? owner = Window.GetWindow(this);
            bool? accepted = owner == null ? dialog.ShowDialog() : dialog.ShowDialog(owner);
            if (accepted != true)
            {
                return;
            }

            try
            {
                WriteCsv(dialog.FileName, BuildCsvRows());
                ShowMessage($"导出成功：{dialog.FileName}", MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                ShowMessage($"导出失败：{ex.Message}", MessageBoxImage.Error);
            }
        }

        private void ShowMessage(string message, MessageBoxImage image)
        {
            string title = Properties.Resources.Cie_Title;
            Window? owner = Window.GetWindow(this);
            if (owner == null)
            {
                MessageBox.Show(message, title, MessageBoxButton.OK, image);
                return;
            }

            MessageBox.Show(owner, message, title, MessageBoxButton.OK, image);
        }

        private IEnumerable<IReadOnlyList<string>> BuildCsvRows()
        {
            yield return new[]
            {
                "Standard",
                "Redx",
                "Redy",
                "Greenx",
                "Greeny",
                "Bluex",
                "Bluey",
                "StandardRedx",
                "StandardRedy",
                "StandardGreenx",
                "StandardGreeny",
                "StandardBluex",
                "StandardBluey",
                "SampleArea",
                "StandardArea",
                "AreaRatio(%)",
                "Coverage(%)",
                "IntersectionArea",
                "CoordinatePlane"
            };

            foreach (ManualColorGamutResultRow row in resultRows)
            {
                CieColorGamutCalculationResult result = row.Result;
                yield return new[]
                {
                    result.Standard.Name,
                    FormatDouble(result.Red.X),
                    FormatDouble(result.Red.Y),
                    FormatDouble(result.Green.X),
                    FormatDouble(result.Green.Y),
                    FormatDouble(result.Blue.X),
                    FormatDouble(result.Blue.Y),
                    FormatDouble(result.Standard.Red.X),
                    FormatDouble(result.Standard.Red.Y),
                    FormatDouble(result.Standard.Green.X),
                    FormatDouble(result.Standard.Green.Y),
                    FormatDouble(result.Standard.Blue.X),
                    FormatDouble(result.Standard.Blue.Y),
                    FormatDouble(row.Comparison.SampleArea),
                    FormatDouble(row.Comparison.ReferenceArea),
                    FormatDouble(row.Comparison.AreaRatioPercent),
                    FormatDouble(row.Comparison.CoveragePercent),
                    FormatDouble(row.Comparison.IntersectionArea),
                    CalculationPlane.ToString()
                };
            }
        }

        private static void WriteCsv(string filePath, IEnumerable<IReadOnlyList<string>> rows)
        {
            StringBuilder builder = new();
            foreach (IReadOnlyList<string> row in rows)
            {
                AppendCsvLine(builder, row);
            }

            File.WriteAllText(filePath, builder.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        }

        private static void AppendCsvLine(StringBuilder builder, IReadOnlyList<string> values)
        {
            for (int index = 0; index < values.Count; index++)
            {
                if (index > 0)
                {
                    builder.Append(',');
                }

                builder.Append(EscapeCsvField(values[index]));
            }

            builder.AppendLine();
        }

        private static string EscapeCsvField(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            if (!value.Contains(',') && !value.Contains('"') && !value.Contains('\r') && !value.Contains('\n'))
            {
                return value;
            }

            return $"\"{value.Replace("\"", "\"\"")}\"";
        }

        private static string FormatDouble(double value)
        {
            return value.ToString("F6", CultureInfo.InvariantCulture);
        }

        private static CieGamut CreateStandardGamut(CieColorGamutStandard standard)
        {
            CieGamut? defaultGamut = CieGamuts.Defaults.FirstOrDefault(item => string.Equals(item.Name, standard.Name, StringComparison.Ordinal));
            if (defaultGamut != null)
            {
                return defaultGamut;
            }

            return new CieGamut(
                standard.Name,
                new[]
                {
                    standard.Red.ToChromaticity(),
                    standard.Green.ToChromaticity(),
                    standard.Blue.ToChromaticity()
                },
                Brushes.DimGray,
                new SolidColorBrush(Color.FromArgb(22, 64, 64, 64)));
        }

        private static CieGamut CreateManualGamut(CieColorGamutCalculationResult result)
        {
            Color accent = Color.FromRgb(255, 140, 66);
            SolidColorBrush stroke = new(accent);
            SolidColorBrush fill = new(Color.FromArgb(30, accent.R, accent.G, accent.B));
            return new CieGamut(
                "手动输入",
                new[]
                {
                    result.Red.ToChromaticity(),
                    result.Green.ToChromaticity(),
                    result.Blue.ToChromaticity()
                },
                stroke,
                fill);
        }

        private sealed class StandardOption : INotifyPropertyChanged
        {
            private bool isSelected;

            public StandardOption(CieColorGamutStandard standard)
            {
                Standard = standard;
            }

            public event PropertyChangedEventHandler? PropertyChanged;

            public CieColorGamutStandard Standard { get; }

            public bool IsSelected
            {
                get => isSelected;
                set
                {
                    if (isSelected == value)
                    {
                        return;
                    }

                    isSelected = value;
                    OnPropertyChanged();
                }
            }

            private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
            }
        }

        private sealed class ManualColorGamutResultRow
        {
            public ManualColorGamutResultRow(int index, CieColorGamutCalculationResult result, CieDiagramKind plane)
            {
                Index = index;
                Result = result;
                Comparison = CieGamutGeometry.Compare(new[] { result.Red.ToChromaticity(), result.Green.ToChromaticity(), result.Blue.ToChromaticity() },
                    new[] { result.Standard.Red.ToChromaticity(), result.Standard.Green.ToChromaticity(), result.Standard.Blue.ToChromaticity() }, plane);
            }

            public int Index { get; }
            public CieColorGamutCalculationResult Result { get; }
            public CieGamutComparison Comparison { get; }
            public string StandardName => Result.Standard.Name;
            public string SampleAreaDisplay => Comparison.SampleArea.ToString("F6", CultureInfo.InvariantCulture);
            public string StandardAreaDisplay => Comparison.ReferenceArea.ToString("F6", CultureInfo.InvariantCulture);
            public string CoverageDisplay => Comparison.AreaRatioPercent.ToString("F2", CultureInfo.InvariantCulture);
            public string ActualCoverageDisplay => Comparison.CoveragePercent.ToString("F2", CultureInfo.InvariantCulture);
            public string IntersectionDisplay => Comparison.IntersectionArea.ToString("F6", CultureInfo.InvariantCulture);
            public string RedDisplay => FormatPrimary(Result.Red);
            public string GreenDisplay => FormatPrimary(Result.Green);
            public string BlueDisplay => FormatPrimary(Result.Blue);

            private static string FormatPrimary(CieGamutPrimary primary)
            {
                return $"({primary.X:F4}, {primary.Y:F4})";
            }
        }
    }
}
