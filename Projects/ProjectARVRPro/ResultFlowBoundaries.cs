using SqlSugar;

namespace ProjectARVRPro;

internal static class ResultFlowBoundaries
{
    internal const string TableName = "ObjectiveResultFlowBoundary";

    internal static void EnsureCreated(SqlSugarClient db)
    {
        db.Ado.ExecuteCommand($$"""
            CREATE TABLE IF NOT EXISTS "{{TableName}}" ("Id" INTEGER PRIMARY KEY, "SN" TEXT, "ResultId" INTEGER);
            CREATE INDEX IF NOT EXISTS "IX_{{TableName}}_TrimSN_Id" ON "{{TableName}}" (TRIM("SN"), "Id");
            CREATE INDEX IF NOT EXISTS "IX_{{TableName}}_SN_Id" ON "{{TableName}}" ("SN", "Id");
            """);
    }

    internal static void PreserveExpired(SqlSugarClient db, DateTime cutoff)
    {
        db.Ado.ExecuteCommand($$"""
            INSERT INTO "{{TableName}}" ("Id", "SN", "ResultId")
            SELECT "Id", "SN", "ResultId" FROM "ObjectiveTestResultRecord" WHERE "UpdateTime" < @cutoff
            ON CONFLICT ("Id") DO UPDATE SET "SN" = excluded."SN", "ResultId" = excluded."ResultId";
            """, new SugarParameter("@cutoff", cutoff));
    }

    internal static void ClearIfPresent(SqlSugarClient db)
    {
        int exists = db.Ado.GetInt("SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = @name COLLATE NOCASE);",
            new SugarParameter("@name", TableName));
        if (exists != 0)
            db.Ado.ExecuteCommand($"DELETE FROM \"{TableName}\";");
    }

    internal static string PreviousResultIdSql(string row, bool normalizeSerial = true, bool includeRetired = true,
        bool attachedSource = false)
    {
        string schemaPrefix = attachedSource ? "source." : string.Empty;
        string serial = normalizeSerial ? $"TRIM(Previous.\"SN\") IS TRIM({row}.\"SN\")" : $"Previous.\"SN\" = {row}.\"SN\"";
        string condition = $"{serial} AND Previous.\"Id\" < {row}.\"Id\" AND Previous.\"ResultId\" > 0 ORDER BY Previous.\"Id\" DESC LIMIT 1";
        string visible = $"COALESCE((SELECT Previous.\"ResultId\" FROM {schemaPrefix}\"ObjectiveTestResultRecord\" AS Previous WHERE {condition}), 0)";
        if (!includeRetired) return visible;

        // Each branch seeks one row. A merged database can contain an earlier live snapshot of an archived batch.
        return $$"""
            CASE WHEN EXISTS (SELECT 1 FROM {{schemaPrefix}}"{{TableName}}") THEN COALESCE((SELECT "ResultId" FROM (
                SELECT L."Id", L."ResultId", 1 AS "Priority" FROM (
                    SELECT Previous."Id", Previous."ResultId" FROM {{schemaPrefix}}"ObjectiveTestResultRecord" AS Previous WHERE {{condition}}
                ) AS L
                UNION ALL
                SELECT A."Id", A."ResultId", 0 AS "Priority" FROM (
                    SELECT Previous."Id", Previous."ResultId" FROM {{schemaPrefix}}"{{TableName}}" AS Previous WHERE {{condition}}
                ) AS A
            ) ORDER BY "Id" DESC, "Priority" LIMIT 1), 0) ELSE {{visible}} END
            """;
    }

    internal static string PreviousVisibleBoundsSql(string window) =>
        $"COALESCE(LAG(\"ResultId\") OVER {window}, 0) AS \"PreviousVisibleResultId\", LAG(\"Id\") OVER {window} AS \"PreviousVisibleId\"";

    internal static string IncludeRetiredBoundsSql(string row, bool includeRetired)
    {
        string visible = $"{row}.\"PreviousVisibleResultId\"";
        // The visible window already resolved its predecessor. Seek only a newer archive or an archive of the same batch.
        string boundary = !includeRetired ? visible : $$"""
            CASE WHEN EXISTS (SELECT 1 FROM "{{TableName}}") THEN COALESCE((
                SELECT A."ResultId" FROM "{{TableName}}" AS A
                WHERE TRIM(A."SN") IS TRIM({{row}}."SN") AND A."Id" < {{row}}."Id"
                  AND A."Id" >= COALESCE({{row}}."PreviousVisibleId", 0) AND A."ResultId" > 0
                ORDER BY A."Id" DESC LIMIT 1
            ), {{visible}}) ELSE {{visible}} END
            """;

        // An existing header with no usable endpoint cannot invalidate any earlier known lower bound.
        return $$"""
            CASE WHEN {{row}}."PreviousVisibleId" IS NOT NULL AND {{visible}} <= 0
                 THEN {{PreviousResultIdSql(row, includeRetired: includeRetired)}} ELSE {{boundary}} END
            """;
    }
}
