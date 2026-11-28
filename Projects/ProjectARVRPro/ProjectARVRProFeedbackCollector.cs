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
            bool canLinkResults = export.HasColumn("ObjectiveTestResultRecord", "ResultId") && export.HasColumn("ARVRReuslt", "Id");
            string groups = export.Recent("ObjectiveTestResultRecord", "src", ["CreateTime", "UpdateTime"]);
            if (canLinkResults)
                groups += " OR src.ResultId IN (SELECT result.Id FROM source.ARVRReuslt result WHERE "
                    + export.Recent("ARVRReuslt", "result", resultTimes) + ")";
            export.ExportTable("ObjectiveTestResultRecord", groups);

            string results = export.Recent("ARVRReuslt", "src", resultTimes);
            if (canLinkResults)
            {
                results += " OR src.Id IN (SELECT ResultId FROM main.ObjectiveTestResultRecord)";
                if (export.HasColumn("ARVRReuslt", "SN") && export.HasColumn("ARVRReuslt", "CreateTime")
                    && export.HasColumn("ObjectiveTestResultRecord", "Id") && export.HasColumn("ObjectiveTestResultRecord", "SN")
                    && export.HasColumn("ObjectiveTestResultRecord", "CreateTime") && export.HasColumn("ObjectiveTestResultRecord", "UpdateTime"))
                    results += EarlyBatchSteps(export.HasTable(ResultFlowBoundaries.TableName));
            }
            export.ExportTable("ARVRReuslt", results);

            if (export.HasTable(ResultFlowBoundaries.TableName))
            {
                var serialQueries = new List<string>();
                foreach (string table in new[] { "ObjectiveTestResultRecord", "ARVRReuslt" })
                {
                    if (export.HasColumn(table, "SN"))
                        serialQueries.Add($"SELECT COALESCE(TRIM(visible.SN), '') FROM main.{table} AS visible");
                }
                // Keep archived ownership only for serials already present in this feedback export.
                string scope = serialQueries.Count == 0
                    ? "0" : $"COALESCE(TRIM(src.SN), '') IN ({string.Join(" UNION ALL ", serialQueries)})";
                export.ExportTable(ResultFlowBoundaries.TableName, scope);
            }
        }

        // The export can omit an older header, so resolve the predecessor from the original snapshot.
        private static string EarlyBatchSteps(bool includeRetiredBoundaries) => $$"""
             OR src.Id IN (
                WITH ExportedBatchBounds AS MATERIALIZED (
                    SELECT O.SN, O.ResultId, julianday(O.CreateTime) AS StartedAt, julianday(O.UpdateTime) AS EndedAt,
                           {{ResultFlowBoundaries.PreviousResultIdSql("O", includeRetired: includeRetiredBoundaries, attachedSource: true)}} AS PreviousResultId
                    FROM main.ObjectiveTestResultRecord AS O
                    CROSS JOIN source.ARVRReuslt AS endpoint ON endpoint.Id = O.ResultId AND endpoint.SN = O.SN
                    WHERE O.ResultId > 0 AND TRIM(O.SN) <> '' AND julianday(O.CreateTime) < julianday(@localFrom)
                )
                SELECT F.Id FROM ExportedBatchBounds AS B
                CROSS JOIN source.ARVRReuslt AS F ON F.SN = B.SN AND F.Id > B.PreviousResultId AND F.Id <= B.ResultId
                WHERE julianday(F.CreateTime) < julianday(@localFrom)
                  AND julianday(F.CreateTime) BETWEEN B.StartedAt AND B.EndedAt
             )
            """;
    }
}
