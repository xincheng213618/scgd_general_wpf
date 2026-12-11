using ColorVision.Engine;
using ColorVision.Engine.Services.Results.LightArea;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.POI.AlgorithmImp;
using SqlSugar;
using System.Globalization;
using System.IO;

namespace ProjectARVRPro.Tests;

internal static class ScopedProcessBatch
{
    internal const string PoiTable = "t_scgd_algorithm_result_detail_poi_mtf";
    internal const string CommonDetailTable = "t_scgd_algorithm_result_detail_common";
    private static readonly DateTime CreatedAt = new(2026, 1, 1);

    internal static Func<SqlSugarClient> Create(DirectoryInfo directory, int batchId,
        IEnumerable<AlgResultMasterModel> masters, IEnumerable<DetailCommonModel>? details = null,
        IEnumerable<PoiPointResultModel>? points = null, IEnumerable<AlgResultLightAreaModel>? lightAreas = null,
        IEnumerable<MeasureResultImgModel>? images = null, Action<string, int>? observeDetailQuery = null,
        bool includeCommonDetailTable = true)
    {
        string path = Path.Combine(directory.FullName, $"batch-{Guid.NewGuid():N}.db");
        using (SqlSugarClient db = Open())
        {
            db.CodeFirst.InitTables(typeof(AlgResultMasterModel), typeof(PoiPointResultModel),
                typeof(AlgResultLightAreaModel), typeof(MeasureResultImgModel));
            if (includeCommonDetailTable)
                db.CodeFirst.InitTables<DetailCommonModel>();

            foreach (AlgResultMasterModel master in masters)
            {
                master.BatchId = batchId;
                master.CreateDate ??= CreatedAt;
                db.Insertable(master).OffIdentity().ExecuteCommand();
            }

            foreach (DetailCommonModel detail in details ?? [])
            {
                var statement = db.Insertable(detail);
                if (detail.Id > 0)
                    statement.OffIdentity();
                statement.ExecuteCommand();
            }

            foreach (PoiPointResultModel point in points ?? [])
                db.Insertable(point).ExecuteCommand();
            foreach (AlgResultLightAreaModel lightArea in lightAreas ?? [])
                db.Insertable(lightArea).ExecuteCommand();
            foreach (MeasureResultImgModel image in images ?? [])
            {
                image.BatchId = batchId;
                image.CreateDate = CreatedAt;
                db.Insertable(image).ExecuteCommand();
            }
        }

        return () =>
        {
            SqlSugarClient db = Open();
            if (observeDetailQuery != null)
            {
                db.Aop.OnLogExecuting = (sql, parameters) =>
                {
                    SugarParameter? master = parameters?.FirstOrDefault(parameter => parameter.ParameterName == "@masterId");
                    if (master != null)
                        observeDetailQuery(sql, Convert.ToInt32(master.Value, CultureInfo.InvariantCulture));
                };
            }
            return db;
        };

        SqlSugarClient Open() => new(new ConnectionConfig
        {
            ConnectionString = $"Data Source={path};Pooling=False",
            DbType = DbType.Sqlite,
            IsAutoCloseConnection = true,
            InitKeyType = InitKeyType.Attribute,
            ConfigureExternalServices = new ConfigureExternalServices
            {
                EntityService = (property, column) =>
                {
                    if (property.DeclaringType == typeof(PoiPointResultModel) && !column.IsPrimarykey)
                        column.IsNullable = true;
                },
            },
        });
    }

    internal static void Delete(DirectoryInfo directory)
    {
        TemporarySqliteFileCleanup.DeleteFiles(directory.EnumerateFiles().Select(file => file.FullName));
        directory.Delete();
    }
}
