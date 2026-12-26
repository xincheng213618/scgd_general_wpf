using ColorVision.Core;
using ColorVision.ImageEditor;
using System.Runtime.InteropServices;
using ManualFindLuminousArea = ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.FindLuminousArea.FindLuminousArea;

namespace ColorVision.UI.Tests;

public sealed class FindLuminousAreaManualResultTests
{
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
}
