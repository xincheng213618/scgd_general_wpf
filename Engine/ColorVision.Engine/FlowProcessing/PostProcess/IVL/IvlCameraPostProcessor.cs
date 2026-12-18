using ColorVision.Common.MVVM;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.SMU;
using ColorVision.Engine.Services.Devices.SMU.Dao;
using FlowEngineLib;
using log4net;
using System;
using System.ComponentModel.DataAnnotations;
using System.IO;
using System.Linq;

namespace ColorVision.Engine.FlowProcessing.PostProcess.IVL
{
    /// <summary>
    /// Configuration for IvlCameraPostProcessor
    /// </summary>
    public class IvlCameraPostProcessorConfig : ViewModelBase
    {
        [Display(Name = "Engine_PG_SaveCSV", Description = "Engine_PG_SaveCSV_Camera_Desc", ResourceType = typeof(Properties.Resources))]
        public bool SaveToCsv { get => _SaveToCsv; set { _SaveToCsv = value; OnPropertyChanged(); } }
        private bool _SaveToCsv = true;

        [Display(Name = "Engine_PG_ShowPlot", Description = "Engine_PG_ShowPlotDesc", ResourceType = typeof(Properties.Resources))]
        public bool ShowPlot { get => _ShowPlot; set { _ShowPlot = value; OnPropertyChanged(); } }
        private bool _ShowPlot = true;
    }

    [PostProcess("IvlCameraProcessing", "ProcessAndExportCameraDataFromIvlBatchOnly")]
    public class IvlCameraPostProcessor : PostProcessorBase<IvlCameraPostProcessorConfig>
    {
        private static readonly ILog log = LogManager.GetLogger(nameof(IvlCameraPostProcessor));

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

                // Save to CSV if enabled
                if (Config.SaveToCsv)
                {
                    Directory.CreateDirectory(batchConfig.SavePath);
                    IvlCameraResults.SaveToCsv(cameraResults, Path.Combine(batchConfig.SavePath, $"Camera_IVL_{timeStr}.csv"));
                }

                // Show plot if enabled
                if (Config.ShowPlot && ILvPlotWindow.GetCameraPlotPoints(cameraResults).Any())
                {
                    System.Windows.Application.Current?.Dispatcher.Invoke(() =>
                    {
                        try
                        {
                            var plotWindow = new ILvPlotWindow(cameraResults);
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
