using ColorVision.Engine.Media;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;

namespace ColorVision.UI.Tests;

public sealed class CvcieOverlayPointRowsTests
{
    [Theory]
    [InlineData("en-US", 1.234)]
    [InlineData("de-DE", 1234)]
    public void ReadsLegacyRowsWithoutDependingOnTheUnusedFields(string culture, double x)
    {
        CultureInfo before = CultureInfo.CurrentCulture;
        string path = Path.GetTempFileName();
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            File.WriteAllText(path, "3,2,extra\r\nX,Y,P,Q\r1.234,7,ignored,ignored,3,4\n\ninvalid", Encoding.Unicode);
            var rows = CalibratedImageCapability.ReadOverlayPointRows(path);
            Assert.Equal(3, rows.Count);
            Assert.Equal(new[] { new Point(x, 7), new Point(3, 4) }, rows[0]);
            Assert.Empty(rows[1]);
            Assert.Empty(rows[2]);
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("1")]
    [InlineData("1,2\nheader\n7")]
    public void RejectsAValidCoordinateOrDimensionWithItsSecondFieldMissing(string contents)
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, contents);
            Assert.Throws<IndexOutOfRangeException>(() => CalibratedImageCapability.ReadOverlayPointRows(path));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
