using ColorVision.Common.MVVM;
using ColorVision.Engine.Services.Devices.SMU.Dao;
using ColorVision.Engine.Services.Devices.SMU.Views;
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
    /// <summary>
    /// Configuration for IvScanPostProcessor
    /// </summary>
    public class IvScanPostProcessorConfig : ViewModelBase
    {
        [Display(Name = "Engine_PG_SaveCSV", Description = "Engine_PG_SaveCSV_IVScan_Desc", ResourceType = typeof(Properties.Resources))]
        public bool SaveToCsv { get => _SaveToCsv; set { _SaveToCsv = value; OnPropertyChanged(); } }
        private bool _SaveToCsv = true;

        [Display(Name = "Engine_PG_ShowPlot", Description = "Engine_PG_ShowIVPlotDesc", ResourceType = typeof(Properties.Resources))]
        public bool ShowPlot { get => _ShowPlot; set { _ShowPlot = value; OnPropertyChanged(); } }
        private bool _ShowPlot = true;


        public int ZIndex { get => _ZIndex; set { _ZIndex = value; OnPropertyChanged(); } }
        private int _ZIndex = -1;
    }

    /// <summary>
    /// IV Scan batch process - standalone IV scanning that saves data to CSV and displays IV chart.
    /// </summary>
    [PostProcess("IVScanProcessing", "ProcessIVScanDataAndExportToCSV")]
    public class IvScanPostProcessor : PostProcessorBase<IvScanPostProcessorConfig>
    {
        private static readonly ILog log = LogManager.GetLogger(nameof(IvScanPostProcessor));

        public override bool Process(PostProcessContext ctx)
        {
            if (ctx?.Batch == null) return false;
            if (ctx?.Batch.FlowStatus != FlowStatus.Completed) return false;

            var batchConfig = ctx.Config;

            try
            {
                var results = new List<ViewResultSMU>();
                int batchId = ctx.Batch.Id;
                int zIndex = Config.ZIndex;
                using (var db = ctx.CreateBatchDatabaseClient())
                {
                    bool hasScans = db.DbMaintenance.IsAnyTable(db.EntityMaintenance.GetTableName<SmuScanModel>(), false);
                    bool hasPoints = db.DbMaintenance.IsAnyTable(db.EntityMaintenance.GetTableName<SMUResultModel>(), false);
                    if (!hasScans && !hasPoints)
                        throw new InvalidDataException("批次数据库中没有源表扫描或单点结果表。");

                    if (hasScans)
                    {
                        var scans = db.Queryable<SmuScanModel>()
                            .Where(row => row.BatchId == batchId && row.ZIndex == zIndex && (row.ResultCode == null || row.ResultCode == 0))
                            .ToList();
                        results.AddRange(scans.Select(row => new ViewResultSMU(row)).Where(view => view.PointCount > 0));
                    }

                    // Older recipes can generate the IV curve as repeated single-point measurements.
                    if (hasPoints)
                    {
                        var points = db.Queryable<SMUResultModel>()
                            .Where(row => row.BatchId == batchId && row.ZIndex == zIndex && (row.ResultCode == null || row.ResultCode == 0))
                            .ToList();
                        results.AddRange(points.Select(row => new ViewResultSMU(row)));
                    }
                }

                if (results.Count == 0)
                {
                    log.Info("No SMU scan data found for batch");
                    return true;
                }

                var viewResults = new ObservableCollection<ViewResultSMU>(results.OrderBy(result => result.CreateTime).ThenBy(result => result.Id));

                // Save to CSV if enabled
                if (Config.SaveToCsv)
                {
                    string timeStr = DateTime.Now.ToString("yyyyMMdd_HHmmss");
                    
                    // Ensure save directory exists
                    if (!Directory.Exists(batchConfig.SavePath))
                    {
                        Directory.CreateDirectory(batchConfig.SavePath);
                    }

                    string csvFilePath = Path.Combine(batchConfig.SavePath, $"IV_Scan_{timeStr}.csv");
                    SaveIVScanToCsv(viewResults,ctx.FlowName , csvFilePath);
                    log.Info($"IV Scan data saved to: {csvFilePath}");
                }

                // Show IV curve plot window if enabled
                if (Config.ShowPlot && viewResults.Count > 0)
                {
                    System.Windows.Application.Current?.Dispatcher.Invoke(() =>
                    {
                        try
                        {
                            var plotWindow = new IVPlotWindow(viewResults);
                            plotWindow.Show();
                        }
                        catch (Exception ex)
                        {
                            log.Error("Failed to open IV plot window", ex);
                        }
                    });
                }

                return true;
            }
            catch (Exception ex)
            {
                log.Error("IV Scan processing failed", ex);
                return false;
            }
        }

        private static void SaveIVScanToCsv(ObservableCollection<ViewResultSMU> viewResults, string Recipe,string csvFilePath)
        {
            var csvBuilder = new StringBuilder();

            // Write header
            csvBuilder.AppendLine("Time,Index,Voltage(V),Current(mA),ScanId,SourceMeterType,Recipe,Channel,SrcBegin,SrcEnd");

            int index = 0;
            foreach (var result in viewResults)
            {
                string measurementTypeStr = result.MeasurementType == MeasurementType.Voltage ? "Voltage" : "Current";
                string timeStr = result.CreateTime?.ToString("yyyy-MM-dd HH:mm:ss") ?? "N/A";
                index++;
                for (int i = 0; i < result.SMUDatas.Count; i++)
                {
                    csvBuilder.AppendLine(FormattableString.Invariant($"{timeStr},{index},{result.SMUDatas[i].Voltage},{result.SMUDatas[i].Current},{result.Id},{measurementTypeStr},{Recipe},{result.ChannelType},{result.LimitStart},{result.LimitEnd}"));
                }
            }

            File.WriteAllText(csvFilePath, csvBuilder.ToString(), Encoding.UTF8);
        }
    }
}
