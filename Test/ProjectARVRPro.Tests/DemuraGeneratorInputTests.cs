using ProjectARVRPro.Process.Demura;
using System.IO;
using System.Reflection;
using System.Text;

namespace ProjectARVRPro.Tests;

public sealed class DemuraGeneratorInputTests
{
    private static readonly Func<string, string, int, int, int, int, int, float[]> BuildInput =
        typeof(DemuraProcess).GetNestedType("DemuraBinGenerator", BindingFlags.NonPublic)!
            .GetMethod("BuildDynamicData", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<string, string, int, int, int, int, int, float[]>>();

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(7)]
    public void ReadsEachPlaneAndKeepsItsRightAndBottomPadding(int mode)
    {
        using var files = new InputFiles();
        File.WriteAllText(files.Gray128, "noise, 1.5;\u00A02\t -3\r\n4,5,6,7", new UTF8Encoding(true));
        File.WriteAllText(files.Gray255, "label\r\n1e1,11;12 \t 0, -0, 15;999", Encoding.Unicode);

        float[] data = BuildInput(files.Gray128, files.Gray255, 3, 2, 4, 3, mode);

        const float average128 = 3.25f;
        const float average255 = 50f / 6;
        float[] expected128 = mode switch
        {
            1 or 2 => [1.5f, 2, 1, 1, 4, 5, 6, 6, 4, 5, 6, 6],
            3 => [1.5f, 2, 1, average128, 4, 5, 6, average128, average128, average128, average128, average128],
            _ => [1.5f, 2, 1, 0, 4, 5, 6, 0, 0, 0, 0, 0],
        };
        float[] expected255 = mode switch
        {
            1 or 2 => [10, 11, 12, 12, 1, 1, 15, 15, 1, 1, 15, 15],
            3 => [10, 11, 12, average255, 1, 1, 15, average255, average255, average255, average255, average255],
            _ => [10, 11, 12, 0, 1, 1, 15, 0, 0, 0, 0, 0],
        };
        Assert.Equal(expected128.Concat(expected255), data);
    }

    [Fact]
    public void ReportsTheFirstShortPlaneAndItsActualNumericCount()
    {
        using var files = new InputFiles();
        File.WriteAllText(files.Gray128, "header ; 1 ; malformed, 2");

        var error = Assert.Throws<InvalidOperationException>(() => BuildInput(files.Gray128, files.Gray255, 2, 2, 2, 2, 0));

        Assert.Equal("G128.csv数据不足，需要4个数值，实际解析2个。", error.Message);
    }

    private sealed class InputFiles : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("cv-demura-generator-input-");
        internal string Gray128 => Path.Combine(directory.FullName, "G128.csv");
        internal string Gray255 => Path.Combine(directory.FullName, "G255.csv");

        public void Dispose()
        {
            File.Delete(Gray128);
            File.Delete(Gray255);
            directory.Delete();
        }
    }
}
