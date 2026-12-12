using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.Distortion2;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ProjectARVRPro.Recipe;
using System.Globalization;
using System.IO;

namespace ProjectARVRPro.Process.Distortion;

internal static class DistortionBatchResults
{
    internal static bool Apply(IProcessExecutionContext ctx, DistortionViewTestResult target, DistortionPointSource pointSource, DistortionRecipeConfig recipe,
        string showConfig, string? ratioUnit, string ratioSuffix)
    {
        int batchId = ctx.Batch.Id;
        var masters = ctx.ReadMasterResults()
            .Where(master => master.ImgFileType == ViewResultAlgType.Distortion && master.version == "2.0").ToList();
        if (masters.Count == 0)
            throw new InvalidDataException($"批次 {batchId} 没有可判定的畸变 2.0 记录。");

        foreach (var master in masters)
        {
            if (master.ResultCode is int code && code != 0)
                throw new InvalidDataException($"畸变结果 ID {master.Id} 执行失败，ResultCode={code}。{master.Result}");
        }

        bool allPassed = true;
        foreach (var master in masters)
        {
            var details = ctx.TryReadDetails(DeatilCommonDao.Instance, master.Id)
                ?? throw new InvalidDataException($"无法读取畸变结果 ID {master.Id} 的数据库明细。");
            if (details.Count != 1)
                throw new InvalidDataException($"畸变结果 ID {master.Id} 需要一条数据库明细，实际 {details.Count} 条。");

            try
            {
                ApplyRecord(details[0], target, pointSource, recipe, showConfig, ratioUnit, ratioSuffix);
            }
            catch (Exception error) when (error is JsonException or InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                throw new InvalidDataException($"畸变结果 ID {master.Id} 明细 {details[0].Id}：{error.Message}", error);
            }

            allPassed &= GetItems(target).All(item => item.TestResult);
        }
        return allPassed;
    }

    private static void ApplyRecord(DetailCommonModel detailModel, DistortionViewTestResult target, DistortionPointSource pointSource,
        DistortionRecipeConfig recipe, string showConfig, string? ratioUnit, string ratioSuffix)
    {
        var detail = new Distortion2View(detailModel);
        if (detail.DistortionReslut is not { } source)
            throw new InvalidDataException("结果文件缺失、无法读取或内容为空。");

        target.Points.Clear();
        if (DistortionPointSourceHelper.GetPoints(source, pointSource) is { } points)
            target.Points.AddRange(points.Select(point => new System.Windows.Point(point.X, point.Y)));

        // Validate this record on its own. A TV-only record cannot erase
        // earlier geometry, and earlier geometry cannot validate an empty record.
        var current = new DistortionTestResult();
        DistortionGeometryResultBuilder.Apply(source, recipe, current, showConfig);
        bool hasMeasurements = current.MaximumTiltDegrees != null || current.MaximumEdgeLengthDifferencePercent != null;
        target.MaximumTiltDegrees = current.MaximumTiltDegrees ?? target.MaximumTiltDegrees;
        target.MaximumEdgeLengthDifferencePercent = current.MaximumEdgeLengthDifferencePercent ?? target.MaximumEdgeLengthDifferencePercent;
        var document = JObject.Parse(detail.Result);
        if (document.GetValue("Optic_Distortion", StringComparison.OrdinalIgnoreCase) is JObject optic)
            target.OpticDistortion = Build(optic, "opticRatio", nameof(target.OpticDistortion), recipe.OpticDistortion) ?? target.OpticDistortion;

        if (document.GetValue("TV_distortion", StringComparison.OrdinalIgnoreCase) is JObject tv)
        {
            var horizontal = Build(tv, "horizontalRatio", nameof(target.HorizontalTVDistortion), recipe.HorizontalTVDistortion);
            var vertical = Build(tv, "verticalRatio", nameof(target.VerticalTVDistortion), recipe.VerticalTVDistortion);
            if ((horizontal == null) != (vertical == null))
                throw new InvalidDataException("TV 指标缺少水平或垂直实测值。");
            target.HorizontalTVDistortion = horizontal ?? target.HorizontalTVDistortion;
            target.VerticalTVDistortion = vertical ?? target.VerticalTVDistortion;
        }

        if (document.GetValue("Point9_distortion", StringComparison.OrdinalIgnoreCase) is JObject point9)
        {
            target.DistortionTop = Build(point9, "topRatio", nameof(target.DistortionTop), recipe.DistortionTop) ?? target.DistortionTop;
            target.DistortionBottom = Build(point9, "bottomRatio", nameof(target.DistortionBottom), recipe.DistortionBottom) ?? target.DistortionBottom;
            target.DistortionLeft = Build(point9, "leftRatio", nameof(target.DistortionLeft), recipe.DistortionLeft) ?? target.DistortionLeft;
            target.DistortionRight = Build(point9, "rightRatio", nameof(target.DistortionRight), recipe.DistortionRight) ?? target.DistortionRight;
            target.KeystoneHoriz = Build(point9, "keyStoneHoriRatio", nameof(target.KeystoneHoriz), recipe.KeystoneHoriz) ?? target.KeystoneHoriz;
            target.KeystoneVert = Build(point9, "keyStoneVercRatio", nameof(target.KeystoneVert), recipe.KeystoneVert) ?? target.KeystoneVert;
        }

        if (!hasMeasurements)
            throw new InvalidDataException("没有可判定的畸变实测值。");

        ObjectiveTestItem? Build(JObject group, string field, string itemName, RecipeBase metricRecipe)
        {
            var token = group.GetValue(field, StringComparison.OrdinalIgnoreCase);
            if (token == null) return null;

            double rawValue = token.Type switch
            {
                JTokenType.Integer or JTokenType.Float => token.Value<double>(),
                JTokenType.String when double.TryParse(token.Value<string>(), NumberStyles.Float | NumberStyles.AllowThousands,
                    CultureInfo.InvariantCulture, out double value) => value,
                _ => double.NaN,
            };
            if (!double.IsFinite(rawValue))
                throw new InvalidDataException($"畸变实测字段 {field} 缺少有限数值。");

            double corrected = metricRecipe.Apply(rawValue);
            if (!double.IsFinite(corrected))
                throw new InvalidDataException($"畸变指标 {itemName} 修正后的数值无效。");
            hasMeasurements = true;
            return new ObjectiveTestItem
            {
                Name = itemName, Value = corrected, LowLimit = metricRecipe.Min, UpLimit = metricRecipe.Max,
                TestValue = corrected.ToString(showConfig) + ratioSuffix, Unit = ratioUnit!,
            };
        }
    }

    internal static IEnumerable<ObjectiveTestItem> GetItems(DistortionTestResult result)
    {
        ObjectiveTestItem?[] items =
        [
            result.HorizontalTVDistortion, result.VerticalTVDistortion, result.OpticDistortion,
            result.DistortionTop, result.DistortionBottom, result.DistortionLeft, result.DistortionRight,
            result.KeystoneHoriz, result.KeystoneVert, result.MaximumTiltDegrees, result.MaximumEdgeLengthDifferencePercent,
        ];
        return items.OfType<ObjectiveTestItem>();
    }

    internal static void Reject(IProcessExecutionContext context, string message)
    {
        context.Result.Result = false;
        context.Result.Msg = message;
        context.Result.ViewResultJson = string.Empty;
        context.ObjectiveTestResult.TotalResult = false;
    }
}
