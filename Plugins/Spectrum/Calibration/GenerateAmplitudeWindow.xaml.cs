using LocalizedText = global::Spectrum.DisplayText;
#pragma warning disable CA1822,CS0618
using ColorVision.UI.Menus;
using ScottPlot;
using Spectrum.Menus;
using System.Windows;

namespace Spectrum.Calibration
{
    public class MenuGenerateAmplitudeWindow : SpectrumMenuIBase
    {

        public override string OwnerGuid => MenuItemConstants.Tool;
        public override string Header => LocalizedText.Get("生成幅值标定文件");
        public override int Order => 1;
        public override void Execute()
        {
            new GenerateAmplitudeWindow().ShowDialog();
        }
    }


    public partial class GenerateAmplitudeWindow : Window, IDisposable
    {
        private SpectrometerManager Manager => SpectrometerManager.Instance;
        private readonly AmplitudeCalibration preview = new(SpectrometerManager.Instance, SpectrometerManager.Instance.Session);
        private readonly CancellationTokenSource windowLifetimeCancellation = new();
        private bool closed;
        private bool disposed;

        public GenerateAmplitudeWindow()
        {
            InitializeComponent();
            ColorVision.Themes.ThemeManagerExtensions.ApplyCaption(this);
        }

        private void Window_Initialized(object sender, EventArgs e)
        {
            this.DataContext = Manager;
            InitializeChart();
            RefreshChart();

            Manager.DataAcquired += OnDataAcquired;
        }

        private void InitializeChart()
        {
            string title = "暗数据 / 亮数据 预览";
            AmplitudePlot.Plot.Title(title);
            AmplitudePlot.Plot.XLabel("像素点");
            AmplitudePlot.Plot.YLabel("强度");

            string fontSample = "暗数据 / 亮数据 预览";
            AmplitudePlot.Plot.Axes.Title.Label.FontName = Fonts.Detect(fontSample);
            AmplitudePlot.Plot.Axes.Left.Label.FontName = Fonts.Detect(fontSample);
            AmplitudePlot.Plot.Axes.Bottom.Label.FontName = Fonts.Detect(fontSample);
        }

        private void RefreshChart()
        {
            AmplitudePlot.Plot.Clear();

            string source = preview.Dark.Source switch
            {
                "Preview" => LocalizedText.Get("本次标定"),
                "None" => LocalizedText.Get("未采集"),
                _ => LocalizedText.Get("打开窗口时的暗谱")
            };
            string darkLabel = LocalizedText.Format($"暗数据 ({source})");
            bool hasDark = PlotSamples(preview.Dark, darkLabel, System.Drawing.Color.DodgerBlue);
            bool hasLight = PlotSamples(preview.Light, LocalizedText.Get("亮数据"), System.Drawing.Color.OrangeRed);

            AmplitudePlot.Plot.ShowLegend();
            AmplitudePlot.Plot.Axes.AutoScale();
            AmplitudePlot.Refresh();

            // Update status
            string darkStatus = hasDark ? "✓" : "✗";
            string lightStatus = hasLight ? "✓" : "✗";
            StatusText.Text = LocalizedText.Format($"暗数据: {darkStatus}  |  亮数据: {lightStatus}");
        }

        private bool PlotSamples(SpectrumSamples samples, string label, System.Drawing.Color color)
        {
            int count = samples.SampleCount;
            if (count <= 0)
                return false;

            double[] positions = new double[count];
            double[] values = new double[count];
            for (int i = 0; i < count; i++)
            {
                positions[i] = i;
                values[i] = samples.Values[i];
            }

            var plot = AmplitudePlot.Plot.Add.Scatter(positions, values);
            plot.Label = label;
            plot.Color = ScottPlot.Color.FromColor(color);
            plot.LineWidth = 1;
            plot.MarkerSize = 0;
            return true;
        }

        private void OnDataAcquired(object? sender, EventArgs e)
        {
            if (closed || Dispatcher.HasShutdownStarted)
                return;
            if (Dispatcher.CheckAccess())
                RefreshChart();
            else
                _ = Dispatcher.BeginInvoke(RefreshChart);
        }

        private void SelectCsFile_Click(object sender, RoutedEventArgs e)
        {
            using System.Windows.Forms.OpenFileDialog dialog = new()
            {
                Filter = "All Files|*.*",
                RestoreDirectory = true
            };
            if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                Manager.CSFile = dialog.FileName;
        }

        private void SelectMagnitudeOutputFile_Click(object sender, RoutedEventArgs e)
        {
            string? path = SelectMagnitudeOutputPath();
            if (path != null)
                Manager.MaguideFileOutput = path;
        }

