using ColorVision.Engine;
using ColorVision.Engine.Templates.POI.AlgorithmImp;
using SqlSugar;
using System.IO;
using System.Text.Json;

namespace ProjectKB;

internal sealed class KBFlowResultSource(Func<SqlSugarClient> openDatabase, int batchId, string batchCode)
{
    private const int KeyboardTemplateDictionaryId = 150;

    internal KBFlowMeasurements? ReadMeasurements()
    {
        using var db = openDatabase();
        if (!ContainsOwnedBatch(db)) return null;

        var results = db.Queryable<AlgResultMasterModel>().Where(row => row.BatchId == batchId).ToList();
        var keyboards = results.Where(result => result.ImgFileType is ViewResultAlgType.KB or ViewResultAlgType.KB_Raw).ToList();
        if (keyboards.Count == 0)
            throw new InvalidDataException(DisplayText.Get("找不到对映的按键，请检查流程配置是否计算KB模板"));

        var usableKeyboards = keyboards.Where(result => result.ResultCode.GetValueOrDefault() == 0).ToList();
        if (usableKeyboards.Count == 0)
        {
            string failures = string.Join("、", keyboards.Take(5).Select(result => $"{result.Id} (ResultCode={result.ResultCode})"));
            throw new InvalidDataException(DisplayText.Format($"本批次 KB/KB_Raw 主记录均执行失败。记录：{failures}"));
        }
        if (usableKeyboards.Count > 1)
        {
            string ids = string.Join("、", usableKeyboards.Take(5).Select(result => result.Id));
            throw new InvalidDataException(DisplayText.Format($"本批次有多条可用 KB/KB_Raw 主记录（{usableKeyboards.Count} 条），无法唯一确定键位模板及结果图。记录 ID：{ids}"));
        }

        AlgResultMasterModel keyboard = usableKeyboards[0];
        var templates = db.Queryable<ModMasterModel>().Where(row => row.Pid == KeyboardTemplateDictionaryId);
        var template = keyboard.TId is int templateId && templateId > 0
            ? templates.First(row => row.Id == templateId)
            : templates.First(row => row.Name == keyboard.TName);

        var otherKeyboardIds = keyboards.Where(result => result.Id > 0 && result.Id != keyboard.Id).Select(result => result.Id).ToHashSet();
        var pointSources = results.Where(result => (result.ImgFileType is ViewResultAlgType.POI_Y or ViewResultAlgType.POI_Y_V2)
            && result.ResultCode.GetValueOrDefault() == 0
            && !ReferencesOtherKeyboardLayout(result.Params, otherKeyboardIds)).ToList();

        var points = new List<(ViewResultAlgType Type, PoiPointResultModel Point)>();
        if (pointSources.Count == 1)
        {
            AlgResultMasterModel source = pointSources[0];
            foreach (PoiPointResultModel point in db.Queryable<PoiPointResultModel>().Where(row => row.Pid == source.Id).ToList())
                points.Add((source.ImgFileType, point));
        }
        else if (pointSources.Count > 1)
        {
            int?[] sourceIds = pointSources.Select(source => (int?)source.Id).ToArray();
            var details = db.Queryable<PoiPointResultModel>().Where(row => sourceIds.Contains(row.Pid)).ToList().ToLookup(point => point.Pid);
            foreach (AlgResultMasterModel source in pointSources)
            {
                foreach (PoiPointResultModel point in details[source.Id])
                    points.Add((source.ImgFileType, point));
            }
        }

        return new KBFlowMeasurements(keyboard, template?.JsonVal, points);
    }

    private static bool ReferencesOtherKeyboardLayout(string? parameters, HashSet<int> otherKeyboardIds)
    {
        if (otherKeyboardIds.Count == 0 || string.IsNullOrWhiteSpace(parameters)) return false;

        try
        {
            using var document = JsonDocument.Parse(parameters);
            var root = document.RootElement;
            // LocalRealPoiNode records the IN_POI detail source separately from the image source.
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("POISourceMasterId", out var source)
                && source.ValueKind == JsonValueKind.Number
                && source.TryGetInt32(out int sourceId)
                && otherKeyboardIds.Contains(sourceId);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal IReadOnlyList<MeasureResultImgModel> GetImages(int requestedBatchId)
    {
        if (requestedBatchId != batchId || batchId <= 0) return [];

        using var db = openDatabase();
        if (!ContainsOwnedBatch(db)) return [];

        return db.Queryable<MeasureResultImgModel>().Where(row => row.BatchId == batchId).OrderBy(row => row.Id).ToList();
    }

    private bool ContainsOwnedBatch(SqlSugarClient db)
    {
        if (batchId <= 0 || string.IsNullOrWhiteSpace(batchCode)) return false;

        string? persistedCode = db.Queryable<MeasureBatchModel>().Where(row => row.Id == batchId).Select(row => row.Code).First();
        return string.Equals(persistedCode, batchCode, StringComparison.Ordinal);
    }
}

internal sealed record KBFlowMeasurements(
    AlgResultMasterModel Keyboard,
    string? TemplateJson,
    IReadOnlyList<(ViewResultAlgType Type, PoiPointResultModel Point)> Points);
