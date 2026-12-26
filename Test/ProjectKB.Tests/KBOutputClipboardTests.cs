using Xunit;

namespace ProjectKB.Tests;

public class KBOutputClipboardTests
{
    [Fact]
    public void FormatOutputTextForClipboardConvertsDetailRowsToTabSeparatedColumns()
    {
        string source = string.Join(Environment.NewLine,
        [
            "按键 (PT)            亮度 (Lv)     局部对比度 (LC)",
            "[Point_103]          19.30               9.53%  Fail",
            "[Point 104]          16.61             -13.09%"
        ]);

        string result = ProjectKBWindow.FormatOutputTextForClipboard(source);

        string expected = string.Join(Environment.NewLine,
        [
            "按键 (PT)\t亮度 (Lv)\t局部对比度 (LC)\t结果 (Result)",
            "[Point_103]\t19.30\t9.53%\tFail",
            "[Point 104]\t16.61\t-13.09%\t"
        ]);
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("[[Fn]]")]
    public void FormatOutputTextForClipboardKeepsClosingBracketsInKeyNames(string displayedKey)
    {
        string source = string.Join(Environment.NewLine,
        [
            "按键 (PT)            亮度 (Lv)     局部对比度 (LC)",
            $"{displayedKey,-20} 19.30               9.53%  Fail",
            "[Other key]          16.61             -13.09%",
        ]);

        Assert.Equal(string.Join(Environment.NewLine,
        [
            "按键 (PT)\t亮度 (Lv)\t局部对比度 (LC)\t结果 (Result)",
            $"{displayedKey}\t19.30\t9.53%\tFail",
            "[Other key]\t16.61\t-13.09%\t",
        ]), ProjectKBWindow.FormatOutputTextForClipboard(source));
    }
}
