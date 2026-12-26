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
    public const string Version = "TrailingV2";
    internal const string LegacyVersion = "TrailingV1";

    public static TrailingWidthMeasurement Read(IReadOnlyList<DetailCommonModel> details, int masterId) => Read(details, masterId, Version);

    internal static TrailingWidthMeasurement Read(IReadOnlyList<DetailCommonModel> details, int masterId, string? version)
    {
        if (masterId <= 0 || details.Count != 1 || details[0].PId != masterId || string.IsNullOrWhiteSpace(details[0].ResultJson))
            throw new InvalidDataException("拖尾测量缺少唯一的关联明细。");
        return Parse(details[0].ResultJson, version);
    }

    internal static TrailingWidthMeasurement Parse(string json, string? version = Version)
    {
        if (version is not (Version or LegacyVersion)) throw new InvalidDataException("无法识别拖尾测量版本。");
        var m = JsonSerializer.Deserialize<TrailingWidthMeasurement>(json, AlgorithmJson.Options);
        if (m == null || m.Rows < 1 || m.Rows > (m.UsePoi && m.Columns == 1 ? 256 : 16)
            || m.Columns is < 1 or > 16 || m.ImageWidth < 32 || m.ImageHeight < 32
            || m.Blocks == null || m.Blocks.Length != m.Rows * m.Columns)
            throw new InvalidDataException("拖尾测量的图像或方块阵列不完整。");
        if (!(m.LowRatio > 0 && m.LowRatio < m.HighRatio && m.HighRatio <= 1))
            throw new InvalidDataException("拖尾测量的阈值比例无效。");
        // The two high crossings may share one peak pixel, e.g. at a 100% high threshold.
        for (int i = 0; i < m.Blocks.Length; i++)
        {
            var b = m.Blocks[i];
            if (b == null || b.Point != i + 1 || b.Reason != "" || !IsValidPeak(b.Peak)
                || b.X < 0 || b.Y < 0 || b.Width <= 0 || b.Height <= 0 || b.X > m.ImageWidth - b.Width || b.Y > m.ImageHeight - b.Height
                || b.SampleTop < b.Y || b.SampleHeight < 1 || b.SampleHeight > b.Y + b.Height - b.SampleTop
                || b.Left30X is not int l30 || b.Left80X is not int l80 || b.Right80X is not int r80 || b.Right30X is not int r30
                || l30 < 0 || l30 > l80 || l80 > r80 || r80 > r30 || r30 >= m.ImageWidth)
                throw new InvalidDataException($"拖尾测量 P{i + 1} 数据无效，请核对亮块及边缘过渡区域。");
            if (version == LegacyVersion)
            {
                if (l80 == r80 || b.SampleWidth != null || b.SampleLeft != null || b.VerticalPeak != null
                    || b.Top30Y != null || b.Top80Y != null || b.Bottom80Y != null || b.Bottom30Y != null)
                    throw new InvalidDataException($"拖尾测量 P{i + 1} 明细与版本不符。");
                continue;
            }
            if (!IsValidPeak(b.VerticalPeak) || b.SampleLeft is not int left || left < b.X
                || b.SampleWidth is not int width || width < 1 || width > b.X + b.Width - left
                || b.Top30Y is not int t30 || b.Top80Y is not int t80 || b.Bottom80Y is not int b80 || b.Bottom30Y is not int b30
                || t30 < 0 || t30 > t80 || t80 > b80 || b80 > b30 || b30 >= m.ImageHeight)
                throw new InvalidDataException($"拖尾测量 P{i + 1} 上下边缘数据无效，请核对取样范围和过渡区域。");
        }
        return m;

        // V1 used normalized RAW only. V2 may also contain physical Y peaks above 1 cd/m².
        bool IsValidPeak(double? value) => value is double peak && double.IsFinite(peak) && peak > 0
            && (version != LegacyVersion || peak <= 1);
    }
}

public sealed class ViewHandleTrailingWidth : IResultHandleBase
{
    private sealed record PointView(TrailingWidthMeasurement Measurement, TrailingWidthBlock Block) : IViewResult
    {
        public int WidthPx => Block.MaxPx!.Value;
    }

    public override string Name => "方块拖尾宽度";
    public override List<ViewResultAlgType> CanHandle { get; } = [ViewResultAlgType.TrailingWidth];
    public override bool CanHandle1(ViewResultAlg result) => base.CanHandle1(result)
        && result.Version is TrailingWidthHistory.Version or TrailingWidthHistory.LegacyVersion;

    public override void Load(ViewResultContext context, ViewResultAlg result)
    {
        if (result.ViewResults != null) return;
        var m = TrailingWidthHistory.Read(result.ReadPersistedDetails(DeatilCommonDao.Instance), result.Id, result.Version);
        result.ViewResults = new ObservableCollection<IViewResult>(m.Blocks.Select(b => new PointView(m, b)));
    }

    public override void Handle(ViewResultContext context, ViewResultAlg result)
    {
        Load(context, result);
        OpenSourceImage(context, result);
        var rows = result.ViewResults;
        var measurement = rows.OfType<PointView>().First().Measurement;
        string low = $"{measurement.LowRatio * 100:G12}%";
        string high = $"{measurement.HighRatio * 100:G12}%";
        if (context.ListView.View is GridView grid)
        {
            context.LeftGridViewColumnVisibilitys.Clear();
            grid.Columns.Clear();
            AddColumns(("点位", "Point"));
            if (measurement.UsePoi) AddColumns(("POI 名称", "PoiName"));
            if (result.Version == TrailingWidthHistory.Version) AddColumns(("上 (px)", "TopPx"), ("下 (px)", "BottomPx"));
            AddColumns(("左 (px)", "LeftPx"), ("右 (px)", "RightPx"));
            grid.Columns.Add(new GridViewColumn { Header = "最大值 (px)", DisplayMemberBinding = new Binding(nameof(PointView.WidthPx)) });
            AddColumns(($"左 {low} 列", "Left30X"), ($"左 {high} 列", "Left80X"), ($"右 {high} 列", "Right80X"), ($"右 {low} 列", "Right30X"));
            if (result.Version == TrailingWidthHistory.Version)
                AddColumns(($"上 {low} 行", "Top30Y"), ($"上 {high} 行", "Top80Y"), ($"下 {high} 行", "Bottom80Y"), ($"下 {low} 行", "Bottom30Y"));

            void AddColumns(params (string Header, string Property)[] columns)
            {
                foreach (var (header, property) in columns)
                    grid.Columns.Add(new GridViewColumn { Header = header, DisplayMemberBinding = new Binding("Block." + property) });
            }
        }
        context.ListView.ItemsSource = rows;
        context.SideTextBox.Visibility = Visibility.Visible;
        context.SideTextBox.Text = $"阈值 {low}–{high}  最大拖尾宽度 {rows.OfType<PointView>().Max(p => p.WidthPx)} px";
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
