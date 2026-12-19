using ColorVision.Engine;
using FlowEngineLib;
using SqlSugar;

namespace ColorVision.UI.Tests;

public class FlowFinalizedExecutionApiTests
{
    [Fact]
    public void BatchResultCodesRoundTripWithoutRenumberingHistory()
    {
        using var db = new SqlSugarClient(new ConnectionConfig
        {
            ConnectionString = "Data Source=:memory:", DbType = DbType.Sqlite,
            IsAutoCloseConnection = false, InitKeyType = InitKeyType.Attribute
        });
        db.Ado.ExecuteCommand("CREATE TABLE t_scgd_measure_batch (id INTEGER PRIMARY KEY, result_code INTEGER)");
        FlowStatus[] stored = [FlowStatus.Ready, FlowStatus.Runing, FlowStatus.Paused, FlowStatus.Failed,
            FlowStatus.Canceled, FlowStatus.OverTime, FlowStatus.Completed];
        for (int code = 0; code < stored.Length; code++)
        {
            db.Ado.ExecuteCommand($"INSERT INTO t_scgd_measure_batch (id, result_code) VALUES ({code}, {code})");
            var batch = db.Queryable<MeasureBatchModel>().Where(item => item.Id == code)
                .Select(item => new MeasureBatchModel { FlowStatus = item.FlowStatus }).Single();
            Assert.Equal(stored[code], batch.FlowStatus);
            Assert.Equal(code, (int)batch.FlowStatus);
            int next = (code + 1) % stored.Length;
            batch.FlowStatus = stored[next];
            db.Updateable(batch).UpdateColumns(item => item.FlowStatus).Where(item => item.Id == code).ExecuteCommand();
            Assert.Equal(next, db.Ado.GetInt($"SELECT result_code FROM t_scgd_measure_batch WHERE id = {code}"));
        }
    }
}
