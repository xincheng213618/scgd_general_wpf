using ColorVision.Database;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Results;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Algorithms;
using log4net;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Controls;
using System.Windows.Data;

namespace ColorVision.Engine.Templates.Jsons.RingGhost;

public sealed class RingGhostView : IViewResult
{
    public required LocalRingGhostResult Measurement { get; init; }
    public required string ResultFilePath { get; init; }
    public double GMR1 => Measurement.GMR1;
    public double GMR2 => Measurement.GMR2;
    public double? AvailableGMR2 => Measurement.UnresolvedInnerRing != null ? null : GMR2;
    public string Status => Measurement.UnresolvedInnerRing != null ? "二阶已检出" : Measurement.MeasurementStatus;
}

public sealed class ViewHandleRingGhost : IResultHandleBase
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(ViewHandleRingGhost));

    public override string Name => "圆环鬼影";
    public override List<ViewResultAlgType> CanHandle { get; } = [ViewResultAlgType.Ghost];
    public override bool CanHandle1(ViewResultAlg result) => result.Version == LocalRingGhostResult.ResultVersion && base.CanHandle1(result);
    public override void Load(ViewResultContext context, ViewResultAlg result)
    {
        if (result.ViewResults != null) return;
        var details = result.ReadPersistedDetails(DeatilCommonDao.Instance);
        if (details.Count != 1 || details[0].PId != result.Id) throw new InvalidDataException("鬼影结果需要唯一明细。");
        string? file = JsonConvert.DeserializeObject<ResultFile>(details[0].ResultJson)?.ResultFileName;
        if (string.IsNullOrWhiteSpace(file) || !Path.IsPathFullyQualified(file)) throw new InvalidDataException("鬼影结果文件路径无效。");
        result.ViewResults = new ObservableCollection<IViewResult>
        { new RingGhostView { Measurement = LocalRingGhostResult.Read(file), ResultFilePath = file } };
    }
    public override void Handle(ViewResultContext context, ViewResultAlg result)
    {
        Load(context, result);
        OpenSourceImage(context, result);
        var view = result.ViewResults.OfType<RingGhostView>().Single();
        string firstLabel = view.Measurement.HasCalibratedLuminance ? "GMR1" : "一阶参考比";
        string secondLabel = view.Measurement.HasCalibratedLuminance ? "GMR2" : "二阶参考比";
        if (context.ListView.View is GridView grid)
        {
            context.LeftGridViewColumnVisibilitys.Clear(); grid.Columns.Clear();
            foreach (var (label, key) in new[] { (firstLabel, nameof(view.GMR1)), (secondLabel, nameof(view.AvailableGMR2)) })
                grid.Columns.Add(new GridViewColumn { Header = label + " (%)", DisplayMemberBinding = new Binding(key) { StringFormat = "F4", TargetNullValue = "—" } });
        }
        context.ListView.ItemsSource = result.ViewResults;
        context.SideTextBox.Visibility = System.Windows.Visibility.Visible;
        string secondValue = view.AvailableGMR2 is double value ? $"{value:F4}%" : "—";
        context.SideTextBox.Text = $"{firstLabel}: {view.GMR1:F4}%\n{secondLabel}: {secondValue}\n{view.Status}\n{view.Measurement.MeasurementBasis}";
        if (view.Measurement.ResultWarning is { } warning)
            context.SideTextBox.Text += $"\n{warning}";
        _ = RenderWhenImageReadyAsync(context, result, view.Measurement);
    }

    private static async Task RenderWhenImageReadyAsync(ViewResultContext context, ViewResultAlg result, LocalRingGhostResult measurement)
    {
        ImageView image = context.ImageView;
        var rows = result.ViewResults;
        string path = result.FilePath;
        Task imageOpen = image.ImageOpenCompletion;
        try
        {
            // A pending CVRAW open can retain the prior bitmap until its new pixels are committed.
            await imageOpen;
            if (!ReferenceEquals(context.ListView.ItemsSource, rows) || !ReferenceEquals(image.ImageOpenCompletion, imageOpen) ||
                !string.Equals(image.Config.GetProperties<string>(ImageViewPropertyKeys.FilePath), path, StringComparison.OrdinalIgnoreCase)) return;

            RingGhostOverlayRenderer.Render(image, measurement.ImageWidth, measurement.ImageHeight,
                measurement.UnresolvedInnerRing is { } contour ? [.. measurement.Regions, contour] : measurement.Regions);
        }
        catch (Exception error)
        {
            // AlgorithmResultPresenter already handles file-open failures.
            if (imageOpen.IsCompletedSuccessfully)
                Log.Warn($"圆环鬼影叠图失败：resultId={result.Id}", error);
        }
    }

    public override void SideSave(ViewResultAlg result, string directory)
    {
        var view = result.ViewResults.OfType<RingGhostView>().Single();
        AlgorithmSideDataFiles.Write(result, directory, $"{result.Batch}_Ghost.json",
            path => File.WriteAllText(path, JsonConvert.SerializeObject(view.Measurement.GetOutputRatios())));
    }
}
