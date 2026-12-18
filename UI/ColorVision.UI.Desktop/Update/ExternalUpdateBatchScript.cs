using System.IO;
using System.Text;

namespace ColorVision.Update
{
    public static class ExternalUpdateBatchScript
    {
        // The first lines must stay ASCII. cmd reads each subsequent command using the selected code page.
        public static StringBuilder Create() => new StringBuilder()
            .AppendLine("@echo off")
            .AppendLine("chcp 65001 >nul || exit /b 1")
            .AppendLine("setlocal DisableDelayedExpansion")
            .AppendLine("set \"ERRORLEVEL=\"");

        public static void Write(string path, string script) => File.WriteAllText(path, script.ReplaceLineEndings("\r\n"), new UTF8Encoding(false, true));

        public static void AppendSessionVariables(StringBuilder builder, int originalProcessId, ExitUpdateHandoffState handoffState)
        {
            builder.AppendLine($"set \"ORIGINAL_PID={originalProcessId}\"");
            builder.AppendLine($"set \"UPDATE_MARKER={EscapeQuotedValue(handoffState.MarkerPath)}\"");
            builder.AppendLine($"set \"UPDATE_MUTEX={ExitUpdateHandoff.GetMarkerMutexName(handoffState.MarkerPath)}\"");
            builder.AppendLine($"set \"REOPEN_REQUEST={EscapeQuotedValue(handoffState.ReopenRequestPath)}\"");
            builder.AppendLine($"set \"UPDATE_TOKEN={handoffState.LaunchToken}\"");
            builder.AppendLine($"set \"UPDATE_LOG={EscapeQuotedValue(Path.Combine(Path.GetDirectoryName(handoffState.MarkerPath)!, "update.log"))}\"");
        }

        public static void AppendLog(StringBuilder builder, string message)
        {
            builder.AppendLine($">>\"%UPDATE_LOG%\" echo [%date% %time%] {message}");
        }

        public static void AppendWaitGate(StringBuilder builder)
        {
            builder.AppendLine("call :wait_for_original_process");
            builder.AppendLine("if not \"%ERRORLEVEL%\"==\"0\" exit /b 1");
        }

        // The process can already be gone by the time the script starts. All other failures
        // (including a timeout or unavailable PowerShell) stop the batch before installation.
        private const string WaitForExit =
            "try { $p = [Diagnostics.Process]::GetProcessById([int]$env:ORIGINAL_PID) } " +
            "catch [ArgumentException] { $p = $null } catch { exit 2 }; " +
            "if ($null -ne $p -and -not $p.WaitForExit(15000)) { exit 1 }; ";

        private static string CheckHandoff(bool release)
        {
            // Use the same mutex as ExitUpdateHandoff. A restarted application may have consumed
            // this token and prepared a new operation before the old batch reaches cleanup.
            string action = release
                ? "$reopen = [IO.File]::Exists($env:REOPEN_REQUEST); [IO.File]::Delete($env:REOPEN_REQUEST); " +
                  "[IO.File]::Delete($env:UPDATE_MARKER); if ($reopen) { exit 10 }; "
                : "";
            return "powershell.exe -NoLogo -NoProfile -NonInteractive -Command \"$ErrorActionPreference='Stop'; " +
                (release ? "" : WaitForExit) +
                "$mutex = [Threading.Mutex]::new($false, $env:UPDATE_MUTEX); " +
                "try { if (-not $mutex.WaitOne(5000)) { exit 2 } } catch [Threading.AbandonedMutexException] {}; " +
                "try { if (-not [IO.File]::Exists($env:UPDATE_MARKER) -or " +
                "([IO.File]::ReadAllLines($env:UPDATE_MARKER))[0] -cne $env:UPDATE_TOKEN) { exit 3 }; " +
                action + "} finally { $mutex.ReleaseMutex(); $mutex.Dispose() }; exit 0\"";
        }

        public static void AppendWaitForOriginalProcess(StringBuilder builder)
        {
            builder.AppendLine(":wait_for_original_process");
            AppendLog(builder, "Waiting for original application process to exit.");
            builder.AppendLine(CheckHandoff(release: false));
            builder.AppendLine("if \"%ERRORLEVEL%\"==\"0\" goto wait_for_original_process_completed");
            AppendLog(builder, "Cannot confirm process exit or handoff ownership. Update cancelled before copying files. Code %ERRORLEVEL%.");
            builder.AppendLine("call :release_handoff");
            builder.AppendLine("if \"%ERRORLEVEL%\"==\"10\" goto wait_abort_cleanup");
            builder.AppendLine("if not \"%ERRORLEVEL%\"==\"0\" exit /b 1");
            builder.AppendLine(":wait_abort_cleanup");
            builder.AppendLine("call :schedule_cleanup");
            builder.AppendLine("exit /b 1");
            builder.AppendLine(":wait_for_original_process_completed");
            AppendLog(builder, "Original application process exited normally.");
            builder.AppendLine("exit /b 0");
            builder.AppendLine(":release_handoff");
            builder.AppendLine(CheckHandoff(release: true));
            builder.AppendLine("exit /b %ERRORLEVEL%");
        }

        public static void AppendRestartAndComplete(StringBuilder builder, string? restartArguments)
        {
            builder.AppendLine($"set \"{ExitUpdateHandoff.LaunchTokenEnvironmentVariable}=%UPDATE_TOKEN%\"");
            builder.AppendLine(string.IsNullOrWhiteSpace(restartArguments)
                ? "if exist \"%EXEPATH%\" start \"\" /b \"%EXEPATH%\""
                : $"if exist \"%EXEPATH%\" start \"\" /b \"%EXEPATH%\" {restartArguments}");
            builder.AppendLine("if not exist \"%EXEPATH%\" >>\"%UPDATE_LOG%\" echo [%date% %time%] Application executable missing. Restart skipped.");
            builder.AppendLine("ping -n 4 127.0.0.1 >nul");
            builder.AppendLine("call :release_handoff");
        }

        public static void AppendScheduleCleanup(StringBuilder builder)
        {
            builder.AppendLine(":schedule_cleanup");
            // Expand UPDATE_ROOT only in the child. Otherwise a literal %NAME% in the
            // staging path could be expanded a second time and select a different folder.
            builder.AppendLine("start \"\" /d \"%TEMP%\" /b cmd /d /v:off /c ping -n 4 127.0.0.1 ^>nul ^& rd /s /q \"%%UPDATE_ROOT%%\" 2^>nul");
            builder.AppendLine("exit /b 0");
        }

        // Inside a quoted batch assignment with delayed expansion disabled, ^ and & are literal.
        public static string EscapeQuotedValue(string value) => value.Replace("%", "%%", StringComparison.Ordinal);
    }
}
