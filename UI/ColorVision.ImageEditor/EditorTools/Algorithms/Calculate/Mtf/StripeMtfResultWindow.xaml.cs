using LocalizedText = global::ColorVision.ImageEditor.DisplayText;
using ColorVision.Common.Utilities;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.Algorithms.Mtf;
using ColorVision.Themes;
using Newtonsoft.Json.Linq;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using ColorConversionCodes = OpenCvSharp.ColorConversionCodes;

namespace ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.Mtf;

public partial class StripeMtfResultWindow : Window
{
    private sealed record GroupRow(string Name, double Horizontal, double Vertical, double Average);

    public StripeMtfResultWindow(JObject result, StripeMtfParameters parameters, double elapsedMs)
    {
        InitializeComponent(); this.ApplyCaption();
        Summary.Text = BuildHeading(result, parameters, elapsedMs);
        Measurements.ItemsSource = BuildRows(result);
        Groups.ItemsSource = (result["resultChild"] as JArray ?? []).Select(g => new GroupRow(g.Value<string>("name")!,
            g.Value<double>("horizontalAverage"), g.Value<double>("verticalAverage"), g.Value<double>("Average"))).ToArray();
        GroupsTab.Visibility = parameters.IsFourPart ? Visibility.Visible : Visibility.Collapsed;
        JsonText.Text = result.ToString();
    }

    internal void EnableReview(CurveSource source, StripeMtfParameters options, StripeMtfSignal signal)
    {
        Summary.Text = signal.Label + " · " + Summary.Text;
        var rows = ((StripeMtfRow[])Measurements.ItemsSource).ToLookup(row => row.Name);
        string hint = ReviewHint.Text = LocalizedText.Get("双击测量行或按 Enter 查看条纹取样曲线。");
        MeasurementCurveWindow.Attach<StripeMtfRow>(Measurements, hint, row => Open(row.Name, row.Id));
        MeasurementCurveWindow.Attach<GroupRow>(Groups, hint, group => Open(group.Name, null));

        void Open(string name, int? selected)
        {
            var group = rows[name].ToArray();
            int index = Array.FindIndex(group, item => item.Id == selected);
            var choices = group.Select(item => $"{item.Position(options)}    {item.Value:F6}{(options.PercentageDisplay ? "%" : "")}").ToArray();
            MeasurementCurveWindow.Open(this, source, name, $"{name} · {LocalizedText.Get("条纹 MTF")}", choices, Math.Max(0, index),
                (i, token) => group[i].ReadAsync(source, options, signal, token));
        }
    }

    internal static string BuildHeading(JObject result, StripeMtfParameters parameters, double elapsedMs) =>
        LocalizedText.Get(parameters.Method.ToDescription()) + " · " +
        LocalizedText.Format($"{result["result"]!.Count()} 个测量框 · {(parameters.PercentageDisplay ? LocalizedText.Get("百分数 (%)") : LocalizedText.Get("比例值"))} · 计算 {elapsedMs:F2} ms");

    internal static StripeMtfRow[] BuildRows(JObject result) => result["result"]!.Select(r => new StripeMtfRow(
        r.Value<string>("name")!, r.Value<int?>("id"), r.Value<double>("mtfValue"), r.Value<int>("x"), r.Value<int>("y"), r.Value<int>("w"), r.Value<int>("h"))).ToArray();

    private void CopyJson(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(JsonText.Text); }
        catch (Exception error) { MessageBox.Show(this, error.Message, LocalizedText.Get("复制失败")); }
    }
}

internal readonly record struct StripeMtfSignal(bool Calibrated, bool Monochrome, ColorConversionCodes Conversion)
{
    internal string Label => LocalizedText.Get(Calibrated ? "校正亮度 Y (cd/m²)" : Monochrome ? "原图灰度" : "加权灰度");
}

internal sealed record StripeMtfRow(string Name, int? Id, double Value, int X, int Y, int Width, int Height)
{
    internal string Position(StripeMtfParameters options)
    {
        if (Id is not int id) return options.Pattern == StripeMtfPattern.Horizontal ? "H" : "V";
        string corner = LocalizedText.Get(id switch { 0 => "左上", 1 => "右上", 2 => "右下", _ => "左下" });
        return $"{id} · {corner} · {((id % 2 == 0) == options.FirstIsHorizontal ? "H" : "V")}";
    }

