using ColorVision.ImageEditor.Draw;
using ColorVision.Themes;
using cvColorVision;
#pragma warning disable CA1805,CA1859,CS8604
using ColorVision.Common.Utilities;
using ColorVision.Database;
using ColorVision.Engine.Services.Devices.Spectrum.Configs;
using ColorVision.Engine.Services.Devices.Spectrum.Dao;
using ColorVision.UI.Sorts;
using ScottPlot;
using SqlSugar;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;

namespace ColorVision.Engine.Services.Devices.Spectrum.Views
{
    internal sealed class SpectrumExposureConverter : IMultiValueConverter
    {
        private sealed record Indicator(string Text, string Symbol, string Color);
        private static readonly Indicator Unknown = new("—", "", "Transparent");

        public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
        {
            if (values is not [ViewResultSpectrum { IpPercent: double ip }, double lower, double upper, _] ||
                !ViewSpectrumConfig.AreExposureThresholdsValid(lower, upper))
                return Unknown;

            // The workspace background and accent can both be customized independently of the theme.
            bool dark = values[3] is System.Windows.Media.Color bg && bg.R * .2126 + bg.G * .7152 + bg.B * .0722 < 128;
            if (ip > upper) return new Indicator(EngineLocalization.Get("过曝"), "▲", dark ? "#FF7981" : "#C52638");
            if (ip < lower) return new Indicator(EngineLocalization.Get("欠曝"), "▼", dark ? "#74BCFF" : "#125FC5");
            return new Indicator(EngineLocalization.Get("正常"), "●", dark ? "#4AD596" : "#087647");
        }

        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }

    public class BoolToWidthConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            bool isVisible = (bool)value;
            // If parameter is "Inverse", flip the logic
            if (parameter != null && parameter.ToString() == "Inverse")
            {
                isVisible = !isVisible;
            }

