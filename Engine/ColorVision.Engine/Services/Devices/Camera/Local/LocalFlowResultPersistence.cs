using ColorVision.Database;
using ColorVision.Engine.FlowProcessing;
using FlowEngineLib.Base;
using Newtonsoft.Json;
using SqlSugar;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace ColorVision.Engine.Services.Devices.Camera.Local
{
    internal interface ILocalFlowResultTransaction<TDetail> : IDisposable
        where TDetail : class, IEntity, new()
    {
        void Begin();
        int InsertMaster(AlgResultMasterModel model);
        int InsertDetails(IReadOnlyCollection<TDetail> details);
        void Commit();
        void Rollback();
    }

    internal sealed class SqlSugarLocalFlowResultTransaction<TDetail> : ILocalFlowResultTransaction<TDetail>
        where TDetail : class, IEntity, new()
    {
        private readonly SqlSugarClient db;

        public SqlSugarLocalFlowResultTransaction(MySqlConnectedEndpoint endpoint)
        {
            ArgumentNullException.ThrowIfNull(endpoint);
            db = endpoint.CreateDbClient();
        }

        public void Begin() => db.Ado.BeginTran();

        public int InsertMaster(AlgResultMasterModel model) => db.Insertable(model).ExecuteReturnIdentity();

        public int InsertDetails(IReadOnlyCollection<TDetail> details) => db.Insertable(details.ToList()).ExecuteCommand();

        public void Commit() => db.Ado.CommitTran();

        public void Rollback() => db.Ado.RollbackTran();

        public void Dispose() => db.Dispose();
    }

    internal static class LocalFlowResultPersistence
    {
        internal static MySqlConnectedEndpoint? ResolveEndpoint(CVStartCFC action)
            => FlowMeasurementBatch.TryGetBoundEndpoint(action, out MySqlConnectedEndpoint? endpoint)
                ? endpoint : MySqlControl.GetInstance().ConnectedEndpoint;

        internal static int ResolveBatchId(CVStartCFC action, MySqlConnectedEndpoint endpoint)
            => FlowMeasurementBatch.ResolveId(action, endpoint, serialNumber =>
            {
                if (string.IsNullOrWhiteSpace(serialNumber)) return null;
                using var db = endpoint.CreateDbClient();
                string codeMatch = db.CurrentConnectionConfig.DbType == DbType.Sqlite
                    ? "code COLLATE BINARY = @serialNumber"
                    : "CAST(code AS BINARY) = @serialNumber";
                int batchId = db.Ado.GetInt($"""
                    SELECT id FROM t_scgd_measure_batch
                    WHERE (code = @serialNumber AND {codeMatch})
                       OR (name = @serialNumber AND (code IS NULL OR LENGTH(code) = 0))
                    ORDER BY CASE WHEN {codeMatch} THEN 0 ELSE 1 END, id DESC
                    LIMIT 1
                    """, new SugarParameter("@serialNumber", serialNumber));
                return batchId > 0 ? batchId : null;
            }) ?? throw new InvalidOperationException($"找不到当前流程数据库中的批次：{action.SerialNumber}");

        public static int SaveAlgorithmResult(
            CVStartCFC action,
            MySqlConnectedEndpoint endpoint,
            ViewResultAlgType resultType,
            int? templateId,
            string? templateName,
            string? imageFile,
            string? deviceCode,
            int zIndex,
            int totalTime,
            object parameters,
            int resultCode = 0,
            string result = "ok",
            string? resultVersion = null)
        {
            AlgResultMasterModel model = CreateAlgorithmResultModel(
                action, endpoint, resultType, templateId, templateName, imageFile, deviceCode, zIndex, totalTime, parameters, resultCode, result, resultVersion);
            action.RuntimeResources.StopToken.ThrowIfCancellationRequested();
            int masterId = AlgResultMasterDao.InsertResult(endpoint, model);
            if (masterId <= 0) throw new InvalidOperationException($"保存本地算法结果失败：{resultType}。");
            return masterId;
        }

        public static int SaveAlgorithmResultWithDetails<TDetail>(
            CVStartCFC action,
            ViewResultAlgType resultType,
            int? templateId,
            string? templateName,
            string? imageFile,
            string? deviceCode,
            int zIndex,
            int totalTime,
            object parameters,
            Func<int, IReadOnlyCollection<TDetail>> createDetails,
            MySqlConnectedEndpoint endpoint,
            string? resultVersion = null)
            where TDetail : class, IEntity, new()
        {
            ArgumentNullException.ThrowIfNull(createDetails);
            AlgResultMasterModel model = CreateAlgorithmResultModel(
                action, endpoint, resultType, templateId, templateName, imageFile, deviceCode, zIndex, totalTime, parameters,
                resultVersion: resultVersion);
            return SaveAlgorithmResultWithDetailsCore(
                model,
                resultType,
                createDetails,
                () => new SqlSugarLocalFlowResultTransaction<TDetail>(endpoint),
                action.RuntimeResources.StopToken);
        }

        internal static int SaveAlgorithmResultWithDetailsCore<TDetail>(
            AlgResultMasterModel model,
            ViewResultAlgType resultType,
            Func<int, IReadOnlyCollection<TDetail>> createDetails,
            Func<ILocalFlowResultTransaction<TDetail>> transactionFactory,
            CancellationToken cancellationToken = default)
            where TDetail : class, IEntity, new()
        {
            ArgumentNullException.ThrowIfNull(model);
            ArgumentNullException.ThrowIfNull(createDetails);
            ArgumentNullException.ThrowIfNull(transactionFactory);
            cancellationToken.ThrowIfCancellationRequested();
            using ILocalFlowResultTransaction<TDetail> transaction = transactionFactory()
                ?? throw new InvalidOperationException("无法创建本地算法结果数据库事务。");
            transaction.Begin();
            try
            {
                int masterId = transaction.InsertMaster(model);
                if (masterId <= 0)
                    throw new InvalidOperationException($"保存本地算法结果主表失败：{resultType}。");

                List<TDetail> details = createDetails(masterId)?.ToList()
                    ?? throw new InvalidOperationException($"本地算法结果明细为空：{resultType}。");
                if (details.Count == 0)
                    throw new InvalidOperationException($"本地算法结果没有可保存的明细：{resultType}。");
                cancellationToken.ThrowIfCancellationRequested();
                int inserted = transaction.InsertDetails(details);
                if (inserted != details.Count)
                    throw new InvalidOperationException($"保存本地算法结果明细失败：应写入 {details.Count} 条，实际写入 {inserted} 条。");

                cancellationToken.ThrowIfCancellationRequested();
                transaction.Commit();
                return masterId;
            }
            catch (Exception saveException)
            {
                try
                {
                    transaction.Rollback();
                }
                catch (Exception rollbackException)
                {
                    throw new AggregateException("保存本地算法结果失败，且数据库事务回滚失败。", saveException, rollbackException);
                }
                throw;
            }
        }

        private static AlgResultMasterModel CreateAlgorithmResultModel(
            CVStartCFC action,
            MySqlConnectedEndpoint endpoint,
            ViewResultAlgType resultType,
            int? templateId,
            string? templateName,
            string? imageFile,
            string? deviceCode,
            int zIndex,
            int totalTime,
            object parameters,
            int resultCode = 0,
            string result = "ok",
            string? resultVersion = null)
        {
            ArgumentNullException.ThrowIfNull(action);
            ArgumentException.ThrowIfNullOrWhiteSpace(result);
            int batchId = ResolveBatchId(action, endpoint);
            var model = new AlgResultMasterModel
            {
                TId = templateId,
                TName = templateName ?? string.Empty,
                ImgFile = NullIfEmpty(imageFile),
                ImgFileType = resultType,
                version = resultVersion,
                BatchId = batchId,
                Zindex = zIndex,
                Params = JsonConvert.SerializeObject(parameters),
                DeviceCode = NullIfEmpty(deviceCode),
                ResultCode = resultCode,
                Result = result,
                TotalTime = totalTime,
                CreateDate = DateTime.Now
            };
            // Associate the result with the upstream measurement from this execution.
            if (action.Data.TryGetValue("SMUResult", out var value) && value is FlowEngineLib.SMUResultData { MasterId: > 0, MasterResultType: 200 } smu)
            {
                model.SMUDataID = smu.MasterId;
                model.VResult = double.IsFinite(smu.V) ? (float)smu.V : null;
                model.IResult = double.IsFinite(smu.I) ? (float)smu.I : null;
            }
            return model;
        }

        private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
    }
}
