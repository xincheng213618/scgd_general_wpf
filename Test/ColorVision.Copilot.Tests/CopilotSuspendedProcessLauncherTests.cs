namespace ColorVision.Copilot.Tests;

public sealed class CopilotSuspendedProcessLauncherTests
{
    [Fact]
    public void BuildCommandLineEscapesWindowsArguments()
    {
        Assert.True(CopilotSuspendedProcessLauncher.TryBuildCommandLine(
            @"C:\Program Files\tool.exe",
            ["", "plain", "two words", "quote\"inside", "space trailing\\"],
            out var commandLine));

        Assert.Equal(
            """
            "C:\Program Files\tool.exe" "" plain "two words" "quote\"inside" "space trailing\\"
            """,
            commandLine);
    }

    [Fact]
    public void BuildCommandLineRejectsEmbeddedNullCharacters()
    {
        Assert.Throws<ArgumentException>(() =>
            CopilotSuspendedProcessLauncher.TryBuildCommandLine(
                @"C:\Windows\System32\cmd.exe",
                ["safe", "unsafe\0suffix"], out _));
    }
}
