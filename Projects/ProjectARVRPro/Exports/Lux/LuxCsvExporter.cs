namespace ProjectARVRPro.Exports.Lux;

public enum LuxCsvFormat { Current, Legacy }

public sealed class LuxCsvExporter(LuxCsvFormat format) : ITestResultCustomExporter
{
    public CustomTestResultOutputProfile Profile => format == LuxCsvFormat.Legacy
        ? CustomTestResultOutputProfile.LUX_Legacy_CSV : CustomTestResultOutputProfile.LUX_Current_CSV;

    public string FileSuffix => string.Empty;

    public string GetFileName(ObjectiveTestResultExportContext context) =>
        CustomerCsvFile.GetSerialFileName(context.SerialNumber);

    public string Export(ObjectiveTestResultExportContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var rows = LuxCsvProjector.CollectRows(context.Result, format, context.FlowResults, context.LuxMtfFormat, context.LuxLuminanceUniformityFormat);
        return CustomerCsvFile.Write(context.OutputDirectory, GetFileName(context), rows);
    }
}
