using ColorVision.UI;
using Conoscope.ApplicationServices.Export;
using Conoscope.Core;
using Conoscope.Properties;
using log4net;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;

namespace Conoscope.Presentation;

/// <summary>
/// One export interaction. All modal dialogs run before borrowing live planes
/// for the synchronous writer or retaining headers for the background worker.
/// </summary>
internal sealed class ConoscopeDocumentExport(
    Window? owner, ConoscopeConfig config,
    Func<(ConoscopeSourceGeometry Geometry, ConoscopeChannels Channels)> readCurrent)
{
    private static readonly ILog log = LogManager.GetLogger(typeof(ConoscopeDocumentExport));

    internal async Task ExportMatrixAsync(ExportChannel channel, bool polar)
    {
        try
        {
            if (!TryBegin(channel, out var selected)) return;
            int digits = config.ExportDecimalPlaces;
            string stem = polar ? $"RCircle_Export_{channel}_{selected.Geometry.ModelName}" : $"DiameterLine_Export_{channel}";
            string? path = SelectPath(stem);
            if (path == null) return;

            ConoscopeExportJob job = new(path, (file, context) =>
            {
                if (polar) ConoscopeExportService.ExportCircleModeToCsv(file, channel, context, digits);
                else ConoscopeExportService.ExportAngleModeToCsv(file, channel, context, digits);
            });
            await RunAsync(selected, [channel], [job]);
        }
        catch (Exception ex) { ShowError(ex, polar ? Resources.MsgPolarExportFailed : Resources.MsgAzimuthExportFailed); }
    }

    internal async Task ExportAdvancedAsync()
    {
        try
        {
            if (!TryBegin(ExportChannel.Y, out var selected)) return;
            AdvancedExportDialog dialog = new(config.AdvancedExport, config.ExportDecimalPlaces) { Owner = owner };
            dialog.SetSource(selected.Geometry);
            if (dialog.ShowDialog() != true || dialog.Plan is not { } plan) return;
            config.AdvancedExport = dialog.Settings;
            SaveSettings();
            if (!TryRead(selected, plan.Channels, out _)) return;
            using var folder = new System.Windows.Forms.FolderBrowserDialog
            {
                Description = Resources.MsgSelectExportFolder, ShowNewFolderButton = true
            };
            if (folder.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
            await RunAsync(selected, plan.Channels, plan.CreateJobs(folder.SelectedPath, DateTime.Now));
        }
        catch (Exception ex) { ShowError(ex, Resources.MsgAdvancedExportFailed); }
    }

    internal void ExportSection(ExportChannel channel, string label, double angle,
        Action<string, ExportChannel, ConoscopeExportContext, double, ConoscopeCrossSectionExportOptions> write)
    {
        try
        {
            if (!TryBegin(channel, out var selected)) return;
            var dialog = new CurrentCurveExportDialog(new ConoscopeCrossSectionExportOptions
            {
                StepDegrees = config.CurrentCurveExportStepDegrees,
                IncludeMetadata = config.CurrentCurveExportIncludeMetadata,
                DecimalPlaces = config.ExportDecimalPlaces
            }) { Owner = owner };
            if (dialog.ShowDialog() != true || !TryRead(selected, [channel], out _)) return;
            var options = dialog.ExportOptions;
            string? path = SelectPath($"{label}_{angle}deg_{channel}");
            if (path == null || !TryRead(selected, [channel], out var channels)) return;

            write(path, channel, ConoscopeExportSource.CreateBorrowedContext(selected.Geometry, channels), angle, options);
            config.CurrentCurveExportStepDegrees = options.StepDegrees;
            config.CurrentCurveExportIncludeMetadata = options.IncludeMetadata;
            config.ExportDecimalPlaces = options.DecimalPlaces;
            SaveSettings();
            log.Info($"{label}截面导出成功: {path}");
        }
        catch (Exception ex) { ShowError(ex, Resources.MsgExportFailed); }
    }

    private string? SelectPath(string stem)
    {
        SaveFileDialog dialog = new()
        {
            Filter = Resources.LabelSaveFilterCsv, DefaultExt = "csv",
            FileName = $"{stem}_{DateTime.Now:yyyyMMdd_HHmmss}.csv", RestoreDirectory = true
        };
        return dialog.ShowDialog(owner) == true ? dialog.FileName : null;
    }

    private bool TryBegin(ExportChannel channel, out ConoscopeMeasurementSelection selection)
    {
        var (geometry, channels) = readCurrent();
        selection = new(geometry, channels);
        string? error = channels.Y == null ? Resources.MsgLoadImageFirst : channels.GetUnavailableReason(channel);
        if (error != null) return Warn(error);
        return true;
    }

    private bool TryRead(ConoscopeMeasurementSelection selected, IReadOnlyList<ExportChannel> requested, out ConoscopeChannels channels)
    {
        var current = readCurrent();
        channels = current.Channels;
        var measurement = new ConoscopeMeasurementSelection(current.Geometry, channels);
        foreach (var channel in requested)
        {
            if (!selected.Matches(measurement, channel)) return Warn(Resources.MeasurementSelectionChanged);
            if (channels.GetUnavailableReason(channel) is string error) return Warn(error);
        }
        return true;
    }

    private async Task RunAsync(ConoscopeMeasurementSelection selected, IReadOnlyList<ExportChannel> channels, IReadOnlyList<ConoscopeExportJob> jobs)
    {
        if (!TryRead(selected, channels, out var current)) return;
        var source = new ConoscopeExportSource(selected.Geometry, current);
        Exception? error = await ConoscopeExportProgressWindow.ExecuteAsync(source, jobs, owner);
        if (error != null) log.Error("CSV export failed", error);
    }

    private bool Warn(string message)
    {
        MessageBox.Show(owner, message, Resources.TitleHint, MessageBoxButton.OK, MessageBoxImage.Warning);
        return false;
    }

    private void ShowError(Exception error, string format)
    {
        log.Error("CSV export failed", error);
        MessageBox.Show(owner, CompositeFormatCache.Format(format, error.Message), Resources.TitleError, MessageBoxButton.OK, MessageBoxImage.Error);
    }

    private static void SaveSettings()
    {
        try { ConfigService.Instance.Save<ConoscopeConfig>(); }
        catch (Exception ex) { log.Warn("保存导出配置失败", ex); }
    }
}
