using ColorVision.Common.MVVM;
using ColorVision.Engine.FlowProcessing.Monitoring;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.SMU;
using ColorVision.Engine.Services.Devices.SMU.Dao;
using ColorVision.Engine.Services.Devices.Spectrum.Dao;
using ColorVision.Engine.Services.Devices.Spectrum.Views;
using FlowEngineLib;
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
        private static readonly ILog log = LogManager.GetLogger(typeof(IVLViewResultSpectrumExt));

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
            string destination = Path.GetFullPath(csv);
            string temporaryPath = Path.Combine(Path.GetDirectoryName(destination)!, $".{Guid.NewGuid():N}.ivl-csv.tmp");
            bool ownsTemporary = false;
            try
            {
                using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    ownsTemporary = true;
                    using var writer = new StreamWriter(stream, Encoding.UTF8, bufferSize: 4096);
                    WriteSpectrumCsv(writer, ViewResultSpectrums);
                }
                File.Move(temporaryPath, destination, overwrite: true);
                ownsTemporary = false;
            }
            finally
            {
                if (ownsTemporary)
                {
                    try { File.Delete(temporaryPath); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        log.Warn($"Unable to remove the temporary IVL CSV: {temporaryPath}", error);
                    }
                }
            }
        }

        private static void WriteSpectrumCsv(TextWriter writer, IEnumerable<ViewResultSpectrum> results)
        {
            var row = new StringBuilder(4096);
            row.Append("Time,Meas_id,Voltage/V,Current/mA,Lv(cd/m2),IP,BlueLight,cx,cy,u',v',CCT(K),Dominant Wavelength(nm),Saturation(%),Peak Wavelength(nm),FWHM");
            for (int wavelength = 380; wavelength <= 780; wavelength++)
                row.Append(',').Append(wavelength);
            writer.WriteLine(row);

            int index = 1;
            foreach (ViewResultSpectrum result in results)
            {
                row.Clear();
                row.Append(result.CreateTime).Append(',').Append(index++).Append(',')
                    .Append(result.V).Append(',').Append(result.I).Append(',')
                    .Append(result.Lv).Append(',').Append(result.IP).Append(',').Append(result.Blue).Append(',')
                    .Append(result.fx).Append(',').Append(result.fy).Append(',').Append(result.fu).Append(',').Append(result.fv).Append(',')
                    .Append(result.fCCT).Append(',').Append(result.fLd).Append(',').Append(result.fPur).Append(',')
                    .Append(result.fLp).Append(',').Append(result.fHW).Append(',');
                for (int i = 0; i < result.SpectralDatas.Count; i++)
                    row.Append(result.SpectralDatas[i].AbsoluteSpectrum).Append(',');
                writer.WriteLine(row);
            }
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
