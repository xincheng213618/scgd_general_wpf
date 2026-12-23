using ProjectARVRPro.Process.KeyedResults;
using System.Globalization;

namespace ProjectARVRPro.Process.MTF.MTF048;

public sealed record Mtf048Minimum(string Point, double Value);

/// <summary>两组数组均按 P1～P9 排列。未标定的点没有波导值，九点不全时不报告该方向的波导最小值。</summary>
public sealed record Mtf048AxisResult(string OutputKey, double[] Module, double?[] Waveguide,
    Mtf048Minimum ModuleMin, Mtf048Minimum? WaveguideMin);

/// <summary>同一轮独立条纹测量的汇总。保留原有逐点判定和输出 Key，最小值只用于报告。</summary>
public sealed record Mtf048Result
{
    public Mtf048AxisResult? H { get; init; }
    public Mtf048AxisResult? V { get; init; }
    public Mtf048Minimum? ModuleMin { get; init; }
    public Mtf048Minimum? WaveguideMin { get; init; }

    private bool MultipleOutputs { get; init; }

    internal Mtf048Result WithAxis(bool horizontal, string key, Mtf048AxisResult? measurement)
    {
        var previous = horizontal ? H : V;
        bool otherKey = previous != null && !KeyedTestResultDictionary.IsKey(previous.OutputKey, key);
        // Retrying one key replaces its result. Multiple images of one axis cannot be paired by order alone.
        bool multiple = MultipleOutputs || otherKey;
        if (otherKey && measurement == null) measurement = previous;
        var h = horizontal ? measurement : H;
        var v = horizontal ? V : measurement;
        bool paired = !multiple && h != null && v != null && !KeyedTestResultDictionary.IsKey(h.OutputKey, v.OutputKey);
        return new()
        {
            H = h, V = v, MultipleOutputs = multiple,
            ModuleMin = paired ? Lower(h!.ModuleMin, v!.ModuleMin) : null,
            WaveguideMin = paired ? Lower(h!.WaveguideMin, v!.WaveguideMin) : null,
        };
    }

    private static Mtf048Minimum? Lower(Mtf048Minimum? h, Mtf048Minimum? v) =>
        h == null || v == null ? null : h.Value <= v.Value ? h : v;

    internal IEnumerable<ObjectiveTestCsvRow> GetRows(bool includeOverall = true)
    {
        // Keep the existing nine judged rows unchanged for uncalibrated and partial legacy recipes.
        foreach (var (axis, data) in new[] { ("MTFH", H), ("MTFV", V) })
        {
            if (data is not { Module.Length: 9, Waveguide.Length: 9, ModuleMin: not null, WaveguideMin: not null } ||
                data.Waveguide.Any(value => !value.HasValue)) continue;
            for (int i = 0; i < data.Module.Length; i++)
            {
                yield return Row(data.OutputKey, $"{axis}{i + 1}_Module", Format(data.Module[i]));
                yield return Row(data.OutputKey, $"{axis}{i + 1}_Waveguide", Format(data.Waveguide[i]!.Value));
            }
            foreach (var row in Minima(data.OutputKey, axis + "_", data.ModuleMin, data.WaveguideMin))
                yield return row;
        }
        if (includeOverall && ModuleMin != null && WaveguideMin != null)
            foreach (var row in Minima("MTF048", "", ModuleMin, WaveguideMin))
                yield return row;
    }

    private static IEnumerable<ObjectiveTestCsvRow> Minima(string screen, string prefix, Mtf048Minimum module, Mtf048Minimum waveguide)
    {
        yield return Row(screen, prefix + "ModuleMin", Format(module.Value));
        yield return Row(screen, prefix + "ModuleMinPoint", module.Point);
        yield return Row(screen, prefix + "WaveguideMin", Format(waveguide.Value));
        yield return Row(screen, prefix + "WaveguideMinPoint", waveguide.Point);
    }

    private static string Format(double value) => value.ToString("R", CultureInfo.InvariantCulture);
    private static ObjectiveTestCsvRow Row(string screen, string name, string value) => new(screen, name, value, value, "", "", "", "");
}
