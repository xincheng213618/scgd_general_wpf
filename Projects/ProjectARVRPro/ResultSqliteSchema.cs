using Microsoft.Data.Sqlite;
using SqlSugar;

namespace ProjectARVRPro;

internal static class ResultSqliteSchema
{
    private const string ObjectiveTable = "ObjectiveTestResultRecord";
    private const string FlowTable = "ARVRReuslt";

    public static void EnsureCreated(SqlSugarClient db)
    {
        ArgumentNullException.ThrowIfNull(db);

        var ado = db.Ado;
        ado.Open();
        try
        {
            // Reserve the SQLite writer before checking for missing columns so another process cannot race the upgrade.
            using var transaction = ((SqliteConnection)ado.Connection).BeginTransaction(deferred: false);
            ado.Transaction = transaction;
            try
            {
                Upgrade(db);
                transaction.Commit();
            }
            finally
            {
                ado.Transaction = null;
            }
        }
        finally
        {
            if (db.CurrentConnectionConfig.IsAutoCloseConnection)
                ado.Close();
        }
    }

    private static void Upgrade(SqlSugarClient db)
    {
        db.CodeFirst.InitTables<ObjectiveTestResultRecord, ProjectARVRReuslt>();
        ResultJsonPayloadStorage.EnsureSchema(db);
        ResultFlowBoundaries.EnsureCreated(db);

        db.Ado.ExecuteCommand($"CREATE INDEX IF NOT EXISTS \"IX_{ObjectiveTable}_SN\" ON \"{ObjectiveTable}\" (\"SN\");");
        db.Ado.ExecuteCommand($"CREATE INDEX IF NOT EXISTS \"IX_{ObjectiveTable}_TrimSN_Id\" ON \"{ObjectiveTable}\" (TRIM(\"SN\"), \"Id\");");
        db.Ado.ExecuteCommand($"CREATE INDEX IF NOT EXISTS \"IX_{ObjectiveTable}_CreateTime\" ON \"{ObjectiveTable}\" (\"CreateTime\");");
        db.Ado.ExecuteCommand($"CREATE INDEX IF NOT EXISTS \"IX_{ObjectiveTable}_UpdateTime\" ON \"{ObjectiveTable}\" (\"UpdateTime\");");
        db.Ado.ExecuteCommand($"CREATE INDEX IF NOT EXISTS \"IX_{ObjectiveTable}_TotalResult\" ON \"{ObjectiveTable}\" (\"TotalResult\");");
        db.Ado.ExecuteCommand($"CREATE INDEX IF NOT EXISTS \"IX_{ObjectiveTable}_IsFinalized_UpdateTime\" ON \"{ObjectiveTable}\" (\"IsFinalized\", \"UpdateTime\");");
        db.Ado.ExecuteCommand($"CREATE INDEX IF NOT EXISTS \"IX_{ObjectiveTable}_Statistics\" ON \"{ObjectiveTable}\" (\"IsFinalized\", \"UpdateTime\", \"CreateTime\", \"TotalResult\");");
        db.Ado.ExecuteCommand($"CREATE INDEX IF NOT EXISTS \"IX_{ObjectiveTable}_ObjectiveSessionKey\" ON \"{ObjectiveTable}\" (\"ObjectiveSessionKey\", \"SN\") WHERE \"ObjectiveSessionKey\" IS NOT NULL;");
        db.Ado.ExecuteCommand($"CREATE INDEX IF NOT EXISTS \"IX_{FlowTable}_CreateTime\" ON \"{FlowTable}\" (\"CreateTime\");");
        db.Ado.ExecuteCommand($"CREATE INDEX IF NOT EXISTS \"IX_{FlowTable}_SN_CreateTime\" ON \"{FlowTable}\" (\"SN\", \"CreateTime\");");
        db.Ado.ExecuteCommand($"CREATE INDEX IF NOT EXISTS \"IX_{FlowTable}_SN_Id\" ON \"{FlowTable}\" (\"SN\", \"Id\");");
        db.Ado.ExecuteCommand($"CREATE INDEX IF NOT EXISTS \"IX_{FlowTable}_BatchId\" ON \"{FlowTable}\" (\"BatchId\");");
        db.Ado.ExecuteCommand($"CREATE INDEX IF NOT EXISTS \"IX_{FlowTable}_ObjectiveSessionKey_SN_Id\" ON \"{FlowTable}\" (\"ObjectiveSessionKey\", \"SN\", \"Id\") WHERE \"ObjectiveSessionKey\" IS NOT NULL;");
    }
}
