using ProjectARVRPro.Exports;
using ProjectARVRPro.Exports.Lux;
using ProjectARVRPro.Exports.Sz;
using ProjectARVRPro.ImageExport;
using System.Diagnostics;
using System.IO;

namespace ProjectARVRPro;

public partial class ARVRWindow
{
    private async Task<bool> ExportCustomerReportAsync(CustomTestResultExportOptions options, string serialNumber, DateTime exportTime,
        int objectiveRecordId, LuxCsvWriteContext? csvLog = null, IReadOnlyList<ProjectARVRReuslt>? flowResults = null)
    {
        CustomTestResultOutputProfile profile = options.Profile;
        bool csvProfile = CustomTestResultExportService.IsCustomerCsvProfile(profile);
        if (!options.Enabled || (csvLog != null && !csvProfile))
            return false;

        string directory = options.Directory;
        if (csvProfile)
            csvLog ??= new(serialNumber, CurrentFlowResult?.BatchId, ProjectConfig.LuxMachineNo, ProcessManager.ActiveGroup?.Name, null);
        var elapsed = Stopwatch.StartNew();
        string outputPath = directory;
        try
        {
            var context = new ObjectiveTestResultExportContext
            {
                Result = ObjectiveTestResult,
                SerialNumber = serialNumber,
                OutputDirectory = directory,
                BaseFileName = BuildDailyCustomXlsxBaseFileName(exportTime, options.ProjectName),
                ExportTime = exportTime,
                LuxMtfFormat = options.LuxMtfFormat,
                LuxLuminanceUniformityFormat = options.LuxLuminanceUniformityFormat,
                FlowResults = csvProfile
                    ? flowResults ?? ViewResultManager.ReadObjectiveTestFlowResults(objectiveRecordId,
                        profile == CustomTestResultOutputProfile.SZ_CSV ? SzCsvProjector.RequiresFlowPayload : LuxCsvProjector.RequiresFlowPayload)
                    : Array.Empty<ProjectARVRReuslt>()
            };
            outputPath = CustomTestResultExportService.GetOutputPath(context, profile);
            outputPath = Path.GetFullPath(outputPath);
            string currentSnDirectory = ProjectImageExportService.BuildOutputDirectory(options.ImageDirectory, options.SaveByDate, exportTime, serialNumber);
            using var write = ResultStorageSpaceManager.Instance.BeginWrite(directory, options.AutoCleanupEnabled, options.MinimumFreeSpaceGB, currentSnDirectory, outputPath);
            await write.EnsureSpaceAsync();
            string savedPath = CustomTestResultExportService.Export(context, profile);
            outputPath = Path.GetFullPath(savedPath);
        }
        catch (Exception ex)
        {
            csvLog?.LogResult(outputPath, elapsed.ElapsedMilliseconds, ex);
            throw;
        }
        if (csvLog == null) log.Info($"客户报表导出完成:{outputPath}");
        else csvLog.LogResult(outputPath, elapsed.ElapsedMilliseconds);
        return true;
    }
}
