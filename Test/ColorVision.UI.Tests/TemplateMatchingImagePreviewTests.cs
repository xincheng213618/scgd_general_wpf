using ColorVision.Core;
using System.Runtime.InteropServices;
using System.Windows.Media;

namespace ColorVision.UI.Tests;

public sealed class TemplateMatchingImagePreviewTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FloatPreviewIsFrozenAndUsesOnlyFiniteSamplesForItsRange(bool constant)
    {
        StaTest.Run(() =>
        {
            float[] values = constant
                ? [4, 4, 4, 4, 4, float.NaN, float.NegativeInfinity, float.PositiveInfinity]
                : [-2, -1, 0, 1, 2, float.NaN, float.NegativeInfinity, float.PositiveInfinity];
            var image = new TemplateMatchingImage
            {
                Width = 4,
                Height = 2,
                Channels = 1,
                Depth = 32,
                Pixels = MemoryMarshal.AsBytes(values.AsSpan()).ToArray(),
            };

            var preview = image.CreatePreview();

            Assert.True(preview.IsFrozen);
            Assert.Equal(PixelFormats.Gray8, preview.Format);
            Assert.Equal(MemoryMarshal.AsBytes(values.AsSpan()).ToArray(), image.Pixels);
            Array.Clear(image.Pixels);
            var pixels = new byte[8];
            preview.CopyPixels(pixels, stride: 4, offset: 0);
            Assert.Equal(constant ? new byte[8] : new byte[] { 0, 63, 127, 191, 255, 0, 0, 0 }, pixels);
        });
    }
}
