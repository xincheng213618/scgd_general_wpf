using ColorVision.Common.MVVM;
using ColorVision.Engine.FlowProcessing.Monitoring;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.SMU;
using ColorVision.Engine.Services.Devices.SMU.Dao;
using ColorVision.Engine.Services.Devices.Spectrum.Dao;
using ColorVision.Engine.Services.Devices.Spectrum.Views;
using log4net;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel.DataAnnotations;
using System.IO;
using System.Linq;
using System.Text;

namespace ColorVision.Engine.FlowProcessing.PostProcess.IVL
{
    public static class IVLViewResultSpectrumExt
    {
        internal static ObservableCollection<ViewResultSpectrum> CreateSpectrumResults(int batchId,
            IEnumerable<SpectumResultEntity> spectrum, IEnumerable<SMUResultModel> smu)
        {
            var association = new LiveIvlData.SmuAssociation(batchId, smu);
            var results = new ObservableCollection<ViewResultSpectrum>();
            foreach (SpectumResultEntity row in spectrum)
            {
                var (voltage, current, _) = association.Resolve(row.SmuDataId, row.VResult, row.IResult, row.CreateDate);
                results.Add(new ViewResultSpectrum(row)
                {
                    V = (float?)voltage ?? float.NaN,
                    I = (float?)current ?? float.NaN,
                });
            }
            return results;
        }

        public static void SaveToCsv(this ObservableCollection<ViewResultSpectrum> ViewResultSpectrums, string csv)
        {
            var csvBuilder = new StringBuilder();

            List<string> properties = new();
            properties.Add("Time");
            properties.Add("Meas_id");
            properties.Add("Voltage/V");
            properties.Add("Current/mA");
            properties.Add("Lv(cd/m2)");
            properties.Add("IP");
            properties.Add("BlueLight");
            properties.Add("cx");
            properties.Add("cy");
            properties.Add("u'");
            properties.Add("v'");
            properties.Add("CCT(K)");
            properties.Add("Dominant Wavelength(nm)");
            properties.Add("Saturation(%)");
            properties.Add("Peak Wavelength(nm)");
            //properties.Add("CRI/Ra");
            properties.Add("FWHM");

            for (int i = 380; i <= 780; i++)
            {
                properties.Add(i.ToString());
            }
            for (int i = 0; i < properties.Count; i++)
            {
                csvBuilder.Append(properties[i]);

                if (i < properties.Count - 1)
                    csvBuilder.Append(',');
            }
            csvBuilder.AppendLine();

            int index = 1;

            foreach (var result in ViewResultSpectrums)
            {
                csvBuilder.Append(result.CreateTime + ",");
                csvBuilder.Append(index + ",");
                index++;
                csvBuilder.Append(result.V + ",");
                csvBuilder.Append(result.I + ",");
                csvBuilder.Append(result.Lv + ",");
                csvBuilder.Append(result.IP + ",");
                csvBuilder.Append(result.Blue + ",");
                csvBuilder.Append(result.fx + ",");
                csvBuilder.Append(result.fy + ",");
                csvBuilder.Append(result.fu + ",");
                csvBuilder.Append(result.fv + ",");
                csvBuilder.Append(result.fCCT + ",");
                csvBuilder.Append(result.fLd + ",");
                csvBuilder.Append(result.fPur + ",");
                csvBuilder.Append(result.fLp + ",");
                //csvBuilder.Append(result.fRa + ",");
                csvBuilder.Append(result.fHW + ",");


                for (int i = 0; i < result.SpectralDatas.Count; i++)
                {
                    csvBuilder.Append(result.SpectralDatas[i].AbsoluteSpectrum);
                    csvBuilder.Append(',');
                }
                csvBuilder.AppendLine();
            }
            File.WriteAllText(csv, csvBuilder.ToString(), Encoding.UTF8);

        }
    }

