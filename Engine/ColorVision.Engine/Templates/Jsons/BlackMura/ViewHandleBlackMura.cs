#pragma warning disable CA1725,CS8602

using ColorVision.Common.MVVM;
using ColorVision.Engine.Services;
using ColorVision.Database;
using ColorVision.ImageEditor.Draw;
using ColorVision.UI;
using ColorVision.UI.Extension;
using log4net;
using Newtonsoft.Json;
using SqlSugar;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace ColorVision.Engine.Templates.Jsons.BlackMura
{

    public class BlackMuraConfig : ViewModelBase, IConfig
    {

        public static BlackMuraConfig Instance =>  ConfigService.Instance.GetRequiredService<BlackMuraConfig>();

        public double WLvMaxScale { get => _WLvMaxScale; set { _WLvMaxScale = value; OnPropertyChanged(); } }
        private double _WLvMaxScale = 1;

        public double WLvMinScale { get => _WLvMinScale; set { _WLvMinScale = value; OnPropertyChanged(); } }
        private double _WLvMinScale = 1;

        public double WZaRelMaxScale { get => _WZaRelMaxScale; set { _WZaRelMaxScale = value; OnPropertyChanged(); } }
        private double _WZaRelMaxScale = 1;


        public double BLvMaxScale { get => _BLvMaxScale; set { _BLvMaxScale = value; OnPropertyChanged(); } }
        private double _BLvMaxScale = 1;

        public double BLvMinScale { get => _BLvMinScale; set { _BLvMinScale = value; OnPropertyChanged(); } }
        private double _BLvMinScale = 1;

        public double BZaRelMaxScale { get => _BZaRelMaxScale; set { _BZaRelMaxScale = value; OnPropertyChanged(); } }
        private double _BZaRelMaxScale = 1;

    }


    public class FloatPoint
    {
        public double X { get; set; }
        public double Y { get; set; }

         public Point ToPoint()
        {
            return new Point(X, Y);
        }
    }



    public class ViewHandleBlackMura : IResultHandleBase
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(ViewHandleBlackMura));

        public override string Name => "BlackMura";

        public override List<ViewResultAlgType> CanHandle { get; } = new List<ViewResultAlgType>() { ViewResultAlgType.BlackMura_Calc};

        private static string EscapeCsvField(string field)
        {
            if (field.Contains(',' ) || field.Contains('"') || field.Contains('\n'))
            {
                field = field.Replace("\"", "\"\"");
                return $"\"{field}\"";
            }
            return field;
        }

        public override void SideSave(ViewResultAlg result, string selectedPath)
        {
            var blackMuraViews = result.ViewResults.ToSpecificViewResults<BlackMuraView>();
            if (blackMuraViews.Count == 0)
                throw new InvalidDataException($"BlackMura 结果 {result.Id} 没有可导出的测量明细。");

            var csvBuilder = new StringBuilder();

            List<string> header = new List<string>();
            var properties = typeof(BlackMuraView).GetProperties().Where(property => !property.IsDefined(typeof(JsonIgnoreAttribute))).ToArray();

            // 递归构建头部
            foreach (var prop in properties)
            {
                var columnName = prop.GetCustomAttribute<SugarColumn>()?.ColumnName ?? prop.Name;
                if (prop.PropertyType.IsClass && prop.PropertyType != typeof(string))
                {
                    var nestedProperties = prop.PropertyType.GetProperties();
                    foreach (var nestedProp in nestedProperties)
                    {
                        var nestedColumnName = $"{nestedProp.Name}";
                        header.Add(nestedColumnName);
                    }
                }
                else
                {
                    header.Add(columnName);
                }
            }

            foreach (var item in blackMuraViews)
            {
                List<string> content = new List<string>();
                foreach (var prop in properties)
                {
                    var value = prop.GetValue(item);
                    if (prop.PropertyType.IsClass && prop.PropertyType != typeof(string))
                    {
                        var nestedProperties = prop.PropertyType.GetProperties();
                        foreach (var nestedProp in nestedProperties)
                        {
                            object? nestedValue = (value, nestedProp.Name) switch
                            {
                                (ResultJson measurement, nameof(ResultJson.LvAvg)) => measurement.ReportedLvAvg,
                                (ResultJson measurement, nameof(ResultJson.Uniformity)) => measurement.ReportedUniformity,
                                (ResultJson measurement, nameof(ResultJson.ZaRelMax)) => measurement.ReportedZaRelMax,
                                _ => nestedProp.GetValue(value),
                            };
                            content.Add(EscapeCsvField(nestedValue?.ToString() ?? string.Empty));
                        }
                    }
                    else
                    {
                        content.Add(EscapeCsvField(value?.ToString() ?? string.Empty));
                    }
                }
                csvBuilder.AppendLine(string.Join(",", content));
            }

            Directory.CreateDirectory(selectedPath);
            string filePath = Path.Combine(selectedPath, result.ResultType + ".csv");
            string headerLine = string.Join(",", header);
            if (!File.Exists(filePath))
                csvBuilder.Insert(0, headerLine + "\n");
            else if (!File.ReadLines(filePath).Any(line => line == headerLine))
                csvBuilder.Insert(0, "\n" + headerLine + "\n");
            File.AppendAllText(filePath, csvBuilder.ToString(), Encoding.UTF8);
        }

        private static void ShowSourceImage(ViewResultContext ctx, ViewResultAlg result)
        {
            ctx.ImageView.ImageShow.Clear();
            OpenSourceImage(ctx, result);
            log.Info(result.FilePath);

            foreach (BlackMuraView viewResult in result.ViewResults?.OfType<BlackMuraView>() ?? [])
            {
                if (viewResult.AreaPoints is not { } points)
                    continue;

                DVPolygon polygon = new();
                polygon.Attribute.Brush = Brushes.Transparent;
                polygon.Attribute.Pen = new Pen(Brushes.Red, 1);
                foreach (FloatPoint point in points)
                    polygon.Points.Add(point.ToPoint());

                polygon.IsComple = true;
                polygon.Render();
                ctx.ImageView.AddVisual(polygon);
            }

            Application.Current.Dispatcher.BeginInvoke(() => ctx.ImageView.Zoombox1.ZoomUniform());
        }

        private static void ShowAaImage(ViewResultContext ctx, ViewResultAlg result)
        {
            ctx.ImageView.ImageShow.Clear();
            if (result.ViewResults?.OfType<BlackMuraView>().FirstOrDefault() is not { } viewResult)
                return;

            if (File.Exists(viewResult.Outputfile.AAPath))
                ctx.ImageView.OpenImage(viewResult.Outputfile.AAPath);

            ResultJson details = viewResult.ResultJson;
            DVCircleText maxCircle = new();
            maxCircle.Attribute.Center = new Point(details.MaxPtX, details.MaxPtY);
            maxCircle.Attribute.Radius = details.Nle;
            maxCircle.Attribute.Brush = Brushes.Transparent;
            maxCircle.Attribute.Pen = new Pen(Brushes.Red, 1);
            maxCircle.Attribute.Id = -1;
            maxCircle.Attribute.Text = string.Empty;
            maxCircle.Attribute.Msg = $"Max({details.MaxPtX},{details.MaxPtY}) Lv:{details.LvMax}";
            maxCircle.Render();
            ctx.ImageView.AddVisual(maxCircle);

            DVCircleText minCircle = new();
            minCircle.Attribute.Center = new Point(details.MinPtX, details.MinPtY);
            minCircle.Attribute.Radius = details.Nle;
            minCircle.Attribute.Brush = Brushes.Transparent;
            minCircle.Attribute.Pen = new Pen(Brushes.Yellow, 1);
            minCircle.Attribute.Id = -1;
            minCircle.Attribute.Text = string.Empty;
            minCircle.Attribute.Msg = $"Min({details.MinPtX},{details.MinPtY}) Lv:{details.LvMin}";
            minCircle.Render();
            ctx.ImageView.AddVisual(minCircle);

            Application.Current.Dispatcher.BeginInvoke(() => ctx.ImageView.Zoombox1.ZoomUniform());
        }


        public override void Load(ViewResultContext ctx, ViewResultAlg result)
        {
            if (result.ViewResults != null || !result.TryReadPersistedDetails(BlackMuraDao.Instance, out var details) || details.Count == 0)
                return;

            var views = new ObservableCollection<IViewResult>();
            BlackMuraConfig config = BlackMuraConfig.Instance;
            foreach (var item in details)
            {
                try
                {
                    var view = new BlackMuraView(item);
                    ApplyMeasurementScales(view.ResultJson, config);
                    views.Add(view);
                }
                catch (Exception error) when (error is JsonException or InvalidDataException)
                {
                    log.Warn($"BlackMura 明细不可用：resultId={result.Id}, detailId={item.Id}", error);
                    return;
                }
            }

            result.ViewResults = views;
            var menu = result.ContextMenu;
            menu.Items.Add(new MenuItem { Header = Properties.Resources.SplitDiagram, Command = new RelayCommand(_ => ShowSourceImage(ctx, result)) });
            menu.Items.Add(new MenuItem { Header = Properties.Resources.AARegion, Command = new RelayCommand(_ => ShowAaImage(ctx, result)) });
        }

        private static void ApplyMeasurementScales(ResultJson measurement, BlackMuraConfig config)
        {
            measurement.LvMax *= config.WLvMaxScale;
            measurement.LvMin *= config.WLvMinScale;
            measurement.ReportedZaRelMax *= config.WZaRelMaxScale;
            measurement.ReportedUniformity = measurement.LvMax == 0 ? null : measurement.LvMin / measurement.LvMax * 100;

            if (!double.IsFinite(measurement.LvMax) || !double.IsFinite(measurement.LvMin)
                || !IsFiniteOrMissing(measurement.ReportedLvAvg) || !IsFiniteOrMissing(measurement.ReportedZaRelMax)
                || !IsFiniteOrMissing(measurement.ReportedUniformity))
                throw new InvalidDataException("BlackMura 明细包含非有限亮度或均匀度。");
        }

        private static bool IsFiniteOrMissing(double? value) => !value.HasValue || double.IsFinite(value.Value);

        public override void Handle(ViewResultContext ctx, ViewResultAlg result)
        {
            ShowSourceImage(ctx, result);

            List<string> header = new() { "LvAvg", "LvMax", "LvMin", "Uniformity(%)", "ZaRelMax", "AreaJsonVal" };
            List<string> bdHeader = new() { nameof(BlackMuraView.DisplayLvAvg), "ResultJson.LvMax", "ResultJson.LvMin",
                nameof(BlackMuraView.DisplayUniformity), nameof(BlackMuraView.DisplayZaRelMax), nameof(BlackMuraView.AreaJsonVal) };

            if (ctx.ListView.View is GridView gridView)
            {
                ctx.LeftGridViewColumnVisibilitys.Clear();
                gridView.Columns.Clear();
                for (int i = 0; i < header.Count; i++)
                    gridView.Columns.Add(new GridViewColumn() { Header = header[i], DisplayMemberBinding = new Binding(bdHeader[i]) });
                ctx.ListView.ItemsSource = result.ViewResults;
            }

            ctx.SideTextBox.Visibility = System.Windows.Visibility.Visible;
            ctx.SideTextBox.Text = result.ViewResults?.OfType<BlackMuraView>().FirstOrDefault()?.ToJsonN() ?? string.Empty;
        }



    }
}
