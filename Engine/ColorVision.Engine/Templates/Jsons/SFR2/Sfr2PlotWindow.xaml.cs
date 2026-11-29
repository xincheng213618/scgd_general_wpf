using Newtonsoft.Json;
using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace ColorVision.Engine.Templates.Jsons.SFR2
{
    public partial class Sfr2PlotWindow : Window
    {

        public Sfr2PlotWindow(string path)
        {
            InitializeComponent();
            ColorVision.Themes.ThemeManagerExtensions.ApplyCaption(this);
            LoadFromFile(path);
        }

        public void LoadFromFile(string path)
        {
            SFR2ResultFile? data;
            try
            {
                data = JsonConvert.DeserializeObject<SFR2ResultFile>(File.ReadAllText(path));
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                ClearPlot();
                MessageBox.Show(string.Format(Properties.Resources.SfrPlot_FileNotFound, path));
                return;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                data = null;
            }

            if (data == null || !data.HasUsableSamples())
            {
                ClearPlot();
                MessageBox.Show(Properties.Resources.SfrPlot_EmptyOrInvalidResult);
                return;
            }

            Plot.SetData(data);
            PoiList.ItemsSource = Plot.GetPoiNames().ToList();
            if (PoiList.Items.Count > 0)
                PoiList.SelectedIndex = 0;
        }

        private void ClearPlot()
        {
            Plot.SetData(new SFR2ResultFile { result = [] });
            PoiList.ItemsSource = null;
            TxtResult.Text = string.Empty;
        }

        private void PoiList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (PoiList.SelectedItem is string name)
                Plot.SelectPoi(name);
        }

        private void ChkAll_Checked(object sender, RoutedEventArgs e) => Plot.SetShowAll(true);
        private void ChkAll_Unchecked(object sender, RoutedEventArgs e) => Plot.SetShowAll(false);

        private void CmbShowType_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (Plot == null) return;
            if (!(CmbShowType.SelectedItem is ComboBoxItem item)) return;
            string text = item.Content?.ToString();
            var t = text switch
            {
                "All" => Sfr2ShowType.All,
                "Left" => Sfr2ShowType.Left,
                "Top" => Sfr2ShowType.Top,
                "Right" => Sfr2ShowType.Right,
                "Bottom" => Sfr2ShowType.Bottom,
                "HorAverage" => Sfr2ShowType.HorAverage,
                "VerAverage" => Sfr2ShowType.VerAverage,
                _ => Sfr2ShowType.All
            };
            Plot.SetShowType(t);
        }

        private void BtnMtfAtFreq_Click(object sender, RoutedEventArgs e)
        {
            if (!double.TryParse(TxtFreq.Text, out var f))
            {
                TxtResult.Text = Properties.Resources.SfrPlot_InvalidFrequency;
                return;
            }
            var series = TxtSeries.Text?.Trim();
            if (string.IsNullOrEmpty(series))
            {
                TxtResult.Text = Properties.Resources.SfrPlot_EnterSeriesName;
                return;
            }

            if (Plot.TryEvaluateMtfAtFrequency(series, f, out var mtf))
                TxtResult.Text = $"{series}: MTF({f:F4}) = {mtf:F5}";
            else
                TxtResult.Text = Properties.Resources.SfrPlot_SeriesNotFoundOrCalculationFailed;
        }

        private void BtnFreqAtMtf_Click(object sender, RoutedEventArgs e)
        {
            if (!double.TryParse(TxtMtf.Text, out var m))
            {
                TxtResult.Text = Properties.Resources.SfrPlot_InvalidMtf;
                return;
            }
            var series = TxtSeries.Text?.Trim();
            if (string.IsNullOrEmpty(series))
            {
                TxtResult.Text = Properties.Resources.SfrPlot_EnterSeriesName;
                return;
            }

            if (Plot.TryEvaluateFrequencyAtMtf(series, m, out var freq))
                TxtResult.Text = $"{series}: Freq(MTF={m:F4}) = {freq:F5}";
            else
                TxtResult.Text = Properties.Resources.SfrPlot_SeriesNotFoundOrCalculationFailed;
        }
    }
}
