#pragma warning disable CA1707
using ColorVision.Solution.Terminal;

namespace ColorVision.UI.Tests;

public class TerminalScreenBufferTests
{
    [Fact]
    public void Resize_ReflowsTheActivePrimaryScreenAndKeepsAbsoluteCursorUpdatesOnThePrompt()
    {
        var buffer = new TerminalScreenBuffer(40, 6);
        buffer.Write("first\r\nabcdefghijklmnopqrstuvwxyz0123456789\r\nCURSOR>");

        buffer.Resize(18, 6);
        Assert.Equal("first\r\nabcdefghijklmnopqr\r\nstuvwxyz0123456789\r\nCURSOR>", RenderText(buffer));
        Assert.Equal(3, buffer.RenderLines().cursorLine);

        // The next input from ConPTY uses the new physical position of the prompt.
        buffer.Write("\x1b[4;8Hsize\r\nSIZE18x6\r\nCURSOR>");
        buffer.Resize(40, 6);
        Assert.Equal("first\r\nabcdefghijklmnopqrstuvwxyz0123456789\r\nCURSOR>size\r\nSIZE18x6\r\nCURSOR>", RenderText(buffer));
        var (_, cursorRow, cursorColumn) = buffer.RenderLines();
        Assert.Equal((4, 7), (cursorRow, cursorColumn));
    }

    [Fact]
    public void Resize_MovesAnInsertionPointPastTheNewMarginAndRejoinsSubsequentInputOnGrowth()
    {
        var buffer = new TerminalScreenBuffer(40, 6);
        buffer.Write("CURSOR>123456789ab");

        buffer.Resize(18, 6);
        var (_, cursorRow, cursorColumn) = buffer.RenderLines();
        Assert.Equal((1, 0), (cursorRow, cursorColumn));
        buffer.Write("\x1b[2;1Hsize\r\nSIZE18x6\r\nCURSOR>");

        buffer.Resize(40, 6);
        Assert.Equal("CURSOR>123456789absize\r\nSIZE18x6\r\nCURSOR>", RenderText(buffer));
        Assert.Equal(2, buffer.RenderLines().cursorLine);
    }

    [Fact]
    public void Resize_RespectsScrollbackLimitWhenAWidthChangeProducesManyRows()
    {
        var buffer = new TerminalScreenBuffer(128, 30);
        buffer.Write(new string('x', 128 * 30));

        buffer.Resize(1, 2);
        var (lines, cursorLine, cursorCol) = buffer.RenderLines();

        Assert.Equal(3002, lines.Count);
        Assert.Equal(838, buffer.ScrollbackDiscarded);
        Assert.Equal(3001, cursorLine);
        Assert.Equal(0, cursorCol);
        Assert.All(lines, line => Assert.Equal("x", line.Text));
    }

    [Fact]
    public void Write_RetainsParserStateAcrossEveryChunkBoundary()
    {
        const string output = "start\x1b]0;hidden\x1b\\\x1bPqhidden\x1b\\\x1b[38;5;255;48:2::10:20:30m色\x1b[0m\x1b[?25l!";

        for (int split = 0; split <= output.Length; split++)
        {
            var buffer = new TerminalScreenBuffer(10, 2);
            buffer.Write(output[..split]);
            buffer.Write(output[split..]);
            var (lines, _, _) = buffer.RenderLines();

            Assert.Equal("start色!", lines[0].Text);
            Assert.Equal(256, lines[0].Cells[5].Fg);
            Assert.Equal(0x10A141E, lines[0].Cells[5].Bg);
            Assert.False(buffer.CursorVisible);
        }
    }

    [Fact]
    public void Write_PreservesThePrimaryScreenWhileAnApplicationUsesTheAlternateScreen()
    {
        var buffer = new TerminalScreenBuffer(12, 2);
        buffer.Write("history\r\nabove\r\nmain\x1b[?1049h\x1b[?1;2004;9001h");
        buffer.Write("one\r\ntwo\r\nthree\x1b[3J");

        Assert.True(buffer.IsAlternateScreen);
        Assert.True(buffer.ApplicationCursorKeys);
        Assert.True(buffer.BracketedPaste);
        Assert.True(buffer.Win32InputMode);
        Assert.Equal("two\r\nthree", RenderText(buffer));

        buffer.Write("\x1b[?1049l!");
        Assert.False(buffer.IsAlternateScreen);
        Assert.Equal("history\r\nabove\r\nmain!", RenderText(buffer));

        buffer.Write("\x1b" + "c");
        Assert.False(buffer.ApplicationCursorKeys);
        Assert.False(buffer.BracketedPaste);
        Assert.False(buffer.Win32InputMode);
        Assert.Equal("", RenderText(buffer));
    }

    [Fact]
    public void Write_AnswersDeviceQueriesWithoutAddingVisibleText()
    {
        var buffer = new TerminalScreenBuffer(12, 3);
        var responses = new List<string>();
        buffer.ResponseReady += responses.Add;

        buffer.Write("one\r\ntwo\x1b[c\x1b[5n\x1b[6n");

        Assert.Equal(new[] { "\x1b[?1;2c", "\x1b[0n", "\x1b[2;4R" }, responses);
        Assert.Equal("one\r\ntwo", RenderText(buffer));
    }

    [Fact]
    public void RenderLines_ReusesUnchangedSnapshotsAndKeepsSnapshotsStableThroughEviction()
    {
        var buffer = new TerminalScreenBuffer(12, 2);
        buffer.Write("first\r\nsecond");
        var (original, _, _) = buffer.RenderLines();

        buffer.Write("!");
        var (updated, _, _) = buffer.RenderLines();
        Assert.Same(original[0], updated[0]);

        buffer.Write(string.Concat(Enumerable.Repeat("\r\nline", 3600)));
        var (fullHistory, _, _) = buffer.RenderLines();
        Assert.Equal(3002, fullHistory.Count);
        Assert.Equal(600, buffer.ScrollbackDiscarded);

        buffer.Write("\x1b[3J");
        Assert.Equal("line\r\nline", RenderText(buffer));
        Assert.Equal("first", original[0].Text);
        Assert.Equal("second", original[1].Text);
        Assert.Equal("line", fullHistory[0].Text);
    }

    [Fact]
    public void ClearDisplayedOutput_PreservesTheWrappedPromptAndPendingTerminalData()
    {
        var buffer = new TerminalScreenBuffer(5, 3);
        buffer.Write("old\r\nout\r\nprompt\x1b[?2004h\x1b[31");

        buffer.ClearDisplayedOutput();
        buffer.Write("m!");
        var (lines, cursorRow, cursorColumn) = buffer.RenderLines();

        Assert.Equal(3, lines.Count);
        Assert.Equal("", lines[0].Text);
        Assert.Equal("promp", lines[1].Text);
        Assert.True(lines[1].IsWrapped);
        Assert.Equal("t!", lines[2].Text);
        Assert.Equal(2, lines[2].Cells[1].Fg);
        Assert.Equal(2, cursorRow);
        Assert.Equal(2, cursorColumn);
        Assert.True(buffer.BracketedPaste);
    }

    private static string RenderText(TerminalScreenBuffer buffer)
        => string.Join("\r\n", buffer.RenderLines().lines.Select(line => line.Text));
}
