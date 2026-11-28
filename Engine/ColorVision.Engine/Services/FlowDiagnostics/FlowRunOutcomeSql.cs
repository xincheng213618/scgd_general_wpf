using System;

namespace ColorVision.Engine.Services.FlowDiagnostics;

internal static class FlowRunOutcomeSql
{
    internal static string Valid(string? alias = null)
    {
        string prefix = alias == null ? string.Empty : alias + ".";
        string status = prefix + "status";
        string outcome = prefix + "final_outcome";
        string elapsed = prefix + "elapsed_ms";
        return FormattableString.Invariant($"""
            CASE WHEN typeof({status})='integer' AND {status} BETWEEN {int.MinValue} AND {int.MaxValue}
                  AND ({outcome} IS NULL OR (typeof({outcome})='integer' AND {outcome} BETWEEN {int.MinValue} AND {int.MaxValue}))
                  AND typeof({elapsed})='integer' THEN 1 ELSE 0 END
            """);
    }
}
