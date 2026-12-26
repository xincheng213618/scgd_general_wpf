using ColorVision.Database;
using ColorVision.Engine.Messages;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.MTF2;
using ColorVision.Engine.Templates.POI.AlgorithmImp;
using ColorVision.ImageEditor;
using log4net;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using static ColorVision.Engine.EngineLocalization;

namespace ColorVision.Engine.Services.Devices.Algorithm;

// Observe just the submitted request. The history view is independent and might not even be open.
internal sealed record ServiceWorkbenchResult(string Text, bool Warning = false, IReadOnlyList<AnalysisWorkbenchMetric>? Metrics = null)
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(ServiceWorkbenchResult));

    internal static async Task<ServiceWorkbenchResult> ReadAsync(MsgRecord record, string deviceCode,
        MySqlConnectedEndpoint? endpoint, CancellationToken token)
    {
        var completion = record.WorkerCompletion ?? record.LegacyNotificationCompletion;
        var state = await completion.WaitAsync(token).ConfigureAwait(false);
        var reply = record.MsgReturn;
        if (state == MsgRecordState.Timeout) return new(Get("等待算法服务响应超时。"), true);
        if (state != MsgRecordState.Success || reply is not { HasCode: true, Code: 0 })
            return new(string.IsNullOrWhiteSpace(reply?.Message) ? Get("服务算法计算失败。") : reply.Message, true);

        var data = reply.Data as JObject;
        if (!MsgReturn.TryReadInteger(data?["MasterId"], out int id) || id <= 0)
        {
            var message = string.IsNullOrWhiteSpace(reply.Message) ? Get("服务已响应。") : reply.Message;
            return new(message + Environment.NewLine + Get("服务未返回可查询的结果编号。"), true);
        }

        var unavailable = new ServiceWorkbenchResult(Format($"结果 #{id} 暂时无法读取，请在算法历史中查看。"), true);
        if (endpoint?.IsCurrent != true) return unavailable;
        try
        {
            var result = await Task.Run(() =>
            {
                if (!endpoint.IsCurrent) return unavailable;
                using var db = endpoint.CreateDbClient();
                var master = db.Queryable<AlgResultMasterModel>().First(row => row.Id == id);
                if (master == null || !endpoint.IsCurrent ||
                    (!string.IsNullOrWhiteSpace(master.DeviceCode) && master.DeviceCode != deviceCode) ||
                    (MsgReturn.TryReadInteger(data?["MasterResultType"], out int type) && type >= 0 && type != (int)master.ImgFileType))
                    return unavailable;

                token.ThrowIfCancellationRequested();
                var title = Format($"结果 #{id}  ·  {master.TotalTime} ms");
                if (!string.IsNullOrWhiteSpace(master.TName)) title += $"  ·  {master.TName}";
                if (master.ResultCode is not (null or 0))
                    return new ServiceWorkbenchResult(title + Environment.NewLine + (master.Result ?? Get("服务算法计算失败。")), true);

                if (master.ImgFileType == ViewResultAlgType.KB_Raw)
                {
                    var keys = db.Queryable<PoiPointResultModel>().Where(row => row.Pid == id).OrderBy(row => row.Id).Take(51).ToList();
                    var text = new StringBuilder(title).AppendLine().AppendLine(Get("按键与光晕灰阶"));
                    if (keys.Count > 50) text.AppendLine(Get("仅显示前 100 项，完整结果请在算法历史中查看。"));
                    List<AnalysisWorkbenchMetric> readings = [];
                    foreach (var key in keys.Take(50))
                    {
                        token.ThrowIfCancellationRequested();
                        var pair = JArray.Parse(key.Value!);
                        readings.Add(new($"{key.PoiName} · {Get("按键")}", Gray(pair[0])));
                        readings.Add(new($"{key.PoiName} · {Get("光晕")}", Gray(pair[1])));
                    }
                    return FormatMetrics(text, readings, false);
                }
                var detail = db.Queryable<DetailCommonModel>().First(row => row.PId == id);
                token.ThrowIfCancellationRequested();
                return Describe(master, title, detail);
            }, token).WaitAsync(token).ConfigureAwait(false);
            return endpoint.IsCurrent ? result : unavailable;
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            Log.Warn($"Cannot read service result {id}.", error);
            return unavailable;
        }
    }

    private static double? Gray(JToken? reading) => reading?.Value<long>("PixNumber") > 0 ? reading.Value<double?>("Y") : null;

    private static ServiceWorkbenchResult Describe(AlgResultMasterModel master, string title, DetailCommonModel? detail)
    {
        var text = new StringBuilder(title).AppendLine();
        if (!string.IsNullOrWhiteSpace(master.Result) && !string.Equals(master.Result, "ok", StringComparison.OrdinalIgnoreCase))
            text.AppendLine(master.Result);
        List<AnalysisWorkbenchMetric> metrics = [];
        bool mtf = master.ImgFileType == ViewResultAlgType.MTF && master.version == "2.0";
        if (!string.IsNullOrWhiteSpace(detail?.ResultJson))
        {
            if (mtf)
            {
                var data = new MTFDetailViewReslut(detail).MTFResult;
                if (data?.resultChild is { Count: > 0 } groups)
                {
                    foreach (var group in groups)
                    {
                        metrics.Add(new($"{group.name} · H", group.horizontalAverage));
                        metrics.Add(new($"{group.name} · V", group.verticalAverage));
                        metrics.Add(new($"{group.name} · {Get("平均")}", group.Average));
                        foreach (var rect in group.childRects ?? [])
                            metrics.Add(new($"{group.name} · #{rect.id}", rect.mtfValue));
                    }
                }
                else if (data?.result != null)
                    foreach (var item in data.result)
                        metrics.Add(new(string.IsNullOrWhiteSpace(item.name) ? $"#{item.id}" : item.name, item.mtfValue));
            }
            else
            {
                AppendSummary(detail.ResultJson, text, metrics);
            }
        }

        return FormatMetrics(text, metrics, mtf);
    }

    private static ServiceWorkbenchResult FormatMetrics(StringBuilder text, List<AnalysisWorkbenchMetric> metrics, bool mtf)
    {
        if (metrics.Count == 0)
        {
            text.Append(mtf ? Get("未能读取 MTF 测量值，请检查结果文件。") : Get("完整结果请在算法历史中查看。"));
            return new(text.ToString(), mtf);
        }
        text.AppendLine();
        foreach (var metric in metrics)
            text.Append(metric.Name).Append("    ").AppendLine(metric.Value?.ToString(mtf ? "F6" : "G8") ?? "—");
        return new(text.ToString().TrimEnd(), metrics.Any(m => m.Value == null), metrics);
    }

    private static void AppendSummary(string json, StringBuilder text, List<AnalysisWorkbenchMetric> metrics)
    {
        // Other service algorithms may return large curves or defect lists. Preview only the scalar fields.
        var root = JToken.Parse(json);
        if (root is JObject wrapper && wrapper["ResultFileName"]?.Value<string>() is { Length: > 0 } path)
        {
            if (!string.Equals(Path.GetExtension(path), ".json", StringComparison.OrdinalIgnoreCase)
                || !File.Exists(path) || new FileInfo(path).Length > 4 * 1024 * 1024) return;
            root = JToken.Parse(File.ReadAllText(path));
        }
        if (root is not JContainer container) return;
        foreach (var value in container.Descendants().OfType<JValue>())
        {
            if (value.Type is not (JTokenType.Float or JTokenType.Integer) || value.Parent is not JProperty) continue;
            if (metrics.Count == 100)
            {
                text.AppendLine(Get("仅显示前 100 项，完整结果请在算法历史中查看。"));
                break;
            }
            metrics.Add(new(value.Path, value.Value<double>()));
        }
    }
}
