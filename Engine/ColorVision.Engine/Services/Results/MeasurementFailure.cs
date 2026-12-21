namespace ColorVision.Engine.Services.Results;

// Spectrum and SMU tables store a result code but no diagnostic message.
internal static class MeasurementFailure
{
    internal static string? Describe(int? code, string? message = null)
    {
        if (code is null or 0) return null;
        string label = $"{EngineLocalization.Get("失败")} ({code})";
        return string.IsNullOrWhiteSpace(message) ? label : $"{label} {message}";
    }
}
