using ColorVision.Common.NativeMethods;
using ColorVision.Engine.Templates.Jsons.MTF2;
using ProjectARVRPro.Recipe;
using System.Globalization;

namespace ProjectARVRPro.Process.MTF.VRPartition;

internal static class VRMtfPartitionCalculator
{
    public static VRMtfPartitionViewTestResult Calculate(IReadOnlyList<MTFItem>? source, VRMtfPartitionProcessConfig config, MtfRecipeCorrection correction)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (config.Size <= 0 || !double.IsFinite(config.Center)
            || config.Center < 0 || config.Center > config.Size - 1)
            throw new ArgumentException("VR分区的网格边长或中心无效。");

        double[] radii = [config.RA, config.RB, config.RC, config.RD];
        if (radii.Any(radius => !double.IsFinite(radius) || radius < 0)
            || radii.Zip(radii.Skip(1), (inner, outer) => inner < outer).Any(increasing => !increasing))
            throw new ArgumentException("VR分区半径必须满足0≤RA<RB<RC<RD。");
        if (source == null || source.Count != (long)config.Size * config.Size)
            throw new ArgumentException($"VR分区需要{config.Size}×{config.Size}个点，实际为{source?.Count ?? 0}。");
        if (source.Any(point => point == null || string.IsNullOrWhiteSpace(point.name)
            || !point.mtfValue.HasValue || !double.IsFinite(point.mtfValue.Value)))
            throw new ArgumentException("VR分区包含缺少名称、测量值或非有限值的点。");
        // A complete set of canonical P_1 through P_N already has a unique slot for each point.
        MTFItem[]? sorted = TryOrderNumberedPoints(source);
        if (sorted == null)
        {
            if (source.Select(point => point.name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != source.Count)
                throw new ArgumentException("VR分区点名称重复，无法确定网格顺序。");
            sorted = source.OrderBy(point => point.name, Comparer<string>.Create(Shlwapi.CompareLogical)).ToArray();
        }
        var result = new VRMtfPartitionViewTestResult { PointCount = sorted.Length };
        List<double>[] regions = [new(), new(), new(), new()];
        for (int index = 0; index < sorted.Length; index++)
        {
            MTFItem point = sorted[index];
            double value = point.mtfValue!.Value;
            result.Items.Add(new ObjectiveTestItem
            {
                Name = point.name,
                Value = value,
                TestValue = value.ToString(config.ShowConfig),
                Unit = config.Unit
            });
            double row = index / config.Size - config.Center;
            double column = index % config.Size - config.Center;
            double distance = Math.Sqrt(row * row + column * column);
            int pointRegion = -1;
            for (int region = 0; region < radii.Length; region++)
            {
                if (distance > radii[region]) continue;
                regions[region].Add(value);
                pointRegion = region;
                break;
            }
            result.PointRegions.Add(pointRegion);
        }

        for (int region = 0; region < regions.Length; region++)
        {
            string regionName = ((char)('A' + region)).ToString();
            List<double> values = regions[region];
            if (values.Count == 0)
                throw new ArgumentException($"VR分区{regionName}没有测量点，请检查中心和半径。");
            result.RegionPointCounts[regionName] = values.Count;
            AddMetric(result, config, regionName, "Min", values.Min(), correction);
            AddMetric(result, config, regionName, "Max", values.Max(), correction);
            AddMetric(result, config, regionName, "Average", values.Average(), correction);
        }
        return result;
    }

    private static MTFItem[]? TryOrderNumberedPoints(IReadOnlyList<MTFItem> source)
    {
        MTFItem[]? ordered = null;
        foreach (MTFItem point in source)
        {
            ReadOnlySpan<char> name = point.name.AsSpan();
            if (name.Length < 3 || !name.StartsWith("P_", StringComparison.Ordinal) || name[2] == '0')
                return null;

            ReadOnlySpan<char> digits = name[2..];
            if (digits.ContainsAnyExceptInRange('0', '9')
                || !int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out int number)
                || number > source.Count)
                return null;

            ordered ??= new MTFItem[source.Count];
            if (ordered[number - 1] != null)
                return null;
            ordered[number - 1] = point;
        }
        return ordered;
    }

    private static void AddMetric(VRMtfPartitionTestResult result, VRMtfPartitionProcessConfig config, string region, string statistic, double rawValue, MtfRecipeCorrection correction)
    {
        string name = $"Region_{region}_{statistic}";
        RecipeBase recipe = config.RecipeConfig.GetRecipe(name);
        double value = correction.Apply(rawValue, recipe, name);
        result.Items.Add(new ObjectiveTestItem
        {
            Name = name,
            Value = value,
            TestValue = value.ToString(config.ShowConfig),
            Unit = config.Unit,
            LowLimit = correction.ToRatio(recipe.Min),
            UpLimit = correction.ToRatio(recipe.Max)
        });
    }
}
