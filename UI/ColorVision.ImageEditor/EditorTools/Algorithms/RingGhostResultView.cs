using ColorVision.Algorithms;
using ColorVision.ImageEditor.Algorithms;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using LocalizedText = global::ColorVision.ImageEditor.DisplayText;

namespace ColorVision.ImageEditor.EditorTools.Algorithms;

internal static class RingGhostResultView
{
    internal static FrameworkElement Create(AlgorithmResult result)
    {
        var body = new StackPanel { Margin = new Thickness(24, 20, 24, 8) };
        var rings = result.GetArtifact<AlgorithmTableArtifact>("ring-ghost-candidates")?.Rows;
        var details = result.GetArtifact<AlgorithmStructuredDataArtifact>("ring-ghost-measurement")?.Data ?? default;
        bool hasLuminance = details.ValueKind == JsonValueKind.Object
            && details.TryGetProperty("signalUnit", out var unit) && unit.ValueKind == JsonValueKind.String
            && unit.GetString() == "luminance";
        double? initialGmr2 = hasLuminance && details.TryGetProperty(DisplayMetrologyProvider.InitialGmr2PercentProperty, out var initial)
            && initial.ValueKind == JsonValueKind.Number && initial.TryGetDouble(out double percent) && double.IsFinite(percent)
            ? percent : null;
        double primaryRadius = result.Artifacts.OfType<AlgorithmMeasurementArtifact>()
            .SelectMany(artifact => artifact.Measurements).FirstOrDefault(metric => metric.Name == "ring_primary_radius")?.Value ?? 0;

        var title = Text(rings switch
        {
            null => LocalizedText.Get("测量结果不可用"),
            { Count: 0 } => LocalizedText.Get("未检出内侧鬼影环"),
            _ when rings.Any(IsEstimated) => LocalizedText.Get("内侧鬼影环测量结果"),
            _ => LocalizedText.Format($"检出 {rings.Count} 个内侧鬼影环"),
        }, 24);
        title.FontWeight = FontWeights.SemiBold;
        body.Children.Add(title);

        if (primaryRadius > 0)
        {
            var radius = Text(LocalizedText.Format($"主环半径 {primaryRadius:0.#} px"), 13, secondary: true);
            radius.Margin = new Thickness(0, 4, 0, 0);
            body.Children.Add(radius);
        }
        if (hasLuminance && details.TryGetProperty("primaryMean", out var mean) && mean.TryGetDouble(out double primaryMean))
            body.Children.Add(Text(LocalizedText.Format($"主环平均亮度 {primaryMean:G6} cd/m²"), 13, secondary: true));

        if (details.ValueKind == JsonValueKind.Object && details.TryGetProperty("primarySaturationWarning", out var warning)
            && warning.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(warning.GetString()))
            AddWarning(warning.GetString()!);
        if (!initialGmr2.HasValue && result.GetArtifact<AlgorithmGeometryArtifact>(DisplayMetrologyProvider.UnresolvedInnerRingArtifact) != null)
            AddWarning(DisplayMetrologyProvider.UnresolvedInnerRingWarning);

        void AddWarning(string message)
        {
            var notice = Text(LocalizedText.Get(message), 13);
            notice.FontWeight = FontWeights.SemiBold;
            var banner = Panel(notice);
            banner.Margin = new Thickness(0, 12, 0, 0);
            body.Children.Add(banner);
        }

        if (rings is { Count: > 0 })
        {
            int cardCount = rings.Count + (initialGmr2.HasValue ? 1 : 0);
            var cards = new UniformGrid { Columns = Math.Min(cardCount, 3), Margin = new Thickness(-5, 8, -5, 0) };
            for (int i = 0; i < rings.Count; i++)
            {
                var card = CreateRingCard(rings[i], i, primaryRadius, hasLuminance);
                card.Margin = new Thickness(5, 5, 5, 0);
                cards.Children.Add(card);
            }
            if (initialGmr2 is double initialPercent)
            {
                var content = new StackPanel();
                content.Children.Add(Text(LocalizedText.Get("二阶初测"), 14));
                content.Children.Add(RatioValue(initialPercent, "0.##", .01));
                var card = Panel(content);
                card.Margin = new Thickness(5, 8, 5, 0);
                cards.Children.Add(card);
            }
            body.Children.Add(cards);

            var basis = Text(LocalizedText.Get(hasLuminance
                ? "亮度比 = 鬼影环平均亮度 / 主环平均亮度 × 100%"
                : "相对信号比 = 鬼影环平均信号 / 主环平均信号 × 100%"), 12, secondary: true);
            basis.Margin = new Thickness(0, 8, 0, 0);
            body.Children.Add(basis);
        }

        var chart = RingGhostProfileChart.Create(result) ?? Text(LocalizedText.Get("径向曲线不可用"), 13, secondary: true);
        chart.Margin = new Thickness(0, 16, 0, 0);
        body.Children.Add(chart);

        return new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    private static Border CreateRingCard(IReadOnlyDictionary<string, JsonElement> ring, int index, double primaryRadius, bool hasLuminance)
    {
        string label = (hasLuminance ? Number(ring, "阶次") : null) switch
        {
            1 => LocalizedText.Get("一阶鬼影环 · GMR1"),
            2 => LocalizedText.Get("二阶鬼影环 · GMR2"),
            _ => LocalizedText.Format($"鬼影环 {(char)('A' + index)}"),
        };
        if (IsEstimated(ring))
            label = LocalizedText.Format($"{label}（估计）");

        var content = new StackPanel();
        content.Children.Add(Text(label, 14));
        double? ratio = Number(ring, "平均信号比_%");
        content.Children.Add(RatioValue(ratio, "0.####"));
        if (hasLuminance && Number(ring, "环区平均信号") is double luminance)
            content.Children.Add(Text(LocalizedText.Format($"鬼影环平均亮度 {luminance:G6} cd/m²"), 12, secondary: true));
        if (Number(ring, "环半径_px") is double radius && primaryRadius > 0)
            content.Children.Add(Text(LocalizedText.Format($"半径为主环的 {radius / primaryRadius:F3} 倍"), 12, secondary: true));
        if (Number(ring, "内边界_px") is double innerPx && Number(ring, "外边界_px") is double outerPx && outerPx >= innerPx)
        {
            var bandText = Text(LocalizedText.Format($"测量环带 {innerPx:0.#}–{outerPx:0.#} px"), 12, secondary: true);
            bandText.Margin = new Thickness(0, 2, 0, 0);
            content.Children.Add(bandText);
        }
        return Panel(content);
    }

    private static TextBlock RatioValue(double? ratio, string format, double smallestFixedValue = .0001)
    {
        var value = Text(ratio is double percent
            ? percent.ToString(percent > 0 && percent < smallestFixedValue ? "G4" : format, CultureInfo.CurrentCulture) + "%" : "—", 29);
        value.FontWeight = FontWeights.SemiBold;
        value.Margin = new Thickness(0, 2, 0, 2);
        return value;
    }

    private static double? Number(IReadOnlyDictionary<string, JsonElement> row, string key)
        => row.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetDouble(out double number) && double.IsFinite(number) ? number : null;

    private static bool IsEstimated(IReadOnlyDictionary<string, JsonElement> ring)
        => ring.TryGetValue("弱环估计", out var estimated) && estimated.ValueKind == JsonValueKind.True;

    private static TextBlock Text(string text, double fontSize, bool secondary = false)
    {
        var block = new TextBlock { Text = text, FontSize = fontSize, TextWrapping = TextWrapping.Wrap };
        block.SetResourceReference(TextBlock.ForegroundProperty, secondary ? "CV.Text.Secondary" : "GlobalTextBrush");
        return block;
    }

    private static Border Panel(UIElement content)
    {
        var card = new Border { Child = content, Padding = new Thickness(14, 10, 14, 10), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6) };
        card.SetResourceReference(Border.BackgroundProperty, "CV.Surface.Control");
        card.SetResourceReference(Border.BorderBrushProperty, "CV.Border.Control");
        return card;
    }
}
