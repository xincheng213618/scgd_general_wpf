using ColorVision.Core;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.SurfaceDefect;
using ColorVision.Themes;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using static ColorVision.ImageEditor.DisplayText;

namespace ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.P2;

/// <summary>Read-only snapshot for the two native defect detectors. Editing and execution belong to the workbench.</summary>
public partial class P2JsonAnalysisWindow : Window
{
    private readonly IAlgorithmOverlayRegistration? _overlay;

    private P2JsonAnalysisWindow(ImageSelectionScope scope, RoiRect roi, string configuration, IAlgorithmOverlayRegistration? overlay)
    {
        InitializeComponent();
        this.ApplyCaption();
        _overlay = overlay;
        ClearOverlayButton.IsEnabled = overlay != null;
        ConfigurationText.Text = configuration;
        InputDescriptionText.Text = $"{Get("输入图像尺寸")}   {scope.PixelWidth} × {scope.PixelHeight} px     ROI   {P2RoiHelper.Describe(roi)}";
    }

    internal P2JsonAnalysisWindow(ImageSelectionScope scope, RoiRect roi, string configuration,
        P2NativeResult result, IAlgorithmOverlayRegistration? overlay) : this(scope, roi, configuration, overlay)
    {
        Title = Properties.Resources.Algorithm_GhostDetection;
        SummaryText.Text = GhostLocalAnalysis.BuildSummary(result.Json);
        MetricsGrid.ItemsSource = P2ResultRows.Build(result.Json);
        ResultText.Text = P2NativeJson.Format(result.RawJson);
        StatusText.Text = Status(result.Json.Value<bool?>("success") == true, result.Json.Value<string>("statusCode"), result.Json.Value<string>("message"));
        if (result.Json["warnings"] is JArray { Count: > 0 } warnings)
            StatusText.Text += Environment.NewLine + string.Join(Environment.NewLine, warnings.Values<string>());
    }

    internal P2JsonAnalysisWindow(ImageSelectionScope scope, RoiRect roi, string configuration,
        SurfaceDefectNativeResult result, IAlgorithmOverlayRegistration? overlay) : this(scope, roi, configuration, overlay)
    {
        Title = Properties.Resources.Algorithm_SurfaceDefects;
        SummaryText.Text = SurfaceDefectAnalysis.BuildHeaderSummary(result);
        DescriptionColumn.Visibility = Visibility.Visible;
        MetricsGrid.ItemsSource = SurfaceRows(result);
        DefectsGrid.ItemsSource = result.Defects;
        DefectsTab.Visibility = Visibility.Visible;
        DefectsTab.IsSelected = result.Defects.Count > 0;
        ResultText.Text = P2NativeJson.Format(result.RawJson);
        StatusText.Text = Status(result.Success, result.StatusCode, result.Message);
    }

    private static string Status(bool success, string? code, string? message)
    {
        string state = success ? "OK" : "NG";
        string text = $"{Get("状态")}   {state}";
        if (!string.IsNullOrWhiteSpace(code) && !state.Equals(code, StringComparison.OrdinalIgnoreCase))
            text += "    " + code;
        if (!string.IsNullOrWhiteSpace(message) && !state.Equals(message, StringComparison.OrdinalIgnoreCase)
            && !message.Equals(code, StringComparison.OrdinalIgnoreCase))
            text += "    " + message;
        return text;
    }

    private static IEnumerable<SurfaceDefectSummaryRow> SurfaceRows(SurfaceDefectNativeResult result)
    {
        yield return new("Status", result.Success ? "OK" : "NG", result.StatusCode ?? string.Empty);
        yield return new("Count", result.Count.ToString(CultureInfo.InvariantCulture), Get("输出缺陷数量"));
        if (result.Summary is { } summary)
        {
            yield return new("Dark Count", summary.DarkCount.ToString(CultureInfo.InvariantCulture), Get("暗缺陷数量"));
            yield return new("Bright Count", summary.BrightCount.ToString(CultureInfo.InvariantCulture), Get("亮缺陷数量"));
            yield return new("Max Severity", summary.MaxSeverity.ToString("F5", CultureInfo.InvariantCulture), Get("最大严重度"));
            yield return new("Mean Severity", summary.MeanSeverity.ToString("F5", CultureInfo.InvariantCulture), Get("平均严重度"));
            yield return new("Grade", summary.Grade ?? string.Empty, Get("综合等级"));
        }
        if (result.Image is { } image)
        {
            yield return new("Image", $"{image.Width} × {image.Height}", Get("输入图像尺寸"));
            if (image.Roi is { } roi) yield return new("ROI", roi.Display, Get("实际计算区域"));
        }
    }

    private void ClearOverlay_Click(object sender, RoutedEventArgs e)
    {
        _overlay?.Remove();
        ClearOverlayButton.IsEnabled = false;
        ActionStatus.Text = Get("Overlay 已清除。");
    }

    private void CopyConfig_Click(object sender, RoutedEventArgs e) => Copy(ConfigurationText.Text, Get("配置 JSON 已复制。"));
    private void CopyResult_Click(object sender, RoutedEventArgs e) => Copy(ResultText.Text, Get("结果 JSON 已复制。"));

    private void Copy(string text, string confirmation)
    {
        try
        {
            Clipboard.SetText(text);
            ActionStatus.Text = confirmation;
        }
        catch (ExternalException error) { ActionStatus.Text = error.Message; }
    }
}