        private string? SelectMagnitudeOutputPath()
        {
            using System.Windows.Forms.SaveFileDialog dialog = new()
            {
                FileName = $"Magiude_{DateTime.Now:yyyyMMdd_HHmmss}.dat",
                Filter = "DAT files (*.dat)|*.dat|All files (*.*)|*.*",
                Title = LocalizedText.Get("选择幅值标定文件保存路径"),
                RestoreDirectory = true
            };
            return dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK ? dialog.FileName : null;
        }

        private async void CaptureDarkData_Click(object sender, RoutedEventArgs e) =>
            await CaptureCalibrationDataAsync(sender as System.Windows.Controls.Button, captureDark: true);

        private async void CaptureLightData_Click(object sender, RoutedEventArgs e) =>
            await CaptureCalibrationDataAsync(sender as System.Windows.Controls.Button, captureDark: false);

        private async Task CaptureCalibrationDataAsync(System.Windows.Controls.Button? button, bool captureDark)
        {
            if (button != null)
                button.IsEnabled = false;
            StatusText.Text = captureDark ? LocalizedText.Get("正在获取暗数据…") : LocalizedText.Get("正在获取亮数据…");
            try
            {
                int result = await preview.CaptureAsync(captureDark, windowLifetimeCancellation.Token);
                if (closed)
                    return;

                string operation = captureDark ? "暗数据" : "亮数据";
                if (result == 1)
                {
                    StatusText.Text = LocalizedText.Format($"{operation}获取成功");
                    MessageBox.Show(this, LocalizedText.Format($"{operation}获取成功"), LocalizedText.Get("提示"), MessageBoxButton.OK, MessageBoxImage.Information);
                }
                else
                {
                    string error = Manager.GetOperationErrorMessage(result);
                    StatusText.Text = LocalizedText.Format($"{operation}获取失败：{error}");
                    MessageBox.Show(this, StatusText.Text, LocalizedText.Get("提示"), MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
            catch (OperationCanceledException) when (windowLifetimeCancellation.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                StatusText.Text = LocalizedText.Format($"操作失败：{ex.GetBaseException().Message}");
                MessageBox.Show(this, StatusText.Text, LocalizedText.Get("提示"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                if (button != null && !closed)
                    button.IsEnabled = true;
            }
        }

        private async void GenerateAmplitude_Click(object sender, RoutedEventArgs e)
        {
            string outputPath = Manager.MaguideFileOutput;
            if (string.IsNullOrWhiteSpace(outputPath))
            {
                string? selectedPath = SelectMagnitudeOutputPath();
                if (selectedPath == null)
                    return;
                outputPath = selectedPath;
                Manager.MaguideFileOutput = outputPath;
            }

            System.Windows.Controls.Button? button = sender as System.Windows.Controls.Button;
            if (button != null)
                button.IsEnabled = false;
            StatusText.Text = LocalizedText.Get("正在采集并生成幅值标定文件…");
            try
            {
                (int captureResult, int generateResult) = await preview.GenerateAsync(outputPath, windowLifetimeCancellation.Token);
                if (closed)
                    return;

                if (captureResult != 1)
                {
                    string error = Manager.GetOperationErrorMessage(captureResult);
                    StatusText.Text = LocalizedText.Format($"获取亮数据失败：{error}");
                    MessageBox.Show(this, StatusText.Text, LocalizedText.Get("提示"), MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                if (generateResult == 1)
                {
                    StatusText.Text = LocalizedText.Format($"生成成功：{outputPath}");
                    MessageBox.Show(this, LocalizedText.Format($"生成成功\n文件：{outputPath}"), LocalizedText.Get("提示"),
                        MessageBoxButton.OK, MessageBoxImage.Information);
                }
                else
                {
                    string error = Manager.GetOperationErrorMessage(generateResult);
                    StatusText.Text = LocalizedText.Format($"生成失败：{error}");
                    MessageBox.Show(this, StatusText.Text, LocalizedText.Get("提示"), MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
            catch (OperationCanceledException) when (windowLifetimeCancellation.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                StatusText.Text = LocalizedText.Format($"生成失败：{ex.GetBaseException().Message}");
                MessageBox.Show(this, StatusText.Text, LocalizedText.Get("提示"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                if (button != null && !closed)
                    button.IsEnabled = true;
            }
        }

        protected override void OnClosed(EventArgs e)
        {
            Dispose();
            base.OnClosed(e);
        }

        public void Dispose()
        {
            if (disposed)
                return;

            disposed = true;
            closed = true;
            windowLifetimeCancellation.Cancel();
            Manager.DataAcquired -= OnDataAcquired;
            windowLifetimeCancellation.Dispose();
            GC.SuppressFinalize(this);
        }
    }
}
