using ColorVision.UI.Plugins;
using log4net;
using Newtonsoft.Json;
using System.IO;
using System.Reflection;
using System.Text;

namespace ColorVision.Update;

internal sealed record InstalledUpdateComponent(Guid EventId, string ComponentType, string ComponentId,
    string? FromVersion, string ToVersion);

internal sealed record PendingInstalledUpdate(Uri Endpoint, Guid OperationId, InstalledUpdateComponent[] Components);

/// <summary>Stores a receipt only after the external installer completes its file and plugin updates.</summary>
public sealed class InstalledUpdateHistory
{
    private const int MaxOperationComponents = 200;
    private static readonly ILog Log = LogManager.GetLogger(typeof(InstalledUpdateHistory));
    private readonly string _stagedPath;
    private readonly string _completedPath;

    private InstalledUpdateHistory(string stagedPath, string completedPath)
    {
        _stagedPath = stagedPath;
        _completedPath = completedPath;
    }

    internal static string QueueDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ColorVision", "UpdateState", ExitUpdateHandoff.GetInstallationKey(AppContext.BaseDirectory), "PendingInstalls");

    public static InstalledUpdateHistory? Prepare(ExitUpdateHandoffState handoff, Uri? endpoint, string installedPlugins,
        string stagedPlugins, IReadOnlyList<string> pluginIds, string? stagedAppAssembly = null, Version? currentAppVersion = null)
    {
        if (endpoint == null || !UpdateHistoryDeviceIdentity.IsConfiguredHistoryEndpoint(endpoint))
            return null;

        try
        {
            var components = new List<InstalledUpdateComponent>();
            if (stagedAppAssembly != null && File.Exists(stagedAppAssembly))
            {
                Version? target = AssemblyName.GetAssemblyName(stagedAppAssembly).Version;
                if (target != null)
                    components.Add(new(Guid.NewGuid(), "app", "ColorVision", currentAppVersion?.ToString(), target.ToString()));
            }

            var installed = new InstalledPluginTargets(installedPlugins);
            foreach (string pluginId in pluginIds)
            {
                string? target = ReadPluginVersion(stagedPlugins, pluginId);
                if (target != null)
                    components.Add(new(Guid.NewGuid(), "plugin", pluginId, ReadPluginVersion(installedPlugins, pluginId, installed), target));
            }
            if (components.Count is 0 or > MaxOperationComponents)
                return null;

            Guid operationId = Guid.ParseExact(handoff.LaunchToken, "N");
            string stagedPath = Path.Combine(handoff.UpdateRoot, "installed-update.json");
            string directory = Path.Combine(Path.GetDirectoryName(handoff.MarkerPath)!, "PendingInstalls");
            Directory.CreateDirectory(directory);
            using (FileStream stream = File.Create(stagedPath))
            {
                var receipt = new PendingInstalledUpdate(endpoint, operationId, components.ToArray());
                System.Text.Json.JsonSerializer.Serialize(stream, receipt);
                stream.Flush(flushToDisk: true);
            }
            return new InstalledUpdateHistory(stagedPath, Path.Combine(directory, operationId.ToString("N") + ".json"));
        }
        catch (Exception ex)
        {
            Log.Warn("Unable to prepare the update installation receipt.", ex);
            return null;
        }
    }

    public void AppendSuccess(StringBuilder builder)
    {
        string staged = _stagedPath.Replace("%", "%%", StringComparison.Ordinal);
        string completed = _completedPath.Replace("%", "%%", StringComparison.Ordinal);
        string temporary = completed + ".tmp";
        builder.AppendLine($"copy /y \"{staged}\" \"{temporary}\" >nul 2>nul");
        builder.AppendLine("if errorlevel 1 goto installed_receipt_failed");
        // A final write fixes the completion time before the receipt is atomically made visible.
        builder.AppendLine($">>\"{temporary}\" echo(");
        builder.AppendLine("if errorlevel 1 goto installed_receipt_failed");
        builder.AppendLine($"move /y \"{temporary}\" \"{completed}\" >nul 2>nul");
        builder.AppendLine("if not errorlevel 1 goto installed_receipt_done");
        builder.AppendLine(":installed_receipt_failed");
        builder.AppendLine($"del /f /q \"{temporary}\" >nul 2>nul");
        ExternalUpdateBatchScript.AppendLog(builder, "Unable to preserve the update installation receipt.");
        builder.AppendLine(":installed_receipt_done");
    }

    internal static string? ReadPluginVersion(string plugins, string pluginId, InstalledPluginTargets? installed = null)
    {
        if (!PluginUpdater.TryGetPluginTargetDirectory(plugins, pluginId, out string directory))
            return null;
        string manifest = Path.Combine(installed?.Resolve(pluginId) ?? directory, "manifest.json");
        if (!File.Exists(manifest))
            return null;
        try
        {
            var value = JsonConvert.DeserializeObject<PluginManifest>(File.ReadAllText(manifest));
            return string.Equals(value?.Id, pluginId, StringComparison.OrdinalIgnoreCase)
                && Version.TryParse(value?.Version, out _) ? value.Version : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Newtonsoft.Json.JsonException)
        {
            Log.Warn($"Unable to read the installed-update version for {pluginId}.", ex);
            return null;
        }
    }
}
