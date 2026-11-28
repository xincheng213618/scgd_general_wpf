using ColorVision.Database;

namespace ProjectARVRPro
{
    public sealed class ProjectARVRProFeedbackCollector : SqliteFeedbackCollector
    {
        public override string Name => "ARVRPro 测试与阶段耗时记录";
        public override string Description => "测试结果、切图、预处理、流程及结果处理时间，包含压缩结果正文";
        public override int Order => 34;
        protected override string DatabasePath => ViewResultManager.SqliteDbPath;
        protected override string DatabaseFileName => "ProjectARVRPro.db";

        protected override void ExportTables(SqliteFeedbackExport export)
        {
            string[] resultTimes = ["CreateTime", "SwitchRequestedAt", "SwitchAcknowledgedAt", "PictureSwitchStartedAt",
                "PictureSwitchCompletedAt", "PreProcessingCompletedAt", "FlowStartedAt", "FlowCompletedAt", "ResultProcessingCompletedAt"];
            const string objectiveTable = "ObjectiveTestResultRecord";
            const string resultTable = "ARVRReuslt";
            bool keyedObjectives = export.HasColumn(objectiveTable, ResultFlowBoundaries.SessionKeyColumn);
            bool keyedSteps = export.HasColumn(resultTable, ResultFlowBoundaries.SessionKeyColumn);
            bool canLinkLegacy = export.HasColumn(objectiveTable, "ResultId") && export.HasColumn(resultTable, "Id");
            bool canLinkSession = keyedObjectives && keyedSteps
                && export.HasColumn(objectiveTable, "SN") && export.HasColumn(resultTable, "SN");
            string groups = export.Recent("ObjectiveTestResultRecord", "src", ["CreateTime", "UpdateTime"]);
            if (canLinkLegacy)
                groups += $$"""
                     OR ({{Legacy("src", keyedObjectives)}} AND src.ResultId IN (
                         SELECT result.Id FROM source.ARVRReuslt AS result
                         WHERE {{Legacy("result", keyedSteps)}} AND {{export.Recent(resultTable, "result", resultTimes)}}
                     ))
                    """;
            if (canLinkSession)
                groups += $$"""
                     OR EXISTS (SELECT 1 FROM source.ARVRReuslt AS result
                         WHERE {{SameSession("src", "result")}} AND {{export.Recent(resultTable, "result", resultTimes)}})
                    """;
            export.ExportTable(objectiveTable, groups);

            string results = export.Recent(resultTable, "src", resultTimes);
            if (canLinkLegacy)
            {
                results += $$"""
                     OR ({{Legacy("src", keyedSteps)}} AND src.Id IN (
                         SELECT O.ResultId FROM main.ObjectiveTestResultRecord AS O WHERE {{Legacy("O", keyedObjectives)}}
                     ))
                    """;
                if (export.HasColumn(resultTable, "SN") && export.HasColumn(resultTable, "CreateTime")
                    && export.HasColumn(objectiveTable, "Id") && export.HasColumn(objectiveTable, "SN")
                    && export.HasColumn(objectiveTable, "CreateTime") && export.HasColumn(objectiveTable, "UpdateTime"))
                    results += EarlyBatchSteps(export.HasTable(ResultFlowBoundaries.TableName), keyedObjectives, keyedSteps);
            }
            if (canLinkSession && export.HasColumn(resultTable, "CreateTime"))
                results += $$"""
                     OR (julianday(src.CreateTime) <= julianday(@localTo) AND EXISTS (
                         SELECT 1 FROM main.ObjectiveTestResultRecord AS O WHERE {{SameSession("O", "src")}}
                     ))
                    """;
            export.ExportTable(resultTable, results);

            if (export.HasTable(ResultFlowBoundaries.TableName))
            {
                var serialQueries = new List<string>();
                if (export.HasColumn(objectiveTable, "SN"))
                    serialQueries.Add($"SELECT COALESCE(TRIM(visible.SN), '') FROM main.{objectiveTable} AS visible WHERE {Legacy("visible", keyedObjectives)}");
                if (export.HasColumn(resultTable, "SN"))
                    serialQueries.Add($"SELECT COALESCE(TRIM(visible.SN), '') FROM main.{resultTable} AS visible WHERE {Legacy("visible", keyedSteps)}");
                // Only legacy step ownership can depend on archived ID ranges.
                string scope = serialQueries.Count == 0
                    ? "0" : $"COALESCE(TRIM(src.SN), '') IN ({string.Join(" UNION ALL ", serialQueries)})";
                if (keyedObjectives && export.HasColumn(objectiveTable, "Id") && export.HasColumn(ResultFlowBoundaries.TableName, "Id"))
                    scope += $" AND NOT EXISTS (SELECT 1 FROM source.{objectiveTable} AS O WHERE O.Id = src.Id AND NOT {ResultFlowBoundaries.LegacyRowSql("O")})";
                export.ExportTable(ResultFlowBoundaries.TableName, scope);
            }
        }

        private static string Legacy(string alias, bool hasSessionKey) => hasSessionKey ? ResultFlowBoundaries.LegacyRowSql(alias) : "1";

        private static string SameSession(string objective, string step) =>
            $"NOT ({ResultFlowBoundaries.LegacyRowSql(objective)}) AND "
            + $"{objective}.\"{ResultFlowBoundaries.SessionKeyColumn}\" = {step}.\"{ResultFlowBoundaries.SessionKeyColumn}\" AND {objective}.SN = {step}.SN";

        // The export can omit an older header, so resolve the predecessor from the original snapshot.
        private static string EarlyBatchSteps(bool includeRetiredBoundaries, bool keyedObjectives, bool keyedSteps) => $$"""
             OR src.Id IN (
                WITH ExportedBatchBounds AS MATERIALIZED (
                    SELECT O.SN, O.ResultId, julianday(O.CreateTime) AS StartedAt, julianday(O.UpdateTime) AS EndedAt,
                           {{ResultFlowBoundaries.PreviousResultIdSql("O", includeRetired: includeRetiredBoundaries,
                               attachedSource: true, excludeKeyedPredecessors: keyedObjectives)}} AS PreviousResultId
                    FROM main.ObjectiveTestResultRecord AS O
                    CROSS JOIN source.ARVRReuslt AS endpoint ON endpoint.Id = O.ResultId AND endpoint.SN = O.SN
                    WHERE {{Legacy("O", keyedObjectives)}} AND {{Legacy("endpoint", keyedSteps)}}
                      AND O.ResultId > 0 AND TRIM(O.SN) <> '' AND julianday(O.CreateTime) < julianday(@localFrom)
                )
                SELECT F.Id FROM ExportedBatchBounds AS B
                CROSS JOIN source.ARVRReuslt AS F ON F.SN = B.SN AND F.Id > B.PreviousResultId AND F.Id <= B.ResultId
                WHERE {{Legacy("F", keyedSteps)}} AND julianday(F.CreateTime) < julianday(@localFrom)
                  AND julianday(F.CreateTime) BETWEEN B.StartedAt AND B.EndedAt
             )
            """;
    }
}
