namespace ProjectARVRPro.Exports.Sz;

internal sealed class SzCsvExporter : ITestResultCustomExporter
{
    public CustomTestResultOutputProfile Profile => CustomTestResultOutputProfile.SZ_CSV;

    public string FileSuffix => string.Empty;

    public string GetFileName(ObjectiveTestResultExportContext context) => CustomerCsvFile.GetSerialFileName(context.SerialNumber);

    public string Export(ObjectiveTestResultExportContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        IReadOnlyList<ObjectiveTestCsvRow> rows = SzCsvProjector.CollectRows(context.Result, context.FlowResults, context.LuxLuminanceUniformityFormat);
        return CustomerCsvFile.Write(context.OutputDirectory, GetFileName(context), rows);
    }
}
