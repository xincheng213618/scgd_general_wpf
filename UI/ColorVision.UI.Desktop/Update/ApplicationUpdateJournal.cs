using log4net;
using System.IO;
using System.Text;
using System.Text.Json;

namespace ColorVision.Update;

public enum ApplicationUpdatePhase { CopyingFiles, SwitchingPlugins, PluginsReverted, PluginRollbackFailed }

public sealed record ApplicationUpdateIntent(Guid OperationId, DateTimeOffset PreparedAt,
    Version? FromVersion, Version? TargetVersion, bool IncludesApplication, IReadOnlyDictionary<string, string?> Plugins);

public sealed record InterruptedApplicationUpdate(ApplicationUpdatePhase Phase, ApplicationUpdateIntent Intent);

/// <summary>Records what could have changed, independently of the optional online success receipt.</summary>
public static class ApplicationUpdateJournal
{
    private const string PlanFile = "update-plan.json";
    private const string PendingFile = "update.incomplete";
    private static readonly ILog Log = LogManager.GetLogger(typeof(ApplicationUpdateJournal));

    // This file stays in staging until the external updater has verified ownership and process exit.
    public static void Prepare(ExitUpdateHandoffState handoff, Version? current, Version? target, bool includesApplication,
        string stagedPlugins, IReadOnlyList<string> pluginIds)
    {
        var plugins = pluginIds.ToDictionary(id => id, id => InstalledUpdateHistory.ReadPluginVersion(stagedPlugins, id),
            StringComparer.OrdinalIgnoreCase);
        var intent = new ApplicationUpdateIntent(Guid.ParseExact(handoff.LaunchToken, "N"), DateTimeOffset.UtcNow,
            current, target, includesApplication, plugins);
        using FileStream stream = File.Create(Path.Combine(handoff.UpdateRoot, PlanFile));
        JsonSerializer.Serialize(stream, intent);
        stream.Flush(flushToDisk: true);
    }

    public static void AppendBegin(StringBuilder builder, ExitUpdateHandoffState handoff)
    {
        string path = Path.Combine(Path.GetDirectoryName(handoff.MarkerPath)!, PendingFile);
        builder.AppendLine($"set \"UPDATE_JOURNAL={ExternalUpdateBatchScript.EscapeQuotedValue(path)}\"");
        builder.AppendLine("call :record_update_phase CopyingFiles");
        builder.AppendLine("if errorlevel 1 goto fail");
    }

    public static void AppendPluginSwitch(StringBuilder builder)
    {
        builder.AppendLine("call :record_update_phase SwitchingPlugins");
        builder.AppendLine("if errorlevel 1 goto fail");
    }

    public static void AppendFailure(StringBuilder builder)
    {
        builder.AppendLine("if \"%PLUGIN_ROLLBACK_FAILED%\"==\"0\" call :record_update_phase PluginsReverted");
        builder.AppendLine("if \"%PLUGIN_ROLLBACK_FAILED%\"==\"1\" call :record_update_phase PluginRollbackFailed");
    }

    public static void AppendSuccess(StringBuilder builder)
    {
        builder.AppendLine("if not exist \"%UPDATE_JOURNAL%\\\" del /f /q \"%UPDATE_JOURNAL%\" >nul 2>nul");
        builder.AppendLine("if exist \"%UPDATE_JOURNAL%\" >>\"%UPDATE_LOG%\" echo Cannot clear completed update journal.");
    }

    public static void AppendPhaseFunction(StringBuilder builder)
    {
        // Only fixed phase names become command text. Copy the JSON as data, including long or unusual plugin IDs.
        // Replace within the state directory so an interrupted write leaves the preceding phase intact.
        builder.AppendLine(":record_update_phase");
        builder.AppendLine("set \"JOURNAL_TMP=%UPDATE_JOURNAL%.%UPDATE_TOKEN%.tmp\"");
        builder.AppendLine("ver >nul"); // Reset ERRORLEVEL when a failed plugin move called this function.
        builder.AppendLine("if exist \"%UPDATE_JOURNAL%\\\" goto update_journal_failed");
        builder.AppendLine(">\"%JOURNAL_TMP%\" echo %1");
        builder.AppendLine("if errorlevel 1 goto update_journal_failed");
        builder.AppendLine($">>\"%JOURNAL_TMP%\" type \"%UPDATE_ROOT%\\{PlanFile}\"");
        builder.AppendLine("if errorlevel 1 goto update_journal_failed");
        builder.AppendLine("move /y \"%JOURNAL_TMP%\" \"%UPDATE_JOURNAL%\" >nul 2>nul");
        builder.AppendLine("if errorlevel 1 goto update_journal_failed");
        ExternalUpdateBatchScript.AppendLog(builder, "Update %UPDATE_TOKEN% phase: %1.");
        builder.AppendLine("exit /b 0");
        builder.AppendLine(":update_journal_failed");
        ExternalUpdateBatchScript.AppendLog(builder, "Cannot record update phase %1.");
        builder.AppendLine("if not exist \"%JOURNAL_TMP%\\\" del /f /q \"%JOURNAL_TMP%\" >nul 2>nul");
        builder.AppendLine("exit /b 1");
    }

    public static InterruptedApplicationUpdate? Read(string programDirectory, string? stateRootOverride = null)
    {
        InterruptedApplicationUpdate? result = null;
        Access(programDirectory, stateRootOverride, (_, update) => result = update);
        return result;
    }

    public static void Acknowledge(string programDirectory, Guid operationId, string? stateRootOverride = null)
    {
        Access(programDirectory, stateRootOverride, (path, update) =>
        {
            if (update.Intent.OperationId == operationId)
                File.Move(path, Path.Combine(Path.GetDirectoryName(path)!, "update.last-interrupted"), overwrite: true);
        });
    }

    private static void Access(string programDirectory, string? stateRootOverride, Action<string, InterruptedApplicationUpdate> action)
    {
        try
        {
            ExitUpdateHandoff.WithIdleStateFile(programDirectory, stateRootOverride, PendingFile, path =>
            {
                string[] lines = File.ReadAllLines(path);
                if (lines.Length != 2 || !Enum.TryParse(lines[0], out ApplicationUpdatePhase phase) || !Enum.IsDefined(phase)
                    || JsonSerializer.Deserialize<ApplicationUpdateIntent>(lines[1]) is not { Plugins: not null } intent
                    || intent.OperationId == Guid.Empty)
                    throw new InvalidDataException("Unrecognized update journal.");
                action(path, new InterruptedApplicationUpdate(phase, intent));
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException or JsonException or InvalidDataException)
        {
            Log.Warn("Cannot inspect or archive the interrupted update. Its record has been preserved.", ex);
        }
    }
}
