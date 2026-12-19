#pragma warning disable CA1707
using ColorVision.UI.LogImp;
using ColorVision.UI.LogImp.Models;
using System.IO;
using System.Text;

namespace ColorVision.UI.Tests;

public class LogHistoryReaderTests
{
    private static readonly string[] ContinuationLogLines =
    {
        "2026-06-03 08:59:59,000 [1] INFO  Test  old entry",
        "old continuation",
        "2026-06-03 09:00:00,000 [1] INFO  Test  new entry",
        "new continuation"
    };

    [Fact]
    public void ReadEntries_KeepsContinuationLinesAndParsedLevel()
    {
        var logText = string.Join(Environment.NewLine, ContinuationLogLines);

        var result = LogHistoryReader.ReadEntries(
            new StringReader(logText),
            LogLoadState.SinceStartup,
            reverse: false,
            maxChars: -1,
            today: new DateTime(2026, 6, 3),
            startupTime: new DateTime(2026, 6, 3, 9, 0, 0));

        var entry = Assert.Single(result);
        Assert.Equal(LogEntryLevel.Info, entry.Level);
        Assert.Contains("new continuation", entry.Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BufferedFileHistoryMatchesLineReaderAcrossSplitDelimitersAndLongLines(bool utf16)
    {
        const int chunkChars = 16 * 1024;
        const string first = "2026-06-03 09:00:00,000 [1] INFO  Test  first ";
        string log = first + new string('采', chunkChars - first.Length - 1) + "\r\n"
            + "first continuation\r\n\r"
            + "2026-06-03 08:30:00,000 [1] INFO  Test  earlier " + new string('旧', 6 * chunkChars) + "\r\n"
            + "ignored continuation\n"
            + "2026-06-03 09:01:00,000 [1] WARN  Test  second\n"
            + new string('λ', 2 * chunkChars + 31);
        DateTime today = new(2026, 6, 3);
        DateTime startup = today.AddHours(9);
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, log, utf16 ? Encoding.Unicode : new UTF8Encoding(true));
            using var structuredFile = File.OpenText(path);
            using var displayFile = File.OpenText(path);
            var expectedEntries = LogHistoryReader.ReadEntries(new StringReader(log), LogLoadState.SinceStartup, true, -1, today, startup);
            var actualEntries = LogHistoryReader.ReadEntries(structuredFile, LogLoadState.SinceStartup, true, -1, today, startup);
            Assert.Equal(expectedEntries.Select(entry => (entry.Text, entry.Level)), actualEntries.Select(entry => (entry.Text, entry.Level)));

            string expectedText = LogHistoryReader.ReadDisplayText(new StringReader(log), LogLoadState.SinceStartup, false, 12_000, today, startup);
            string actualText = LogHistoryReader.ReadDisplayText(displayFile, LogLoadState.SinceStartup, false, 12_000, today, startup);
            Assert.Equal(expectedText, actualText);
        }
        finally { File.Delete(path); }
    }
}
