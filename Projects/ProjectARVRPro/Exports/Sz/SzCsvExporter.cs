using ProjectARVRPro.Exports.Lux;

namespace ProjectARVRPro.Exports.Sz;

internal sealed class SzCsvExporter : ITestResultCustomExporter
{
    public CustomTestResultOutputProfile Profile => CustomTestResultOutputProfile.SZ_CSV;

    public string FileSuffix => string.Empty;

    public string GetFileName(ObjectiveTestResultExportContext context) => CustomerCsvFile.GetSerialFileName(context.SerialNumber);

    public string Export(ObjectiveTestResultExportContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        IEnumerable<ObjectiveTestCsvRow> rows = LuxCsvProjector.CollectRows(context.Result, LuxCsvFormat.Current, context.FlowResults,
            luminanceUniformityFormat: context.LuxLuminanceUniformityFormat);
        if (context.Result.StrayLightTestResults is { Count: > 0 } strayLightResults)
            rows = rows.Concat(strayLightResults.SelectMany(static entry => ObjectiveTestCsvRowCollector.FromObject(new[] { entry.Value }, entry.Key)));
        if (context.Result.MTFHV0478_5TestResults is { Count: > 0 } mtfResults)
            rows = rows.Concat(mtfResults.SelectMany(static entry => ObjectiveTestCsvRowCollector.FromObject(entry.Value, entry.Key)));
        return CustomerCsvFile.Write(context.OutputDirectory, GetFileName(context), rows);
    }
}
