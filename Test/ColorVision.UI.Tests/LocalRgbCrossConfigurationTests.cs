using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.EditorTools.Algorithms;
using ColorVision.Themes;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace ColorVision.UI.Tests;

public sealed class LocalRgbCrossConfigurationTests
{
    [Fact]
    public void EmbeddedFormAndJsonShareTheValidatedDraftWithoutStartingAMeasurement() => WpfTestHost.Invoke(() =>
    {
        var theme = ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase)
            .Select(uri => new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) }).ToArray();
        var host = new Window { ShowActivated = false, ShowInTaskbar = false, Opacity = 0, Width = 320, Height = 540 };
        try
        {
            foreach (var resource in theme) Application.Current.Resources.MergedDictionaries.Add(resource);
            var parameters = new RgbCrossRegistrationParameters { TargetThreshold = 0.65 };
            var editor = new RgbCrossConfigurationEditor(parameters);
            host.Content = editor;
            host.Show();
            editor.JudgmentSection.IsExpanded = true;
            host.UpdateLayout();
            var limit = Assert.Single(editor.JudgmentForm.Children.OfType<Grid>().SelectMany(row => row.Children.OfType<TextBox>()));
            limit.SetCurrentValue(TextBox.TextProperty, "2.5");
            Assert.Equal(2.5, parameters.MaximumEdgeSeparationPixels);
            editor.JsonMode.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.True(editor.JsonText.IsVisible);
            Assert.Equal(2.5, JsonNode.Parse(editor.JsonText.Text)!["MaximumEdgeSeparationPixels"]!.GetValue<double>());
            editor.JsonText.Text = "{\"Rows\":1, \"TargetThreshold\":0.95}";
            Assert.False(editor.TryApply());
            Assert.Equal(3, parameters.Rows);
            Assert.Equal(0.65, parameters.TargetThreshold);
            Assert.Equal(2.5, parameters.MaximumEdgeSeparationPixels);
            editor.JsonText.Text = "{broken";
            editor.JsonMode.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.True(editor.JsonText.IsVisible);
            Assert.True(editor.Status.IsVisible);
            Assert.False(editor.TryApply());
            editor.JsonText.Text = "{\"Rows\":1,\"Columns\":1,\"MinimumArmCoverage\":0}";
            editor.JsonMode.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.True(editor.AdvancedSection.IsExpanded);
            Assert.False(editor.TryApply());
            var coverage = editor.AdvancedForm.Children.OfType<Grid>().SelectMany(row => row.Children.OfType<TextBox>())
                .Single(box => box.GetBindingExpression(TextBox.TextProperty)?.ParentBinding.Path.Path == nameof(parameters.MinimumArmCoverage));
            coverage.SetCurrentValue(TextBox.TextProperty, "0.7");
            editor.CheckButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.True(editor.TryApply());
            Assert.Equal((1, 1, 0.7), (parameters.Rows, parameters.Columns, parameters.MinimumArmCoverage));
            Assert.Null(parameters.MaximumEdgeSeparationPixels);

            const string source = "{ \"rows\": 2, \"Columns\": 2 }";
            var flow = new RgbCrossConfigurationEditor(source, includeJudgment: false);
            Assert.Equal(Visibility.Collapsed, flow.JudgmentSection.Visibility);
            Assert.True(flow.TryApply());
            Assert.Equal(source, flow.ConfigurationJson);
            flow.JsonMode.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            flow.JsonText.Text = "{\"MaximumEdgeSeparationPixels\":1}";
            Assert.False(flow.TryApply());
        }
        finally
        {
            host.Close();
            foreach (var resource in theme) Application.Current.Resources.MergedDictionaries.Remove(resource);
        }
    });

    [Theory]
    [InlineData("{broken")]
    [InlineData("[]")]
    [InlineData("{\"Channel\":2}")]
    [InlineData("{\"MaximumEdgeSeparationPixels\":6}")]
    [InlineData("{\"TargetThreshold\":0.5,\"targetThreshold\":0.6}")]
    [InlineData("{\"TargetThreshold\":\"0.5\"}")]
    public void BrokenOrUnrelatedJsonIsNotSilentlyAccepted(string json)
        => Assert.False(RgbCrossConfigurationDraft.TryCreate(json, out _, out _));
    [Fact]
    public void EditingPreservesOtherSettingsAndInvalidTextCanBeCorrected()
    {
        const string json = "{ \"targetThreshold\":0.65,\"DecodeExponent\":2.2 }";
        Assert.True(RgbCrossConfigurationDraft.TryCreate(json, out var draft, out _));
        Assert.True(draft!.TryGetJson(out var untouched, out _)); Assert.Equal(json, untouched);
        draft.MinimumArmCoverage = "wrong";
        Assert.False(draft.TryGetJson(out _, out _)); Assert.Equal("MinimumArmCoverage", draft.ErrorProperty);
        draft.MinimumArmCoverage = "0.8";
        Assert.True(draft.TryGetJson(out var changed, out _));
        Assert.True(RgbCrossConfigurationDraft.TryCreate(changed, out var restored, out _));
        Assert.True(restored!.TryGetParameters(out var parameters, out _));
        Assert.Equal(0.65, parameters.TargetThreshold); Assert.Equal(2.2, parameters.DecodeExponent);
        Assert.Equal(0.8, parameters.MinimumArmCoverage); Assert.Null(parameters.MaximumEdgeSeparationPixels);
    }
    [Theory]
    [InlineData("0.09")]
    [InlineData("0.91")]
    [InlineData("NaN")]
    public void OutOfRangeValueCannotExecute(string value)
    {
        Assert.True(RgbCrossConfigurationDraft.TryCreate("{}", out var draft, out _));
        draft!.TargetThreshold = value;
        Assert.False(draft.TryGetParameters(out _, out _));
    }
    [Fact]
    public void GridConfigurationRoundTripsAndRejectsFractionalDimensions()
    {
        Assert.True(RgbCrossConfigurationDraft.TryCreate("{\"Rows\":1,\"Columns\":1}", out var draft, out _));
        Assert.True(draft!.TryGetParameters(out var parameters, out _));
        Assert.Equal(1, parameters.Rows); Assert.Equal(1, parameters.Columns);
        draft.Columns = "2";
        Assert.True(draft.TryGetJson(out var json, out _));
        Assert.True(RgbCrossConfigurationDraft.TryCreate(json, out var restored, out _));
        Assert.Equal("2", restored!.Columns);
        draft.Rows = "1.5"; Assert.False(draft.TryGetParameters(out _, out _));
        draft.Rows = "0"; Assert.False(draft.TryGetParameters(out _, out _));
        draft.Rows = "17"; Assert.False(draft.TryGetParameters(out _, out _));
    }

    [Fact]
    public void OneOffJudgmentRoundTripsAndCanBeClearedWithoutChangingMeasurement()
    {
        const string json = "{\"TargetThreshold\":0.65,\"MaximumEdgeSeparationPixels\":null}";
        Assert.True(RgbCrossConfigurationDraft.TryCreate(json, out var draft, out _, includeJudgment: true));
        draft!.MaximumEdgeSeparationPixels = "4.25";
        Assert.True(draft.TryGetJson(out string changed, out _));
        Assert.False(RgbCrossConfigurationDraft.TryCreate(changed, out _, out _));
        Assert.True(RgbCrossConfigurationDraft.TryCreate(changed, out var restored, out _, includeJudgment: true));
        Assert.True(restored!.TryGetParameters(out var p, out _));
        Assert.Equal(4.25, p.MaximumEdgeSeparationPixels); Assert.Equal(0.65, p.TargetThreshold);
        foreach (string value in new[] { "-1", "1001", "NaN", "invalid" })
        {
            restored.MaximumEdgeSeparationPixels = value;
            Assert.False(restored.TryGetJson(out _, out _));
            Assert.Equal("MaximumEdgeSeparationPixels", restored.ErrorProperty);
        }
        restored.MaximumEdgeSeparationPixels = " ";
        Assert.True(restored.TryGetParameters(out p, out _));
        Assert.Null(p.MaximumEdgeSeparationPixels); Assert.Equal(0.65, p.TargetThreshold);
        Assert.True(restored.TryGetJson(out changed, out _));
        Assert.Null(JsonNode.Parse(changed)!["MaximumEdgeSeparationPixels"]);
    }
}