    /// <summary>
    /// Configuration for IvlPostProcessor
    /// </summary>
    public class IvlPostProcessorConfig : ViewModelBase
    {
        [Display(Name = "Engine_PG_SaveCameraCSV", Description = "Engine_PG_SaveCameraCSVDesc", ResourceType = typeof(Properties.Resources))]
        public bool SaveCameraCsv { get => _SaveCameraCsv; set { _SaveCameraCsv = value; OnPropertyChanged(); } }
        private bool _SaveCameraCsv = true;

        [Display(Name = "Engine_PG_SaveSpectrumCSV", Description = "Engine_PG_SaveSpectrumCSVDesc", ResourceType = typeof(Properties.Resources))]
        public bool SaveSpectrumCsv { get => _SaveSpectrumCsv; set { _SaveSpectrumCsv = value; OnPropertyChanged(); } }
        private bool _SaveSpectrumCsv = true;

        [Display(Name = "Engine_PG_ShowPlot", Description = "Engine_PG_ShowPlotDesc", ResourceType = typeof(Properties.Resources))]
        public bool ShowPlot { get => _ShowPlot; set { _ShowPlot = value; OnPropertyChanged(); } }
        private bool _ShowPlot = true;
    }

    [PostProcess("IVL完整处理", "处理IVL批次数据，包含Camera和Spectrum数据的导出")]
    public class IvlPostProcessor : PostProcessorBase<IvlPostProcessorConfig>
    {
        private static readonly ILog log = LogManager.GetLogger(nameof(IvlPostProcessor));

        public override bool Process(PostProcessContext ctx)
        {
            if (ctx?.Batch == null) return false;
            if (ctx?.Batch.FlowStatus != FlowStatus.Completed) return false;

            var batchConfig = ctx.Config;

            try
            {
                using var db = ctx.CreateBatchDatabaseClient();
                var measurements = db.Queryable<SMUResultModel>().Where(row => row.BatchId == ctx.Batch.Id).ToList();
                var cameraResults = IvlCameraResults.Read(db, ctx.Batch.Id, measurements);
                string timeStr = DateTime.Now.ToString("yyyyMMdd_HHmmss");
                
                // Save Camera CSV if enabled
                if (Config.SaveCameraCsv)
                {
                    Directory.CreateDirectory(batchConfig.SavePath);
                    IvlCameraResults.SaveToCsv(cameraResults, Path.Combine(batchConfig.SavePath, $"Camera_IVL_{timeStr}.csv"));
                }

                var spectrum = db.Queryable<SpectumResultEntity>().Where(x => x.BatchId == ctx.Batch.Id).ToList();
                if (spectrum.Count == 0)
                    log.Info("找不到光谱数据");
                var viewResults = IVLViewResultSpectrumExt.CreateSpectrumResults(ctx.Batch.Id, spectrum, measurements);
                if (Config.SaveSpectrumCsv)
                {
                    Directory.CreateDirectory(batchConfig.SavePath);
                    viewResults.SaveToCsv(Path.Combine(batchConfig.SavePath, $"SP_IVL_{timeStr}.csv"));
                }
                
                // Show I-Lv curve plot window if enabled
                if (Config.ShowPlot && (ILvPlotWindow.GetCameraPlotPoints(cameraResults).Any()
                    || ILvPlotWindow.GetSpectrumPlotPoints(viewResults).Any()))
                {
                    System.Windows.Application.Current?.Dispatcher.Invoke(() =>
                    {
                        try
                        {
                            var plotWindow = new ILvPlotWindow(cameraResults, viewResults);
                            plotWindow.Show();
                        }
                        catch (Exception ex)
                        {
                            log.Error("Failed to open I-Lv plot window", ex);
                        }
                    });
                }

                var DeviceSMUs = ServiceManager.GetInstance().DeviceServices.OfType<DeviceSMU>().ToList();
                if (DeviceSMUs.Count > 0)
                {
                    DeviceSMUs[0].DisplayConfig.V = null;
                    DeviceSMUs[0].DisplayConfig.I = null;
                }
                return true;
            }
            catch (Exception ex)
            {
                log.Error(ex);
                return false;
            }
        }
    }
}
