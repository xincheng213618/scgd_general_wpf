using ColorVision.Engine;
using SqlSugar;
using System.IO;
using Xunit;

namespace ProjectKB.Tests;

public sealed class KBFlowAnalysisHistoryTests
{
    [Fact]
    public void AnalysisRejectsSameBatchIdInAnotherDatabaseDespiteMatchingProductSerial()
    {
        const int batchId = 1;
        const string serial = "shared-product";
        DirectoryInfo directory = Directory.CreateTempSubdirectory("CV-kb-flow-analysis-");
        try
        {
            string original = Path.Combine(directory.FullName, "original.db");
            string unrelated = Path.Combine(directory.FullName, "unrelated.db");
            Assert.Equal(batchId, AddBatch(original, "Original-Run", serial));
            Assert.Equal(batchId, AddBatch(unrelated, "original-run", serial));

            string activeDatabase = original;
            var result = new KBItemMaster { BatchId = batchId, Code = "Original-Run", SN = serial };
            var batch = ProjectKBWindow.ResolveAnalysisBatch(result, ReadActiveBatch);
            Assert.NotNull(batch);
            Assert.Equal(result.BatchId, batch.Id);
            Assert.Equal(result.Code, batch.Code);

            activeDatabase = unrelated;
            Assert.Null(ProjectKBWindow.ResolveAnalysisBatch(result, ReadActiveBatch));
            Assert.Equal(result.Code, batch.Code);
            activeDatabase = original;
            Assert.Equal(result.Code, ProjectKBWindow.ResolveAnalysisBatch(result, ReadActiveBatch)?.Code);

            MeasureBatchModel? ReadActiveBatch(int id)
            {
                using var db = Open(activeDatabase);
                return db.Queryable<MeasureBatchModel>().First(row => row.Id == id);
            }
        }
        finally
        {
            foreach (FileInfo file in directory.EnumerateFiles())
                file.Delete();
            directory.Delete();
        }
    }

    [Fact]
    public void AnalysisSkipsLookupWhenTheHistoricalBatchIdentityIsIncomplete()
    {
        Assert.Null(ProjectKBWindow.ResolveAnalysisBatch(null, UnexpectedRead));
        Assert.Null(ProjectKBWindow.ResolveAnalysisBatch(new KBItemMaster { Code = "code", SN = "serial" }, UnexpectedRead));
        Assert.Null(ProjectKBWindow.ResolveAnalysisBatch(new KBItemMaster { BatchId = 1, Code = " ", SN = "serial" }, UnexpectedRead));
        Assert.Null(ProjectKBWindow.ResolveAnalysisBatch(new KBItemMaster { BatchId = 1, Code = "code" }, _ => null));

        static MeasureBatchModel UnexpectedRead(int _) => throw new InvalidOperationException("Incomplete identity should never query the database.");
    }

    private static int AddBatch(string path, string code, string serial)
    {
        using var db = Open(path);
        db.CodeFirst.InitTables<MeasureBatchModel>();
        return db.Insertable(new MeasureBatchModel { Code = code, Name = serial }).ExecuteReturnIdentity();
    }

    private static SqlSugarClient Open(string path) => new(new ConnectionConfig
    {
        ConnectionString = $"Data Source={path};Pooling=False",
        DbType = DbType.Sqlite,
        IsAutoCloseConnection = true,
    });
}
