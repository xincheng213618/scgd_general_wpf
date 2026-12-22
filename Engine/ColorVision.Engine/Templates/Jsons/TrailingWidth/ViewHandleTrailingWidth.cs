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

namespace ColorVision.Engine.Templates.Jsons.TrailingWidth;

public static class TrailingWidthHistory
{
    public const string Version = "TrailingV1";

    public static TrailingWidthMeasurement Read(IReadOnlyList<DetailCommonModel> details, int masterId)
    {
        if (masterId <= 0 || details.Count != 1 || details[0].PId != masterId || string.IsNullOrWhiteSpace(details[0].ResultJson))
            throw new InvalidDataException("拖尾测量缺少唯一的关联明细。");
        return Parse(details[0].ResultJson);
    }

    internal static TrailingWidthMeasurement Parse(string json)
    {
        var m = JsonSerializer.Deserialize<TrailingWidthMeasurement>(json, AlgorithmJson.Options);
        if (m == null || m.Rows is < 1 or > 16 || m.Columns is < 1 or > 16 || m.ImageWidth < 32 || m.ImageHeight < 32
            || m.Blocks == null || m.Blocks.Length != m.Rows * m.Columns)
            throw new InvalidDataException("拖尾测量的图像或方块阵列不完整。");
        for (int i = 0; i < m.Blocks.Length; i++)
        {
            var b = m.Blocks[i];
            if (b == null || b.Point != i + 1 || b.Reason != "" || b.Peak is not (> 0 and <= 1)
                || b.X < 0 || b.Y < 0 || b.Width <= 0 || b.Height <= 0 || b.X > m.ImageWidth - b.Width || b.Y > m.ImageHeight - b.Height
                || b.SampleTop < b.Y || b.SampleHeight < 1 || b.SampleHeight > b.Y + b.Height - b.SampleTop
                || b.Left30X is not int l30 || b.Left80X is not int l80 || b.Right80X is not int r80 || b.Right30X is not int r30
                || l30 < 0 || l30 > l80 || l80 >= r80 || r80 > r30 || r30 >= m.ImageWidth)
                throw new InvalidDataException($"拖尾测量 P{i + 1} 数据无效，请核对亮块及两侧过渡区域。");
        }
        return m;
    }
}

public sealed class ViewHandleTrailingWidth : IResultHandleBase
{
    private sealed record PointView(TrailingWidthMeasurement Measurement, TrailingWidthBlock Block) : IViewResult
    {
        public int WidthPx => Math.Max(Block.LeftPx!.Value, Block.RightPx!.Value);
    }

    public override string Name => "方块拖尾宽度";
    public override List<ViewResultAlgType> CanHandle { get; } = [ViewResultAlgType.TrailingWidth];
    public override bool CanHandle1(ViewResultAlg result) => base.CanHandle1(result) && result.Version == TrailingWidthHistory.Version;

    public override void Load(ViewResultContext context, ViewResultAlg result)
    {
        if (result.ViewResults != null) return;
        var m = TrailingWidthHistory.Read(result.ReadPersistedDetails(DeatilCommonDao.Instance), result.Id);
        result.ViewResults = new ObservableCollection<IViewResult>(m.Blocks.Select(b => new PointView(m, b)));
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
            grid.Columns.Add(new GridViewColumn { Header = "点位", DisplayMemberBinding = new Binding("Block.Point") });
            grid.Columns.Add(new GridViewColumn { Header = "拖尾 (px)", DisplayMemberBinding = new Binding(nameof(PointView.WidthPx)) });
            foreach (var (header, property) in new[] { ("左 (px)", "LeftPx"), ("右 (px)", "RightPx"),
                ("左 30% 列", "Left30X"), ("左 80% 列", "Left80X"), ("右 80% 列", "Right80X"), ("右 30% 列", "Right30X") })
                grid.Columns.Add(new GridViewColumn { Header = header, DisplayMemberBinding = new Binding("Block." + property) });
        }
        context.ListView.ItemsSource = rows;
        context.SideTextBox.Visibility = Visibility.Visible;
        context.SideTextBox.Text = $"最大拖尾宽度  Max {rows.OfType<PointView>().Max(p => p.WidthPx)} px";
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
                    TrailingWidthOverlayRenderer.Render(image, measurement);
            }
            catch (Exception ex)
            {
                if (opening.IsCompletedSuccessfully) LogManager.GetLogger(typeof(ViewHandleTrailingWidth)).Warn("拖尾叠图失败", ex);
            }
        }
    }
}
