using ColorVision.Engine.Templates.Jsons;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace ColorVision.UI.Tests;

public sealed class JsonTemplateEditorTests
{
    [Fact]
    public void WholeNumberRatiosAcceptDecimalsWhilePixelCountsRemainIntegers() => WpfTestHost.Invoke(() =>
    {
        var template = new TemplateJsonParam();
        template.TemplateJsonModel.Code = "OLED.AOI.FPForRePicGradingV2";
        template.JsonValue = """
            {
              "brightPixelLvRatioThreshold": 2,
              "brightPixelLvRatioThreshold_center": 2,
              "brightPixelLvRatioThreshold_edge": 2,
              "connectedBadPixelNumThreshold": 10
            }
            """;
        var editor = new EditTemplateJson();
        editor.SetParam(template);
        var fields = TextBoxes(editor).Where(box => box.Tag is string).ToDictionary(box => (string)box.Tag);
        string[] ratios = ["brightPixelLvRatioThreshold", "brightPixelLvRatioThreshold_center", "brightPixelLvRatioThreshold_edge"];
        foreach (string ratio in ratios)
            fields[ratio].Text = "2.2";

        Assert.True(editor.TryCommitPendingEdits());
        using var json = JsonDocument.Parse(template.JsonValue);
        Assert.All(ratios, ratio => Assert.Equal(2.2, json.RootElement.GetProperty(ratio).GetDouble()));

        fields["brightPixelLvRatioThreshold"].Text = "-0.1";
        Assert.False(editor.TryCommitPendingEdits());
        fields["brightPixelLvRatioThreshold"].Text = "2.2";
        Assert.True(editor.TryCommitPendingEdits());
        fields["connectedBadPixelNumThreshold"].Text = "10.5";
        Assert.False(editor.TryCommitPendingEdits());
        using var unchanged = JsonDocument.Parse(template.JsonValue);
        Assert.Equal(10, unchanged.RootElement.GetProperty("connectedBadPixelNumThreshold").GetInt32());
    });

    private static IEnumerable<TextBox> TextBoxes(DependencyObject parent)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
        {
            if (child is TextBox box) yield return box;
            else foreach (var nested in TextBoxes(child)) yield return nested;
        }
    }
}
