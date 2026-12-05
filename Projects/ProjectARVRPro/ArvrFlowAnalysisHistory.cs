using ColorVision.Common.Utilities;
using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.FlowProcessing.Diagnostics;
using ColorVision.UI;
using Microsoft.Data.Sqlite;
using System.IO;

namespace ProjectARVRPro;

internal static class ArvrFlowAnalysisHistory
{
    private const string RunTable = "FlowRunRecord";
    private const string NoMatchingRun = "流程诊断库中没有与该批次和运行编号匹配的记录。";
    private const string AmbiguousRun = "该批次匹配到多个流程运行，无法确定要查看的记录。";

    internal static MeasureBatchModel ResolveLocalBatch(ProjectARVRReuslt result)
    {
        string path = ConfigService.Instance.GetRequiredService<FlowNodeRecordConfig>().SqliteDbPath;
        return new MeasureBatchModel
        {
            Id = result.BatchId,
            Code = ResolveSerialNumber(path, result),
            Name = result.SN,
            CreateDate = result.CreateTime,
            TotalTime = (int)Math.Clamp(result.RunTime, 0, int.MaxValue),
            FlowStatus = result.FlowStatus,
        };
    }

    internal static string ResolveSerialNumber(string databasePath, ProjectARVRReuslt result)
    {
        bool hasCode = !string.IsNullOrWhiteSpace(result.Code);
        if (result.BatchId <= 0 || (!hasCode && string.IsNullOrWhiteSpace(result.SN)))
            throw new InvalidDataException("该记录缺少批次 ID 或运行编号，无法关联流程诊断。");
        if (!File.Exists(databasePath))
            throw new FileNotFoundException("找不到流程诊断库 FlowNodeRecords.db。", databasePath);

        var source = new ReadOnlySqliteDatabase(databasePath);
        string[] supportedTables = [RunTable, "FlowNodeRecord", "FlowNodeMessage"];
        string[] tables = supportedTables.Where(table => source.HasColumn(table, "batch_id") && source.HasColumn(table, "serial_number")).ToArray();
        if (tables.Length == 0)
            throw new InvalidDataException("流程诊断库缺少批次 ID 或运行编号字段。");

        using var connection = new SqliteConnection(source.ConnectionString);
        connection.Open();
        using var query = connection.CreateCommand();
        query.Parameters.AddWithValue("@batchId", result.BatchId);
        if (hasCode)
            return ResolveExactCode(query, tables, result.Code);

        // Two journal rows or two distinct detail keys are enough to establish ambiguity.
        const string legacyMatch = """
            batch_id = @batchId AND (
                serial_number COLLATE BINARY IN (@sn, @sanitizedSn)
                OR substr(serial_number, 1, length(@prefix)) COLLATE BINARY = @prefix)
            """;
        var candidates = tables.Select(table => table == RunTable
            ? $"SELECT * FROM (SELECT serial_number, 1 AS is_run FROM {table} WHERE {legacyMatch} LIMIT 2)"
            : $"SELECT * FROM (SELECT DISTINCT serial_number COLLATE BINARY AS serial_number, 0 AS is_run FROM {table} WHERE {legacyMatch} LIMIT 2)");
        query.CommandText = $"""
            SELECT serial_number, SUM(is_run)
            FROM ({string.Join(" UNION ALL ", candidates)})
            GROUP BY serial_number COLLATE BINARY
            LIMIT 2
            """;
        query.Parameters.AddWithValue("@sn", result.SN);
        query.Parameters.AddWithValue("@sanitizedSn", Tool.SanitizeFileName(result.SN));
        query.Parameters.AddWithValue("@prefix", Tool.SanitizeFileName(result.SN + "_"));

        using var rows = query.ExecuteReader();
        if (!rows.Read())
            throw new InvalidDataException(NoMatchingRun);
        string serialNumber = rows.GetString(0);
        if (rows.GetInt64(1) > 1 || rows.Read())
            throw new InvalidDataException(AmbiguousRun);
        return serialNumber;
    }

    private static string ResolveExactCode(SqliteCommand query, string[] tables, string code)
    {
        const string match = "batch_id = @batchId AND serial_number COLLATE BINARY = @code";
        string runCount = tables.Contains(RunTable)
            ? $"(SELECT COUNT(*) FROM (SELECT 1 FROM {RunTable} WHERE {match} LIMIT 2))"
            : "0";
        string fallback = string.Join("\n", tables.Where(table => table != RunTable)
            .Select(table => $"WHEN EXISTS (SELECT 1 FROM {table} WHERE {match}) THEN 1"));
        // Once a journal match is found, its count determines the result without reading the detail tables.
        query.CommandText = $"""
            SELECT CASE WHEN RunCount > 0 THEN RunCount
                        {fallback}
                        ELSE 0 END
            FROM (SELECT {runCount} AS RunCount)
            """;
        query.Parameters.AddWithValue("@code", code);
        return query.ExecuteScalar() switch
        {
            1L => code,
            0L => throw new InvalidDataException(NoMatchingRun),
            _ => throw new InvalidDataException(AmbiguousRun),
        };
    }
}
