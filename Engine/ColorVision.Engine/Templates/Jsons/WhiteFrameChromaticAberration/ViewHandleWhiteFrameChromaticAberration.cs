using ColorVision.Algorithms;
using ColorVision.Engine.FlowProcessing.Nodes;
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

namespace ColorVision.Engine.Templates.Jsons.WhiteFrameChromaticAberration;

public static class WhiteFrameChromaticAberrationHistory
{
    public static bool IsSupportedVersion(string? version) =>
        version == LocalWhiteFrameChromaticAberrationNode.ResultVersion
        || version == "LocalWhiteFrameChromaticAberrationV1";

    public static WhiteFrameChromaticAberrationResult Read(IReadOnlyList<DetailCommonModel> details, int masterId)
    {
        if (details.Count != 1 || details[0].PId != masterId || string.IsNullOrWhiteSpace(details[0].ResultJson))
            throw new InvalidDataException("白框色差缺少唯一的测量明细。");
        var result = JsonSerializer.Deserialize<WhiteFrameChromaticAberrationResult>(details[0].ResultJson, AlgorithmJson.Options)
            ?? throw new InvalidDataException("白框色差测量记录为空。");
        bool pixelsOnly = result.FovDist == 0 && result.CameraDegrees == 0;
        if (!pixelsOnly && (!double.IsFinite(result.FovDist) || result.FovDist < 1
            || result.CameraDegrees is < 0.001 or > 179 || !double.IsFinite(result.CameraDegrees)))
            throw new InvalidDataException("白框色差角度标定无效。");
        if (result.ImageWidth < 32 || result.ImageHeight < 32 || !double.IsFinite(result.AxisY)
            || !double.IsFinite(result.OpticalCenterXPx) || result.OpticalCenterXPx <= 0 || result.OpticalCenterXPx >= result.ImageWidth - 1
            || result.SampleTop < 0 || result.SampleBottom >= result.ImageHeight
            || result.AxisY < result.SampleTop || result.AxisY > result.SampleBottom
            || result.ValidRows < (result.UsedBandProfile ? 0 : 1) || result.ValidRows > result.SampleBottom - result.SampleTop + 1)
            throw new InvalidDataException("白框色差采样位置无效。");
        foreach (var channel in new[] { result.Red, result.Green, result.Blue })
        {
            if (channel == null || !double.IsFinite(channel.LeftPx) || !double.IsFinite(channel.RightPx)
                || channel.LeftPx < 0 || channel.RightPx > result.ImageWidth - 1 || channel.LeftPx >= channel.RightPx
                || (pixelsOnly ? channel.LeftDegrees.HasValue || channel.RightDegrees.HasValue
                    : !ValidAngle(channel.LeftDegrees) || !ValidAngle(channel.RightDegrees) || channel.LeftDegrees >= channel.RightDegrees))
                throw new InvalidDataException("白框色差通道结果无效。");
        }
        return result;
    }

    private static bool ValidAngle(double? angle) => angle is > -90 and < 90;
}

public sealed record WhiteFrameChromaticAberrationView(string Channel, double LeftPx, double RightPx,
    double? LeftDegrees, double? RightDegrees, double? HorizontalFovDegrees) : IViewResult
{
    public string[] QualityWarnings { get; init; } = [];
    public WhiteFrameChromaticAberrationResult? Measurement { get; init; }
}

public sealed class ViewHandleWhiteFrameChromaticAberration : IResultHandleBase
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(ViewHandleWhiteFrameChromaticAberration));
    public override string Name => "白框横向色差";
    public override List<ViewResultAlgType> CanHandle { get; } = [ViewResultAlgType.WhiteFrameChromaticAberration];
    public override bool CanHandle1(ViewResultAlg result) => base.CanHandle1(result)
        && WhiteFrameChromaticAberrationHistory.IsSupportedVersion(result.Version);

    public override void Load(ViewResultContext context, ViewResultAlg result)
    {
        if (result.ViewResults != null) return;
        var measurement = WhiteFrameChromaticAberrationHistory.Read(result.ReadPersistedDetails(DeatilCommonDao.Instance), result.Id);
        result.ViewResults = new ObservableCollection<IViewResult>
        {
            View("R", measurement.Red) with { QualityWarnings = measurement.QualityWarnings, Measurement = measurement },
            View("G", measurement.Green),
            View("B", measurement.Blue)
        };
    }

    public override void Handle(ViewResultContext context, ViewResultAlg result)
    {
        Load(context, result);
        OpenSourceImage(context, result);
        if (context.ListView.View is GridView grid)
        {
            context.LeftGridViewColumnVisibilitys.Clear();
            grid.Columns.Clear();
            foreach (var (header, property) in new[] { ("通道", "Channel"), ("左线 (px)", "LeftPx"), ("右线 (px)", "RightPx"),
                ("左侧 (°)", "LeftDegrees"), ("右侧 (°)", "RightDegrees"), ("水平 FOV (°)", "HorizontalFovDegrees") })
                grid.Columns.Add(new GridViewColumn { Header = header, DisplayMemberBinding = new Binding(property) { StringFormat = "F5" } });
        }
        context.ListView.ItemsSource = result.ViewResults;
        var channels = result.ViewResults.OfType<WhiteFrameChromaticAberrationView>().ToArray();
        var red = channels[0];
        var blue = channels[2];
        context.SideTextBox.Visibility = Visibility.Visible;
        context.SideTextBox.Text = $"左侧红蓝分离 {Math.Abs(red.LeftPx - blue.LeftPx):F4} px\n右侧红蓝分离 {Math.Abs(red.RightPx - blue.RightPx):F4} px";
        if (red.LeftDegrees.HasValue && blue.LeftDegrees.HasValue && red.RightDegrees.HasValue && blue.RightDegrees.HasValue)
            context.SideTextBox.Text += $"\n左侧色差 {Math.Abs(red.LeftDegrees.Value - blue.LeftDegrees.Value):F5}°\n右侧色差 {Math.Abs(red.RightDegrees.Value - blue.RightDegrees.Value):F5}°";
        if (red.QualityWarnings.Length > 0) context.SideTextBox.Text += "\n" + string.Join("\n", red.QualityWarnings);
        if (red.Measurement is { } measurement) _ = RenderWhenImageReadyAsync(context, result, measurement);
    }

    private static async Task RenderWhenImageReadyAsync(ViewResultContext context, ViewResultAlg result, WhiteFrameChromaticAberrationResult measurement)
    {
        ImageView image = context.ImageView;
        var rows = result.ViewResults;
        string path = result.FilePath;
        Task imageOpen = image.ImageOpenCompletion;
        try
        {
            await imageOpen;
            if (!ReferenceEquals(context.ListView.ItemsSource, rows) || !ReferenceEquals(image.ImageOpenCompletion, imageOpen)
                || !string.Equals(image.Config.GetProperties<string>(ImageViewPropertyKeys.FilePath), path, StringComparison.OrdinalIgnoreCase))
                return;
            WhiteFrameChromaticAberrationOverlayRenderer.Render(image, measurement);
        }
        catch (Exception error)
        {
            if (imageOpen.IsCompletedSuccessfully)
                Log.Warn($"白框色差叠图失败：resultId={result.Id}", error);
        }
    }

    private static WhiteFrameChromaticAberrationView View(string name, WhiteFrameChannel channel)
        => new(name, channel.LeftPx, channel.RightPx, channel.LeftDegrees, channel.RightDegrees, channel.HorizontalFovDegrees);
}
