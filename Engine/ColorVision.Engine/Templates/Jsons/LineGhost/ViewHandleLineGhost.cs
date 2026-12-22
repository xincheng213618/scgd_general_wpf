using ColorVision.Algorithms;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Results;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Algorithms;
using log4net;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace ColorVision.Engine.Templates.Jsons.LineGhost;

public static class LineGhostHistory
{
    public const string Version = "LineV1";

    public static LineGhostMeasurement Read(IReadOnlyList<DetailCommonModel> details, int masterId)
    {
        if (masterId <= 0 || details.Count != 1 || details[0].PId != masterId || string.IsNullOrWhiteSpace(details[0].ResultJson))
            throw new InvalidDataException("五点重影缺少唯一的关联明细。");
        return Parse(details[0].ResultJson);
    }

    internal static LineGhostMeasurement Parse(string json)
    {
        var m = JsonSerializer.Deserialize<LineGhostMeasurement>(json, AlgorithmJson.Options);
        if (m == null || !Enum.IsDefined(m.Direction) || m.ImageWidth < 32 || m.ImageHeight < 32 || m.Points?.Length != 5)
            throw new InvalidDataException("五点重影图像尺寸、方向或点数无效。");
        bool vertical = m.Direction == LineGhostDirection.Vertical;
        for (int i = 0; i < m.Points.Length; i++)
        {
            var p = m.Points[i];
            if (p == null || p.Point != i + 1 || p.Width < 9 || p.Height < 9 || p.X < 0 || p.Y < 0
                || p.X > m.ImageWidth - p.Width || p.Y > m.ImageHeight - p.Height
                || p.SampleLength < 5 || p.SampleStart < (vertical ? p.Y : p.X)
                || p.SampleStart > (vertical ? p.Y + p.Height : p.X + p.Width) - p.SampleLength
                || !double.IsFinite(p.Primary) || !double.IsFinite(p.Ghost) || !double.IsFinite(p.Slope)
                || (p.DistancePx == 0 ? p.SeparatedBands is < 0 or > 1 : p.SeparatedBands is < 4 or > 5))
                throw new InvalidDataException($"五点重影 P{i + 1} 数据无效。");
            double drift = Math.Abs(p.Slope) * (p.SampleLength - 1) / 2;
            if (Math.Min(p.Primary, p.Ghost) - drift <= (vertical ? p.X : p.Y)
                || Math.Max(p.Primary, p.Ghost) + drift >= (vertical ? p.X + p.Width : p.Y + p.Height) - 1)
                throw new InvalidDataException($"五点重影 P{i + 1} 中心线超出检测框。");
        }
        return m;
    }
}

public sealed class ViewHandleLineGhost : IResultHandleBase
{
    private sealed record PointView(LineGhostMeasurement Measurement, LineGhostPoint Position) : IViewResult;

    public override string Name => "五点重影间距";
    public override List<ViewResultAlgType> CanHandle { get; } = [ViewResultAlgType.Ghost];
    public override bool CanHandle1(ViewResultAlg result) => base.CanHandle1(result) && result.Version == LineGhostHistory.Version;

    public override void Load(ViewResultContext context, ViewResultAlg result)
    {
        if (result.ViewResults != null) return;
        var m = LineGhostHistory.Read(result.ReadPersistedDetails(DeatilCommonDao.Instance), result.Id);
        result.ViewResults = new ObservableCollection<IViewResult>(m.Points.Select(b => new PointView(m, b)));
    }

    public override void Handle(ViewResultContext context, ViewResultAlg result)
    {
        Load(context, result);
        OpenSourceImage(context, result);
        var rows = result.ViewResults;
        var measurement = rows.OfType<PointView>().First().Measurement;
        if (context.ListView.View is GridView grid)
        {
            context.LeftGridViewColumnVisibilitys.Clear();
            grid.Columns.Clear();
            foreach (var (label, field) in new[] { ("点位", "Point"), ("间距 (px)", "DistancePx"),
                ("原像中心 (px)", "Primary"), ("鬼影中心 (px)", "Ghost"), ("分离截面数", "SeparatedBands") })
                grid.Columns.Add(new GridViewColumn { Header = label, DisplayMemberBinding = new Binding("Position." + field) { StringFormat = "0.###" } });
        }
        context.ListView.ItemsSource = rows;
        context.SideTextBox.Visibility = Visibility.Visible;
        context.SideTextBox.Text = measurement.Direction == LineGhostDirection.Vertical ? "竖线图 · 水平间距 X" : "横线图 · 垂直间距 Y";
        _ = RenderAsync();

        async Task RenderAsync()
        {
            var image = context.ImageView;
            Task opening = image.ImageOpenCompletion;
            string path = result.FilePath;
            try
            {
                await opening;
                if (!string.IsNullOrEmpty(path) && ReferenceEquals(context.ListView.ItemsSource, rows)
                    && ReferenceEquals(image.ImageOpenCompletion, opening)
                    && string.Equals(image.Config.GetProperties<string>(ImageViewPropertyKeys.FilePath), path, StringComparison.OrdinalIgnoreCase))
                    LineGhostOverlayRenderer.Render(image, measurement);
            }
            catch (Exception ex)
            {
                if (opening.IsCompletedSuccessfully) LogManager.GetLogger(typeof(ViewHandleLineGhost)).Warn("五点重影叠图失败", ex);
            }
        }
    }
}
