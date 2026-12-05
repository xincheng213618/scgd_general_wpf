using ColorVision.Core;
using ColorVision.ImageEditor;
using ColorVision.UI;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using ManualFindLuminousArea = ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.FindLuminousArea.FindLuminousArea;

namespace ColorVision.UI.Tests;

public sealed class FindLuminousAreaManualResultTests
{
    [Fact]
    public void CurvedOptionAppearsInManualLocatorAndStaysOutOfFourCornerEditors()
    {
        WpfTestHost.Invoke(() =>
        {
            ResourceDictionary resources = Application.Current.Resources;
            const string styleKey = "ComboBox.Small";
            bool addedStyle = !resources.Contains(styleKey);
            if (addedStyle) resources.Add(styleKey, new Style(typeof(ComboBox)));
            try
            {
                FindLuminousAreaOptions manualOptions = new();
                Assert.Equal(LuminousAreaDetectionMode.RobustV2, manualOptions.Algorithm);
                ComboBox manualEditor = CreateModeEditor(manualOptions);
                Assert.Contains(LuminousAreaDetectionMode.CurvedBoundary, ReadModes(manualEditor));
                manualEditor.SetCurrentValue(ComboBox.SelectedValueProperty, LuminousAreaDetectionMode.CurvedBoundary);
                Assert.Equal(LuminousAreaDetectionMode.CurvedBoundary, manualOptions.Algorithm);
                Assert.DoesNotContain(LuminousAreaDetectionMode.CurvedBoundary, ReadModes(CreateModeEditor(new FindLuminousAreaCorner())));
            }
            finally
            {
                if (addedStyle) resources.Remove(styleKey);
            }
        });

        static ComboBox CreateModeEditor(FindLuminousAreaCorner options)
        {
            var property = options.GetType().GetProperty(nameof(options.Algorithm))!;
            return Assert.Single(PropertyEditorHelper.GenProperties(property, options).Children.OfType<ComboBox>());
        }

        static IEnumerable<LuminousAreaDetectionMode> ReadModes(ComboBox editor) =>
            editor.Items.Cast<KeyValuePair<object?, string>>().Select(item => (LuminousAreaDetectionMode)item.Key!);
    }

    [Fact]
    public void CurvedResultReportsMeasuredContourAndEnclosingQuadrilateral()
    {
        const int width = 300;
        const int height = 260;
        byte[] pixels = new byte[width * height];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                if ((x - 150) * (x - 150) + (y - 130) * (y - 130) <= 80 * 80)
                    pixels[y * width + x] = 230;
            }
        }

        IntPtr buffer = Marshal.AllocHGlobal(pixels.Length);
        try
        {
            Marshal.Copy(pixels, 0, buffer, pixels.Length);
            HImage image = new() { cols = width, rows = height, channels = 1, depth = 8, stride = width, pData = buffer };
            RoiRect roi = new(30, 20, 240, 220);
            var options = new FindLuminousAreaOptions { Algorithm = LuminousAreaDetectionMode.CurvedBoundary };
            LuminousAreaDetectionResult result = LuminousAreaDetector.Detect(image, roi, options);

            Assert.True(result.HasValidContour, result.Diagnostic);
            Assert.Empty(result.Corners);
            string message = ManualFindLuminousArea.BuildResultMessage(result, roi, width, height);
            Assert.Contains("搜索区域：X=30, Y=20, W=240, H=220", message);
            Assert.Contains($"轮廓点数：{result.Contour.Count}", message);
            Assert.Contains("最弱弧边缘对比度（参考）", message);
            Assert.Contains("外接四边形（橙色虚线，原图像素）", message);
            Assert.Contains("左上 LT", message);
            Assert.Contains("左下 LB", message);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [Fact]
    public void ResultMessageIncludesDetailedManualDiagnostics()
    {
        LuminousAreaDetectionResult result = new(
            true,
            "RobustV2",
            [
                new LuminousAreaPoint(3745, 2695),
                new LuminousAreaPoint(6017, 2723),
                new LuminousAreaPoint(6027, 3917),
                new LuminousAreaPoint(3707, 3881)
            ],
            0.983,
            [new LuminousAreaSideQuality("Top", 0.95, new Dictionary<string, double> { ["Coverage"] = 0.97 })],
            string.Empty,
            ["DarkCorner"]);

        string message = ManualFindLuminousArea.BuildResultMessage(result, new RoiRect(), 9568, 6380);

        Assert.Contains("算法：RobustV2", message);
        Assert.Contains("图像尺寸：9568 × 6380 px", message);
        Assert.Contains("搜索区域：全图", message);
        Assert.Contains("中心：(4874.000, 3304.000) px", message);
        Assert.Contains("可信度：0.983", message);
        Assert.Contains("左上 LT：(3745.000, 2695.000)", message);
        Assert.Contains("右下 RB：(6027.000, 3917.000)", message);
        Assert.Contains("Top：score=0.950, Coverage=0.970", message);
        Assert.Contains("警告：", message);
    }
}
