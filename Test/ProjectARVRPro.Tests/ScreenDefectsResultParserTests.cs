using Newtonsoft.Json;
using ProjectARVRPro.Process.ScreenDefects;
using System.IO;
using System.Text;

namespace ProjectARVRPro.Tests;

public sealed class ScreenDefectsResultParserTests
{
    [Theory]
    [InlineData(65001)]
    [InlineData(1200)]
    [InlineData(1201)]
    [InlineData(12000)]
    public void FilePayloadMatchesInlineReadingAndValidatesItsTail(int codePage)
    {
        const string json = """
            {"DefectCount":"1","GradeLevel":"等级 β","TimeStamp":"2026-11-29T13:00:00+08:00",
            "Defects":[{"id":5,"type":"point","x":21.3,"y":4.8,"width":5.1,"height":7.0,"area":35.7}]}
            """;
        string path = Path.Combine(Path.GetTempPath(), $"ScreenDefect-{Guid.NewGuid():N}.json");
        Encoding encoding = Encoding.GetEncoding(codePage);
        string pointer = JsonConvert.SerializeObject(new { ResultFileName = path });
        try
        {
            File.WriteAllText(path, json, encoding);
            var fromFile = ScreenDefectsResultParser.Parse(pointer, out string? resolvedPath);
            var fromInline = ScreenDefectsResultParser.Parse(json, out string? inlinePath);

            Assert.NotNull(fromFile);
            Assert.Equal(path, resolvedPath);
            Assert.Null(inlinePath);
            Assert.Equal(JsonConvert.SerializeObject(fromInline), JsonConvert.SerializeObject(fromFile));
            Assert.Equal("2026-11-29T13:00:00+08:00", fromFile.TimeStamp);
            Assert.Equal(5, Assert.Single(fromFile.Defects).Id);

            File.WriteAllText(path, json + " {}", encoding);
            Assert.ThrowsAny<JsonException>(() => ScreenDefectsResultParser.Parse(pointer, out _));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void MissingResultFileRetainsItsPath()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ScreenDefect-{Guid.NewGuid():N}.json");
        string pointer = JsonConvert.SerializeObject(new { ResultFileName = path });

        Assert.Null(ScreenDefectsResultParser.Parse(pointer, out string? resolvedPath));
        Assert.Equal(path, resolvedPath);
    }
}