            return isVisible ? double.NaN : 0.0; // double.NaN is equivalent to "Auto"
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            throw new NotImplementedException();
        }
    }
    /// <summary>
    /// ViewSpectrum.xaml 的交互逻辑
    /// </summary>
    public partial class ViewSpectrum : UserControl, IDisposable
    {
        private const string HistorySourceChanged = "光谱仪或结果来源已更改，请重新打开历史结果。";
        public ObservableCollection<ViewResultSpectrum> ViewResults { get; set; } = new HistoryRows();
        public static ViewSpectrumConfig Config => ViewSpectrumConfig.Instance;

        public DisplaySpectrumConfig DisplayConfig => Device.DisplayConfig;
        public DeviceSpectrum Device { get; set; }
        private bool _initializationStarted;
        private bool _isInitialized;
        private bool _isDisposed;
        private CancellationTokenSource? _historyQueryCancellation;

        public ViewSpectrum(DeviceSpectrum device) : this(device, false) { }

        internal ViewSpectrum(DeviceSpectrum device, bool deferInitialization)
        {
            Device = device;
            Loaded += View_Loaded;
            IsVisibleChanged += View_IsVisibleChanged;
            if (!deferInitialization)
                EnsureInitialized();
        }

        private void View_Loaded(object sender, RoutedEventArgs e)
        {
            if (IsVisible) EnsureInitialized();
        }

        private void View_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (IsLoaded && IsVisible) EnsureInitialized();
        }

        internal void EnsureInitialized()
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.Invoke(EnsureInitialized);
                return;
            }
            if (_initializationStarted || _isDisposed) return;
            _initializationStarted = true;
            Loaded -= View_Loaded;
            IsVisibleChanged -= View_IsVisibleChanged;
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            // Establish the view context before bindings can inherit the dock host's configuration.
            DataContext = this;
            InitializeComponent();
            UserControl_Initialized(this, EventArgs.Empty);
            log4net.LogManager.GetLogger(typeof(ViewSpectrum)).Info($"Device view initialized. View={nameof(ViewSpectrum)}, Duration={stopwatch.ElapsedMilliseconds}ms.");
        }

        private void UserControl_Initialized(object sender, EventArgs e)
        {
            if (_isInitialized) return;
            _isInitialized = true;
            TextBox TextBox1 = new() { Width = 10, Background = System.Windows.Media.Brushes.Transparent, BorderThickness = new Thickness(0), Foreground = System.Windows.Media.Brushes.Transparent };
            Grid.SetColumn(TextBox1, 0);
            Grid.SetRow(TextBox1, 0);
            MainGrid.Children.Insert(0, TextBox1);
            MouseDown += (s, e) =>
            {
                TextBox1.Focus();
            };

            listView1.ItemsSource = ViewResults;

            string title = ColorVision.Engine.Properties.Resources.RelativeSpectrumCurve;
            wpfplot1.Plot.XLabel(ColorVision.Engine.Properties.Resources.WavelengthNm);
            wpfplot1.Plot.YLabel(ColorVision.Engine.Properties.Resources.RelativeSpectrum);
            wpfplot1.Plot.Axes.Title.Label.Text = title;
            wpfplot1.Plot.Axes.Title.Label.FontName = Fonts.Detect(title);
            wpfplot1.Plot.Axes.Title.Label.Text = title;
            wpfplot1.Plot.Axes.Left.Label.FontName = Fonts.Detect(title);
            wpfplot1.Plot.Axes.Bottom.Label.FontName = Fonts.Detect(title);

            wpfplot1.Plot.Axes.SetLimitsX(380, 780);
            wpfplot1.Plot.Axes.SetLimitsY(-0.05, 1);
            wpfplot1.Plot.Axes.Bottom.Min = 380;
            wpfplot1.Plot.Axes.Bottom.Max = 780;
            wpfplot1.Plot.Axes.Left.Min = -0.05;
            wpfplot1.Plot.Axes.Left.Max = 1;

            string titleAbsolute = ColorVision.Engine.Properties.Resources.AbsoluteSpectrumCurve;
            wpfplot2.Plot.XLabel(ColorVision.Engine.Properties.Resources.WavelengthNm);
            UpdateAbsoluteAxis(DisplayConfig.IsLuminousFluxMode);
            wpfplot2.Plot.Axes.Title.Label.Text = titleAbsolute;
            wpfplot2.Plot.Axes.Title.Label.FontName = Fonts.Detect(titleAbsolute);
            wpfplot2.Plot.Axes.Left.Label.FontName = Fonts.Detect(titleAbsolute);
            wpfplot2.Plot.Axes.Bottom.Label.FontName = Fonts.Detect(titleAbsolute);

            wpfplot2.Plot.Axes.SetLimitsX(380, 780);
            wpfplot2.Plot.Axes.Bottom.Min = 380;
            wpfplot2.Plot.Axes.Bottom.Max = 780;

            if (listView1.View is GridView gridView)
            {
                GridViewColumnVisibility.AddGridViewColumn(gridView.Columns, GridViewColumnVisibilitys);
                ViewSpectrumConfig.Instance.GridViewColumnVisibilitys.CopyToGridView(GridViewColumnVisibilitys);
                ViewSpectrumConfig.Instance.GridViewColumnVisibilitys = GridViewColumnVisibilitys;
                ApplyColorRenderingColumnVisibility();
                GridViewColumnVisibility.AdjustGridViewColumnAuto(gridView.Columns, GridViewColumnVisibilitys);
            }
            listView1.CommandBindings.Add(new CommandBinding(ApplicationCommands.Delete, (s, e) => Delete(), (s, e) => e.CanExecute = listView1.SelectedIndex > -1));
            listView1.CommandBindings.Add(new CommandBinding(ApplicationCommands.SelectAll, (s, e) => listView1.SelectAll(), (s, e) => e.CanExecute = true));
            listView1.CommandBindings.Add(new CommandBinding(ApplicationCommands.Copy, CopySpectrum, (s, e) => e.CanExecute = true));
            listView1.CommandBindings.Add(new CommandBinding(ApplicationCommands.Save, Button_Click,(s, e) => e.CanExecute = true));

            DisplayConfig_IsIsLuminousFluxModeChanged();
            DisplayConfig.IsIsLuminousFluxModeChanged += LuminousFluxModeChanged;
            PropertyChangedEventManager.AddHandler(Config, SpectrumConfig_PropertyChanged, nameof(ViewSpectrumConfig.IsShowSpectrumFill));
            PropertyChangedEventManager.AddHandler(Config, ColorRenderingConfig_PropertyChanged, nameof(ViewSpectrumConfig.IsShowColorRendering));
            ThemeManager.Current.CurrentUIThemeChanged += ApplySpectrumTheme;
            ApplySpectrumTheme(ThemeManager.Current.CurrentUITheme);
            InitializeSpectrumAnalysis();
        }

        private void LuminousFluxModeChanged(object? sender, bool value) => DisplayConfig_IsIsLuminousFluxModeChanged();

        public void Dispose()
        {
            if (!Dispatcher.CheckAccess()) { Dispatcher.Invoke(Dispose); return; }
            if (_isDisposed) return;
            _isDisposed = true;
            CancelHistoryQuery();
            StopHistoryDetails();
            Loaded -= View_Loaded;
            IsVisibleChanged -= View_IsVisibleChanged;
            if (_isInitialized)
            {
                DisplayConfig.IsIsLuminousFluxModeChanged -= LuminousFluxModeChanged;
                PropertyChangedEventManager.RemoveHandler(Config, SpectrumConfig_PropertyChanged, nameof(ViewSpectrumConfig.IsShowSpectrumFill));
                PropertyChangedEventManager.RemoveHandler(Config, ColorRenderingConfig_PropertyChanged, nameof(ViewSpectrumConfig.IsShowColorRendering));
                ThemeManager.Current.CurrentUIThemeChanged -= ApplySpectrumTheme;
            }
            relativeCursor?.Dispose();
            absoluteCursor?.Dispose();
            relativeCursor = null;
            absoluteCursor = null;
            if (ReferenceEquals(Config.GridViewColumnVisibilitys, GridViewColumnVisibilitys))
                Config.GridViewColumnVisibilitys = new ObservableCollection<GridViewColumnVisibility>(GridViewColumnVisibilitys.Select(column =>
                    new GridViewColumnVisibility { ColumnName = column.ColumnName, IsVisible = column.IsVisible, IsSortD = column.IsSortD }));
            if (listView1 != null)
            {
                listView1.SelectionChanged -= listView1_SelectionChanged;
                listView1.PreviewKeyDown -= listView1_PreviewKeyDown;
                BindingOperations.ClearAllBindings(listView1);
                listView1.ItemsSource = null;
                listView1.ContextMenu = null;
                listView1.CommandBindings.Clear();
            }
            ViewResults.Clear();
            spectrumSeries.Clear();
            if (_isInitialized)
            {
                wpfplot1.Plot.Clear();
                wpfplot2.Plot.Clear();
            }
            DataContext = null;
            Content = null;
            GC.SuppressFinalize(this);
        }

        private void DisplayConfig_IsIsLuminousFluxModeChanged()
        {
            bool isLuminousFluxMode = DisplayConfig.IsLuminousFluxMode;

            if (IsShowingAbsoluteSpectrum && listView1.SelectedItem != null) DrawPlot();
            else UpdateAbsoluteAxis((listView1.SelectedItem as ViewResultSpectrum)?.AcquisitionFluxMode ?? isLuminousFluxMode);

            SetColumnVisibility(new[] { EqeColumn, LuminousFluxColumn, RadiantFluxColumn, LuminousEfficacyColumn, VoltageColumn, CurrentColumn }, isLuminousFluxMode);
            SetColumnVisibility(new[] { LvColumn }, !isLuminousFluxMode);

            if (listView1.View is GridView gridView)
            {
                GridViewColumnVisibility.AdjustGridViewColumn(gridView.Columns, GridViewColumnVisibilitys);

            }

        }

        private void SetColumnVisibility(IEnumerable<GridViewColumn> columns, bool isVisible)
        {
            HashSet<GridViewColumn> targetColumns = new(columns);

            foreach (var item in GridViewColumnVisibilitys)
            {
                if (targetColumns.Contains(item.GridViewColumn))
                {
                    item.IsVisible = isVisible;
                }
            }
        }

        private void ColorRenderingConfig_PropertyChanged(object? sender, PropertyChangedEventArgs e)
            => Dispatcher.Invoke(ApplyColorRenderingColumnVisibility);

        private void ApplyColorRenderingColumnVisibility()
        {
            if (listView1.View is not GridView gridView) return;

            HashSet<GridViewColumn> columns =
            [
                RaColumn, R1Column, R2Column, R3Column, R4Column, R5Column, R6Column, R7Column, R8Column,
                R9Column, R10Column, R11Column, R12Column, R13Column, R14Column, R15Column, RenderingStatusColumn
            ];
            bool hideColumns = !Config.IsShowColorRendering;
            foreach (var column in GridViewColumnVisibilitys)
                if (columns.Contains(column.GridViewColumn))
                    column.IsSuppressed = hideColumns;

            GridViewColumnVisibility.AdjustGridViewColumn(gridView.Columns, GridViewColumnVisibilitys);
        }

        private void Delete()
        {
            var selected = listView1.SelectedItems.Cast<ViewResultSpectrum>().ToArray();
            if (selected.Length > 0) CancelHistoryQuery();
            foreach (var result in selected)
            {
                _historyDetails?.Remove(result);
                ViewResults.Remove(result);
            }
            if (ViewResults.Count == 0) Clear();
            else
            {
                if (listView1.SelectedIndex < 0) listView1.SelectedIndex = 0;
                DrawPlot();
            }
        }


        public ObservableCollection<GridViewColumnVisibility> GridViewColumnVisibilitys { get; set; } = new ObservableCollection<GridViewColumnVisibility>();



        private void ContextMenu_Opened(object sender, RoutedEventArgs e)
        {
            if (sender is not ContextMenu contextMenu || listView1.View is not GridView gridView) return;
            if (contextMenu.Items.Count == 0)
                GridViewColumnVisibility.GenContentMenuGridViewColumn(contextMenu, gridView.Columns, GridViewColumnVisibilitys);
            foreach (var item in contextMenu.Items.OfType<MenuItem>())
            {
                if (BindingOperations.GetBinding(item, MenuItem.IsCheckedProperty)?.Source is GridViewColumnVisibility column)
                {
                    bool isFluxOnly = column.GridViewColumn == VoltageColumn || column.GridViewColumn == CurrentColumn;
                    item.Visibility = column.IsSuppressed || (isFluxOnly && !DisplayConfig.IsLuminousFluxMode)
                        ? Visibility.Collapsed : Visibility.Visible;
                }
            }
        }



        private async void Button_Click(object sender, RoutedEventArgs e)
        {
            var selectedResults = GetSpectrumExportResults(sender);
            if (selectedResults.Length == 0)
            {
                MessageBox.Show("SelectDataFirst");
                return;
            }


            bool fluxMode = selectedResults.Any(result => result.AcquisitionFluxMode ?? DisplayConfig.IsLuminousFluxMode);
            using var dialog = new System.Windows.Forms.SaveFileDialog();
            dialog.Filter = "CSV files (*.csv) | *.csv";
            dialog.FileName = (fluxMode ? "EQE" : "SpectrometerExport") + DateTime.Now.ToString("yyyy-MM-dd-HH-mm-ss");
            dialog.RestoreDirectory = true;
            if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
            if (!await EnsureHistoryDetailsAsync(selectedResults)) return;

            string fileName = dialog.FileName;
            try
            {
                await Task.Run(() =>
                {
                    if (fluxMode) SpectrumCsvExportHelper.ExportLuminousFluxMode(fileName, selectedResults);
                    else SpectrumCsvExportHelper.ExportLuminanceMode(fileName, selectedResults);
                });
            }
            catch (Exception error) { MessageBox.Show(EngineLocalization.Format($"导出失败：{error.GetBaseException().Message}")); }
        }

        private readonly SpectrumPlotSeries<ViewResultSpectrum> spectrumSeries = new();
        private bool MulComparison;
        private Color spectrumCurveColor = Color.FromHex("#303030");

        private void listView1_SelectionChanged(object sender, SelectionChangedEventArgs e) => DrawPlot();

        private void ApplySpectrumTheme(Theme theme)
        {
            foreach (var control in new[] { wpfplot1, wpfplot2 })
            {
                spectrumCurveColor = SpectrumPlotStyle.ApplyTheme(control.Plot, theme == Theme.Dark);
                control.Refresh();
            }
            if (listView1.SelectedItem != null) DrawPlot();
        }

        private SpectrumPlotData PlotData(ViewResultSpectrum result) => new(result.fPL, result.fSpect1, result.fInterval,
            result.fPlambda, result.AcquisitionFluxMode ?? DisplayConfig.IsLuminousFluxMode, result.SpectrumRevision);

        private void UpdateAbsoluteAxis(bool flux, int skipped = 0)
        {
            wpfplot2.Plot.YLabel($"{ColorVision.Engine.Properties.Resources.AbsoluteSpectrum} ({SpectrumPlotData.AbsoluteUnit(flux)})");
            wpfplot2.Plot.Axes.Title.Label.Text = ColorVision.Engine.Properties.Resources.AbsoluteSpectrumCurve
                + (skipped > 0 ? string.Format(EngineLocalization.Get("（已隐藏 {0} 条不同单位的曲线）"), skipped) : string.Empty);
        }

        private void DrawPlot()
        {
            if (!_isInitialized || _isDisposed) return;
            if (listView1.SelectedItem is not ViewResultSpectrum selected)
            {
                ClearPlot();
                return;
            }
            if (selected.NeedsHistoryDetails)
            {
                ClearPlot();
                if (selected.HistoryDetailError is { } error) HistoryStatus.Text = error;
                else RequestHistoryRow(selected);
                return;
            }
            bool absolute = IsShowingAbsoluteSpectrum;
            var control = absolute ? wpfplot2 : wpfplot1;
            if (selected.fSpect2 > selected.fSpect1)
                control.Plot.Axes.SetLimitsX(selected.fSpect1, selected.fSpect2);
            int skipped = spectrumSeries.Draw(control.Plot, selected, MulComparison ? ViewResults : null, PlotData,
                absolute, spectrumCurveColor, Config.IsShowSpectrumFill ? GetSpectrumFillColor : null, lineWidth: 1.2f, highlightWidth: 2);
            UpdateAbsoluteAxis(PlotData(selected).FluxMode, skipped);
            UpdateSpectrumCursors(selected, absolute);
            control.Refresh();
        }

        private void SpectrumConfig_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (Dispatcher.CheckAccess()) DrawPlot();
            else _ = Dispatcher.BeginInvoke(DrawPlot);
        }

        // The display palette is device-independent and uses the same steps as the plot fill.
        private static readonly Lazy<Color[]> SpectrumFillColors = new(() =>
            Enumerable.Range(0, 201).Select(index => GetSpectrumColor(380 + 2 * index)).ToArray());

        private static Color GetSpectrumFillColor(double wavelength)
        {
            double index = (wavelength - 380) / 2;
            return index >= 0 && index < 201 && index == (int)index
                ? SpectrumFillColors.Value[(int)index]
                : GetSpectrumColor(wavelength);
        }

        private static Color GetSpectrumColor(double wavelength)
        {
            var rgb = SpectrumChromaticity.DisplayRgb(wavelength);
            return new Color(rgb.red, rgb.green, rgb.blue);
        }

        private bool IsShowingAbsoluteSpectrum { get; set; } = false;

        private async void Button1_Click(object sender, RoutedEventArgs e)
        {
            bool compare = ToggleSpectrumComparison.IsChecked == true;
            if (compare && !await EnsureHistoryDetailsAsync(ViewResults.ToArray()))
            {
                ToggleSpectrumComparison.IsChecked = false;
                return;
            }
            MulComparison = ToggleSpectrumComparison.IsChecked == true;
            if (listView1.SelectedIndex <= -1)
            {
                if (listView1.Items.Count == 0)
                    return;
                listView1.SelectedIndex = 0;
            }
            DrawPlot();
        }

        private void ToggleSpectrumType_Click(object sender, RoutedEventArgs e)
        {
            IsShowingAbsoluteSpectrum = !IsShowingAbsoluteSpectrum;
            
            if (IsShowingAbsoluteSpectrum)
            {
                wpfplot1.Visibility = Visibility.Collapsed;
                wpfplot2.Visibility = Visibility.Visible;
                SpectrumTypeText.Text = ColorVision.Engine.Properties.Resources.Absolute;
            }
            else
            {
                wpfplot1.Visibility = Visibility.Visible;
                wpfplot2.Visibility = Visibility.Collapsed;
                SpectrumTypeText.Text = ColorVision.Engine.Properties.Resources.Relative;
            }
            
            DrawPlot();
        }


        private void Button2_Click(object sender, RoutedEventArgs e) => Clear();

        private void listView1_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Delete && listView1.SelectedIndex >= 0)
            {
                Delete();
                e.Handled = true;
            }
        }

        private void GridSplitter_DragCompleted(object sender, DragCompletedEventArgs e)
        {
            if (!Config.IsShowListView) return;
            Config.Height = Math.Max(50, ListRow2.ActualHeight - ResultToolbar.ActualHeight);
            ListRow2.Height = GridLength.Auto;
            ListRow1.Height = new GridLength(1, GridUnitType.Star);
        }



        public void Clear()
        {
            CancelHistoryQuery();
            StopHistoryDetails();
            ViewResults.Clear();
            ClearPlot();
        }

        private void ClearPlot()
        {
            spectrumSeries.Clear();
            if (!_isInitialized || _isDisposed) return;
            UpdateAbsoluteAxis(DisplayConfig.IsLuminousFluxMode);
            relativeCursor?.Clear();
            absoluteCursor?.Clear();
            wpfplot1.Refresh();
            wpfplot2.Refresh();
        }

        public void AddViewResultSpectrum(ViewResultSpectrum viewResultSpectrum)
        {
            if (_isDisposed) return;
            EnsureInitialized();
            ViewResults.Insert(0, viewResultSpectrum);
            if (Config.AutoRefreshView)
            {
                listView1.SelectedItem = viewResultSpectrum;
                listView1.ScrollIntoView(viewResultSpectrum);
            }
            else if (MulComparison) DrawPlot();
        }

        private void ReplaceHistoryResults(IReadOnlyList<ViewResultSpectrum> results, HistoryDetails? details = null)
        {
            CancelHistoryQuery();
            StopHistoryDetails();
            _historyDetails = details;
            if (details != null)
            {
                // Comparing every curve is an explicit request to fetch the entire new result set.
                MulComparison = false;
                ToggleSpectrumComparison.IsChecked = false;
            }
            // Reset the old viewport before WPF realizes rows for the replacement list.
            if (listView1.IsLoaded && ViewResults.Count > 0)
                System.Windows.Media.ViewHelper.FindVisualChild<VirtualizingStackPanel>(listView1)?.SetVerticalOffset(0);
            if (ViewResults is HistoryRows rows) rows.Replace(results);
            else
            {
                ViewResults.Clear();
                foreach (var result in results) ViewResults.Add(result);
            }
            if (ViewResults.Count > 0)
            {
                listView1.SelectedIndex = 0;
                listView1.ScrollIntoView(ViewResults[0]);
            }
        }

        private async void Inquire_Click(object sender, RoutedEventArgs e)
        {
            try { await LoadRecentHistoryAsync(); }
            catch (Exception error) { ReportHistoryFailure(error); }
        }

        internal async Task LoadRecentHistoryAsync()
        {
            Dispatcher.VerifyAccess();
            var target = CaptureHistoryTarget();
            bool fluxMode = target.Owner.DisplayConfig.IsLuminousFluxMode;
            double? minimumLuminance = ViewResultSpectrum.GetMinimumLuminance();
            CancellationToken cancellation = BeginHistoryQuery();

            bool CanApply() => !cancellation.IsCancellationRequested && OwnsHistoryTarget(target)
                && fluxMode == target.Owner.DisplayConfig.IsLuminousFluxMode;

            try
            {
                var results = await Task.Run(() =>
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (!target.Endpoint.IsCurrent) return Array.Empty<ViewResultSpectrum>();
                    using var db = target.Endpoint.CreateDbClient();
                    var query = db.Queryable<SpectumResultEntity>().Where(row => row.DataType == fluxMode).OrderBy(row => row.Id, OrderByType.Desc);
                    var rows = query.Take(ViewConfigBase.RecentQueryCount).ToList();
                    return MaterializeHistoryRows(rows, target, minimumLuminance, cancellation).ToArray();
                }, cancellation);
                if (CanApply()) ReplaceHistoryResults(results);
            }
            catch (Exception) when (!CanApply()) { }
            finally { FinishHistoryQuery(cancellation); }
        }

        private void SearchAdvanced_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                using var query = CreateAdvancedHistoryQuery();
                GenericQueryWindow.ShowFor(query, new()
                {
                    Title = Properties.Resources.Spectrometer,
                    QuickFields = [nameof(SpectumResultEntity.BatchId), nameof(SpectumResultEntity.DeviceCode)]
                });
            }
            catch (Exception error) { ReportHistoryFailure(error); }
        }

        internal SpectrumHistoryQuery CreateAdvancedHistoryQuery()
        {
            var target = CaptureHistoryTarget();
            void RequireTarget()
            {
                if (!OwnsHistoryTarget(target)) throw new InvalidOperationException(EngineLocalization.Get(HistorySourceChanged));
            }

            double? minimumLuminance = null;
            var summaries = new List<ViewResultSpectrum>();
            var query = new SpectrumHistoryQuery(target.Endpoint.CreateDbClient(), summaries, this, RequireTarget)
            {
                CreateBaseQuery = client => client.Queryable<SpectumResultEntity>()
                    .IgnoreColumns(row => new { row.fPL, row.fPL_file_name, row.fRi, row.CieDataEx, row.Params }),
                BackgroundQueryClientFactory = () =>
                {
                    if (!target.Endpoint.IsCurrent) throw new InvalidOperationException(EngineLocalization.Get(HistorySourceChanged));
                    return target.Endpoint.CreateDbClient();
                }
            };
            query.PreQuery += (_, _) =>
            {
                RequireTarget();
                query.Request = BeginHistoryQuery();
                var cancellation = query.Request;
                minimumLuminance = ViewResultSpectrum.GetMinimumLuminance();
                query.BatchConverter = rows => rows.Select(row =>
                {
                    cancellation.ThrowIfCancellationRequested();
                    return ViewResultSpectrum.CreateHistorySummary(row, minimumLuminance);
                });
            };
            query.QueryCompleted += (_, args) =>
            {
                query.Request.ThrowIfCancellationRequested();
                RequireTarget();
                ReplaceHistoryResults(summaries, new HistoryDetails(this, target, minimumLuminance, summaries));
                log4net.LogManager.GetLogger(typeof(ViewSpectrum)).InfoFormat(
                    "Spectrum history loaded {0} summaries in {1} ms; details on demand.", summaries.Count, args.Elapsed.TotalMilliseconds);
            };
            return query;
        }

        internal sealed class SpectrumHistoryQuery(SqlSugarClient db, IList<ViewResultSpectrum> results, ViewSpectrum view, Action requireTarget)
            : GenericQuery<SpectumResultEntity, ViewResultSpectrum>(db, results, row => new ViewResultSpectrum(row)), IDisposable
        {
            internal CancellationToken Request { get; set; }

            public void Dispose()
            {
                view.FinishHistoryQuery(Request);
                Db.Dispose();
            }

            public override void DeleteAll()
            {
                if (IsReadOnly) return;
                requireTarget();
                view.CancelHistoryQuery();
                base.DeleteAll();
                view.StopHistoryDetails();
            }

            public override void TruncateTable()
            {
                if (IsReadOnly) return;
                requireTarget();
                view.CancelHistoryQuery();
                base.TruncateTable();
                view.StopHistoryDetails();
            }
        }

        private static IEnumerable<ViewResultSpectrum> MaterializeHistoryRows(IEnumerable<SpectumResultEntity> rows,
            HistoryTarget target, double? minimumLuminance, CancellationToken cancellation)
        {
            foreach (SpectumResultEntity row in rows)
            {
                cancellation.ThrowIfCancellationRequested();
                if (!target.Endpoint.IsCurrent) throw new InvalidOperationException(EngineLocalization.Get(HistorySourceChanged));
                yield return ViewResultSpectrum.CreateHistoryRow(row, minimumLuminance, target.GetFileRoots(row.DeviceCode));
            }
        }

        private HistoryTarget CaptureHistoryTarget()
        {
            Dispatcher.VerifyAccess();
            DeviceSpectrum owner = Device;
            ObjectDisposedException.ThrowIf(_isDisposed || owner.IsDisposed, this);
            if (owner.ResultDatabaseEndpoint is not { IsCurrent: true } endpoint)
                throw new InvalidOperationException(EngineLocalization.Get("数据库未连接，无法查询光谱结果。"));
            var ownerFileRoots = owner.CaptureSpectrumMeasurementFileRoots();
            var devices = (ServiceManager.Current?.DeviceServices.OfType<DeviceSpectrum>() ?? [])
                .Where(device => !device.IsDisposed)
                .Append(owner).Distinct();
            var rootsByCode = devices.Where(device => !string.IsNullOrWhiteSpace(device.Code))
                .GroupBy(device => device.Code, StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Count() == 1)
                .ToDictionary(group => group.Key,
                    group => ReferenceEquals(group.First(), owner) ? ownerFileRoots : group.First().CaptureSpectrumMeasurementFileRoots(),
                    StringComparer.OrdinalIgnoreCase);
            var sharedRoots = ownerFileRoots with { DataRoot = null, AllowWorkingDirectory = false };
            return new(owner, endpoint, ReferenceEquals(owner.ViewRegistration?.Current, this), rootsByCode, sharedRoots);
        }

        private bool OwnsHistoryTarget(HistoryTarget target) => !_isDisposed && target.IsCurrent(Device)
            && (!target.Docked || ReferenceEquals(target.Owner.ViewRegistration.Current, this));

        private sealed class HistoryTarget(DeviceSpectrum owner, MySqlConnectedEndpoint endpoint,
            bool docked, IReadOnlyDictionary<string, SpectrumMeasurementFileRoots> rootsByCode, SpectrumMeasurementFileRoots sharedRoots)
        {
            private readonly ConfigSpectrum configuration = owner.Config;
            private readonly SysResourceModel resource = owner.SysResourceModel;
            private readonly int resourceId = owner.SysResourceModel.Id;
            private readonly int resourceType = owner.SysResourceModel.Type;
            private readonly int tenantId = owner.SysResourceModel.TenantId;
            private readonly int? parentId = owner.SysResourceModel.Pid;
            private readonly string deviceCode = owner.Code;

            internal DeviceSpectrum Owner => owner;
            internal MySqlConnectedEndpoint Endpoint => endpoint;
            internal bool Docked => docked;

            internal SpectrumMeasurementFileRoots GetFileRoots(string? code) =>
                code != null && rootsByCode.TryGetValue(code, out var roots) ? roots : sharedRoots;

            internal bool IsCurrent(DeviceSpectrum device) => ReferenceEquals(device, owner) && !owner.IsDisposed
                && ReferenceEquals(owner.Config, configuration) && ReferenceEquals(owner.SysResourceModel, resource)
                && resource.Id == resourceId && resource.Type == resourceType && resource.TenantId == tenantId && resource.Pid == parentId
                && !resource.IsDelete && string.Equals(owner.Code, deviceCode, StringComparison.Ordinal)
                && endpoint.IsCurrent;
        }

        private CancellationToken BeginHistoryQuery()
        {
            CancelHistoryQuery();
            _historyQueryCancellation = new();
            return _historyQueryCancellation.Token;
        }

        private void FinishHistoryQuery(CancellationToken cancellation)
        {
            if (_historyQueryCancellation?.Token == cancellation) CancelHistoryQuery();
        }

        private void CancelHistoryQuery()
        {
            var previous = _historyQueryCancellation;
            _historyQueryCancellation = null;
            if (previous == null) return;
            previous.Cancel();
            previous.Dispose();
        }

        private void ReportHistoryFailure(Exception error)
        {
            if (_isDisposed) return;
            log4net.LogManager.GetLogger(typeof(ViewSpectrum)).Error("Spectrum history query failed; existing results retained.", error);
            MessageBox.Show(Application.Current.GetActiveWindow(), EngineLocalization.Get("光谱查询失败，当前列表已保留。详情请查看日志。"), "ColorVision", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        private void MenuItem_Click(object sender, RoutedEventArgs e)
        {

        }

        private async void GridViewColumnSort(object sender, RoutedEventArgs e)
        {
            if (sender is GridViewColumnHeader { Column: { } column } &&
                (column == BlueColumn || column == LuminousEfficacyColumn || column == MeanWavelengthColumn ||
                 column == RaColumn || column == RenderingStatusColumn))
            {
                e.Handled = true;
                if (!await EnsureHistoryDetailsAsync(ViewResults.ToArray())) return;
            }
            e.Handled = ViewResults.SortByGridViewColumn<ViewResultSpectrum>(sender, GridViewColumnVisibilitys, Properties.Resources.ResourceManager);
        }
    }
}
