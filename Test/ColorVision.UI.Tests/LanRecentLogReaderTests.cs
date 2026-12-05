using ColorVision.UI.Desktop.LanRemote;
using System.IO;
using System.Text;

namespace ColorVision.UI.Tests;

public sealed class LanRecentLogReaderTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Utf8TailPreservesLineOrderAndOriginalLineBreakRules(bool bom)
    {
        Encoding encoding = new UTF8Encoding(bom);
        string text = new string('界', 12_000) + "\r\nolder\r\n\t \r\n新日志\r内部\n\r\nlast\r";
        using var stream = new MemoryStream([.. encoding.GetPreamble(), .. encoding.GetBytes(text)]);

        Assert.Equal(["older", "新日志\r内部", "last\r"], LanRecentLogReader.Read(stream, 3));
    }

    [Fact]
    public void TooFewNonblankLinesInTheUtf8TailStillReturnsEarlierLines()
    {
        string text = "first\r\nsecond\n" + new string('\u3000', 12_000) + "\r\nlast";
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(text));

        Assert.Equal(["first", "second", "last"], LanRecentLogReader.Read(stream, 4));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Utf16AndUtf32LogsKeepBomDecoding(bool bigEndian, bool utf32)
    {
        Encoding encoding = utf32 ? new UTF32Encoding(bigEndian, true) : new UnicodeEncoding(bigEndian, true);
        string text = "first\n" + new string('\u010a', 18_000) + "\r\n\r\n日志\n";
        using var stream = new MemoryStream([.. encoding.GetPreamble(), .. encoding.GetBytes(text)]);

        Assert.Equal(["first", new string('\u010a', 18_000), "日志"], LanRecentLogReader.Read(stream, 3));
    }
}
