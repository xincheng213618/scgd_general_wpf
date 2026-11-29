#pragma warning disable CA1725,CS8602,CS8604

using ColorVision.Common.MVVM;
using ColorVision.Engine.Services;
using ColorVision.Common.Utilities;
using ColorVision.Database;
using log4net;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace ColorVision.Engine.Templates.Jsons.SFR2
{
    public class SFR2Curve
    {
        public List<double> domainSamplingData { get; set; }
        public List<double> frequency { get; set; }
        public int id { get; set; }
        internal int SampleCount => Math.Min(frequency?.Count ?? 0, domainSamplingData?.Count ?? 0);
    }

    public class SFR2ResultItem
    {
        public string name { get; set; }
        public List<SFR2Curve> data { get; set; }
    }

    public class SFR2ResultFile
    {
        public List<SFR2ResultItem> result { get; set; }

        internal bool HasUsableSamples()
        {
            if (result == null) return false;

            bool hasSamples = false;
            foreach (var point in result)
            {
                if (point?.data == null) continue;
                foreach (var curve in point.data)
                {
                    int count = curve?.SampleCount ?? 0;
                    for (int i = 0; i < count; i++)
                    {
                        if (!double.IsFinite(curve.frequency[i]) || !double.IsFinite(curve.domainSamplingData[i]))
                            return false;
                        hasSamples = true;
                    }
                }
            }
            return hasSamples;
        }
    }

    // 用于列表展示的汇总行（从每条曲线选一个代表频点）
    public class SFR2CurveSummary
    {
        public string name { get; set; }
        public int id { get; set; }
        public double frequency { get; set; }
        public double value { get; set; }
    }

    public class SFRDetailViewReslut : IViewResult
    {
        private static readonly ILog Log = LogManager.GetLogger(typeof(SFRDetailViewReslut));
        public DetailCommonModel DetailCommonModel { get; set; }

        public SFRDetailViewReslut() 
        {

        }

        public SFRDetailViewReslut(DetailCommonModel detailCommonModel)
        {
            DetailCommonModel = detailCommonModel;
            var restfile = JsonConvert.DeserializeObject<ResultFile>(detailCommonModel.ResultJson);
            ResultFileName = restfile?.ResultFileName;
            ReadResultFile();
        }

        private void ReadResultFile()
        {
            if (!File.Exists(ResultFileName)) return;
            try
            {
                SFR2Result = JsonConvert.DeserializeObject<SFR2ResultFile>(File.ReadAllText(ResultFileName));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                Log.Warn($"SFR result file is unavailable: {ResultFileName}", error);
            }
        }

        public string? ResultFileName { get; set; }
        public SFR2ResultFile? SFR2Result { get; set; }
        public bool HasResult => SFR2Result?.result != null && SFR2Result.result.Count > 0;
        internal bool HasSamples => SFR2Result?.HasUsableSamples() == true;
    }

    public class ViewHandleSFR2 : IResultHandleBase
    {
        private static readonly ILog Log = LogManager.GetLogger(typeof(ViewHandleSFR2));
        private static readonly object DebugMenuTag = new();
        private static readonly RelayCommand<SFRDetailViewReslut> PreviewResultCommand = new(detail =>
        {
            if (detail?.ResultFileName is not { } path) return;
            var window = new Sfr2PlotWindow(path) { Owner = Application.Current.GetActiveWindow() };
            window.Show();
        }, detail => detail?.HasSamples == true && File.Exists(detail.ResultFileName));

        public override string Name => "SFR";

        public override List<ViewResultAlgType> CanHandle { get; } = new List<ViewResultAlgType>() { ViewResultAlgType.SFR };
        public override bool CanHandle1(ViewResultAlg result)
        {
            if (result.Version != "2.0") return false;
            return base.CanHandle1(result);
        }

        public override void SideSave(ViewResultAlg result, string selectedPath)
        {
            var details = result.ViewResults?.ToSpecificViewResults<SFRDetailViewReslut>();
            if (details?.Count != 1 || !details[0].HasSamples)
                throw new InvalidDataException($"SFR 结果 {result.Id} 缺少可导出的曲线采样。");

            var csvBuilder = new StringBuilder();
            using (var writer = new StringWriter(csvBuilder, CultureInfo.InvariantCulture))
            using (var csv = new CsvHelper.CsvWriter(writer, CultureInfo.InvariantCulture))
            {
                WriteRow("name", "id", "frequency", "value");

                foreach (var point in details[0].SFR2Result.result)
                {
                    if (point?.data == null) continue;
                    foreach (var curve in point.data)
                    {
                        int count = curve?.SampleCount ?? 0;
                        for (int i = 0; i < count; i++)
                            WriteRow(point.name, curve.id.ToString(CultureInfo.CurrentCulture), curve.frequency[i].ToString(CultureInfo.CurrentCulture),
                                curve.domainSamplingData[i].ToString(CultureInfo.CurrentCulture));
                    }
                }

                void WriteRow(string name, string id, string frequency, string value)
                {
                    csv.WriteField(name);
                    csv.WriteField(id);
                    csv.WriteField(frequency);
                    csv.WriteField(value);
                    csv.NextRecord();
                }
            }

            Directory.CreateDirectory(selectedPath);
            string filePath = Path.Combine(selectedPath, Tool.SanitizeFileName($"{result.Batch}{result.ResultType}.csv"));
            File.AppendAllText(filePath, csvBuilder.ToString(), Encoding.UTF8);
        }

        public override void Load(ViewResultContext ctx, ViewResultAlg result)
        {
            if (result.ViewResults != null) return;

            SFRDetailViewReslut? detail = null;
            if (result.TryReadPersistedDetails(DeatilCommonDao.Instance, out var rows) && rows.Count == 1 && !string.IsNullOrWhiteSpace(rows[0].ResultJson))
            {
                try
                {
                    detail = new SFRDetailViewReslut(rows[0]);
                }
                catch (JsonException error)
                {
                    Log.Warn($"SFR result {result.Id} has invalid file metadata.", error);
                }
            }

            if (detail?.HasSamples == true)
                result.ViewResults = new ObservableCollection<IViewResult> { detail };

            result.SetResultFileCommands(detail?.ResultFileName,
                string.Format(Properties.Resources.SelectResultSetFormat, "2.0"),
                string.Format(Properties.Resources.OpenResultSetFormat, "2.0"));
            SetPreviewMenu(result, detail);
            EnsureDebugMenu(result);
        }

        private static void SetPreviewMenu(ViewResultAlg result, SFRDetailViewReslut? detail)
        {
            var menuItems = result.ContextMenu.Items;
            var entry = menuItems.OfType<MenuItem>().FirstOrDefault(item => ReferenceEquals(item.Command, PreviewResultCommand));
            if (string.IsNullOrWhiteSpace(detail?.ResultFileName))
            {
                if (entry != null) menuItems.Remove(entry);
            }
            else if (entry == null)
            {
                menuItems.Add(new MenuItem { Header = Properties.Resources.SfrWindowPreview, Command = PreviewResultCommand, CommandParameter = detail });
            }
            else
            {
                entry.CommandParameter = detail;
            }
        }

        private static void EnsureDebugMenu(ViewResultAlg result)
        {
            if (result.ContextMenu.Items.OfType<MenuItem>().Any(item => ReferenceEquals(item.Tag, DebugMenuTag))) return;
            result.ContextMenu.Items.Add(new MenuItem
            {
                Header = Properties.Resources.Debug,
                Tag = DebugMenuTag,
                Command = new RelayCommand(_ => DisplayAlgorithmManager.GetInstance().SetType(new DisplayAlgorithmParam { Type = typeof(AlgorithmSFR2), ImageFilePath = result.FilePath })),
            });
        }

        public override void Handle(ViewResultContext ctx, ViewResultAlg result)
        {
            OpenSourceImage(ctx, result);

            if (result.ViewResults is { Count: 1 } && result.ViewResults[0] is SFRDetailViewReslut sfrDetailViewReslut)
            {
                // 新版结果无位置信息，不绘制矩形
                // 在列表中展示每条曲线在接近 0.5 的频点的值（可按需调整 target）
                if (ctx.ListView.View is GridView gridView)
                {
                    ctx.LeftGridViewColumnVisibilitys.Clear();
                    gridView.Columns.Clear();

                    var rows = new List<SFR2CurveSummary>();
                    if (sfrDetailViewReslut.HasResult)
                    {
                        foreach (var p in sfrDetailViewReslut.SFR2Result.result)
                        {
                            if (p?.data == null) continue;
                            foreach (var curve in p.data)
                            {
                                int n = curve?.SampleCount ?? 0;
                                if (n == 0) continue;

                                double target = 0.5; // 选择接近 0.5 的频点
                                int idx = 0;
                                double minDiff = double.MaxValue;
                                for (int i = 0; i < n; i++)
                                {
                                    double diff = System.Math.Abs(curve.frequency[i] - target);
                                    if (diff < minDiff)
                                    {
                                        minDiff = diff;
                                        idx = i;
                                    }
                                }

                                rows.Add(new SFR2CurveSummary
                                {
                                    name = p.name,
                                    id = curve.id,
                                    frequency = curve.frequency[idx],
                                    value = curve.domainSamplingData[idx]
                                });
                            }
                        }
                    }

                    var header = new List<string> { "name", "id", "frequency", "value" };
                    var bdHeader = new List<string> { "name", "id", "frequency", "value" };
                    for (int i = 0; i < header.Count; i++)
                        gridView.Columns.Add(new GridViewColumn() { Header = header[i], DisplayMemberBinding = new Binding(bdHeader[i]) });

                    ctx.ListView.ItemsSource = rows;
                }
            }
        }
    }
}