    private async Task<StripeMtfTrace> InspectAsync(CurveSource source, StripeMtfParameters options, StripeMtfSignal signal, CancellationToken token)
    {
        source.Check();
        var roi = new MtfRoi(Name, X, Y, Width, Height);
        if (signal.Calibrated)
        {
            var input = await ImageAlgorithmInputFactory.TryAcquireLuminanceRegionAsync(source.Image, new(X, Y, Width, Height), token);
            if (input != null) roi = new(Name, 0, 0, Width, Height);
            else input = await ImageAlgorithmInputFactory.TryAcquireLuminanceAsync(source.Image, source.Scope, token)
                ?? throw new InvalidOperationException(LocalizedText.Get("无法读取本次测量的校正亮度 Y，请重新加载原图。"));
            using var plane = input.Image;
            return await Task.Run(() => StripeMtfAnalyzer.InspectLuminance(input, roi, options), token);
        }
        using var lease = source.Image.AcquireImageFrame();
        if (lease == null || lease.Revision != source.Scope.SourceRevision)
            throw new InvalidOperationException(LocalizedText.Get("原图已切换或发生变化，请重新测量后查看曲线。"));
        return await Task.Run(() => StripeMtfAnalyzer.Inspect(lease.Image, roi, options, signal.Conversion), token);
    }

    internal async Task<MeasurementCurve> ReadAsync(CurveSource source, StripeMtfParameters options, StripeMtfSignal signal, CancellationToken token)
    {
        var trace = await InspectAsync(source, options, signal, token);
        token.ThrowIfCancellationRequested();
        string Format(double value) => options.PercentageDisplay ? $"{value * 100:F6}%" : $"{value:F6}";
        string value = $"MTF   {Format(trace.Contrast)}";
        string detail = $"{Position(options)}   ·   ROI ({X}, {Y})  {Width} × {Height} px   ·   {signal.Label}   ·   {LocalizedText.Get(options.Method.ToDescription())}";
        if (trace is StripeHistogram histogram)
        {
            return new(value, detail + "   ·   " + LocalizedText.Format($"每端取 {histogram.TakenPerTail} 个像素"),
                signal.Calibrated ? signal.Label : LocalizedText.Get("灰度级"), LocalizedText.Get("像素数"),
                Enumerable.Range(0, histogram.Counts.Length).Select(i => histogram.FirstLevel + i * histogram.Step).ToArray(),
                [new(LocalizedText.Get("像素数"), Array.ConvertAll(histogram.Counts, n => (double)n))],
                [new(histogram.Low, CurveColor.Low, $"L  {histogram.Low:G7}"), new(histogram.High, CurveColor.High, $"H  {histogram.High:G7}")]);
        }

        var profile = (StripeProfile)trace;
        string level = signal.Calibrated ? signal.Label : LocalizedText.Get("平均灰度");
        int first = profile.AlongY ? Y : X;
        ScottPlot.Coordinates Mark(int i) => new(first + i, profile.Levels[i]);
        string Cycle(int i)
        {
            int n = Array.FindIndex(profile.Periods, p => i >= p.Start && i < p.End);
            if (n < 0) return "     " + LocalizedText.Get("非完整周期，未计入");
            var p = profile.Periods[n];
            return "     " + LocalizedText.Format($"周期 {n + 1} · {p.End - p.Start} px") +
                $"     H  {profile.Levels[p.Peak]:G7}    L  {profile.Levels[p.Valley]:G7}    MTF  {Format(p.Contrast)}";
        }
        return new(value, detail + "   ·   " + LocalizedText.Format($"{profile.Periods.Length} 个完整周期"),
            LocalizedText.Get(profile.AlongY ? "原图行号 Y (px)" : "原图列号 X (px)"), level,
            Enumerable.Range(first, profile.Levels.Length).Select(i => (double)i).ToArray(), [new(level, profile.Levels)],
            [new(profile.Threshold, CurveColor.Reference, $"Otsu  {profile.Threshold:G7}", Horizontal: true)],
            [new(LocalizedText.Get("峰值"), profile.Periods.Select(p => Mark(p.Peak)).ToArray(), CurveColor.High),
             new(LocalizedText.Get("谷值"), profile.Periods.Select(p => Mark(p.Valley)).ToArray(), CurveColor.Low)], Cycle);
    }
}
