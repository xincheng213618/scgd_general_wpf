using Newtonsoft.Json;
using ProjectARVRPro.Process.MTF;
using System.Globalization;
using System.Text;

namespace ProjectARVRPro.Process;

internal static partial class ProcessResultCodeExporter
{
    private sealed record MtfMember(string Key, string Name, string TypeName);

    internal static string GenerateCustomMtf(IEnumerable<CustomMTFConfig> configs)
    {
        var screens = new List<MtfMember>();
        var screenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var screenNames = new HashSet<string>(StringComparer.Ordinal) { "CustomMTFResults" };
        var layouts = new Dictionary<string, MtfMember[]>(StringComparer.Ordinal);
        foreach (var config in configs)
        {
            config.Validate();
            if (!screenKeys.Add(config.OutputKey))
                throw new InvalidOperationException($"画面 Key “{config.OutputKey}”重复，请分别命名。");

            string className = config.ResultClassName;
            if (className is "CustomMTFResults" or "ProjectARVRResult" or nameof(ObjectiveTestResult) or nameof(ObjectiveTestItem)
                or "JsonConvert" or "JsonSerializationException" or "JsonProperty" or "JsonPropertyAttribute"
                or "DefaultValueHandling" or "NullValueHandling" or "JsonSerializerSettings" or "MetadataPropertyHandling")
                throw new InvalidOperationException($"结果类名“{className}”与解析代码中的类型重名，请更换类名。");

            string[] keys = config.GetMetricKeys().ToArray();
            if (layouts.TryGetValue(className, out var existing))
            {
                // 同一组字段的显示顺序、源点名和限值可以不同。
                if (!keys.ToHashSet(StringComparer.Ordinal).SetEquals(existing.Select(m => m.Key)))
                    throw new InvalidOperationException($"结果类“{className}”对应不同的 MTF 字段，请为不同布局指定不同的结果类名。");
            }
            else
            {
                var names = new HashSet<string>(StringComparer.Ordinal) { className };
                layouts.Add(className, keys.Select(key => CreateMember(key, nameof(ObjectiveTestItem), names)).ToArray());
            }
            screens.Add(CreateMember(config.OutputKey, className, screenNames));
        }
        if (screens.Count == 0)
            throw new InvalidOperationException("没有可导出的自定义 MTF 画面。");

        var code = BeginCode(nameof(CustomMTFProcess));
        const string property = nameof(ObjectiveTestResult.CustomMTFTestResults);
        for (int i = 0; i < screens.Count; i++)
        {
            var screen = screens[i];
            string firstMetric = layouts[screen.TypeName][0].Name;
            string suffix = screens.Count == 1 ? "" : (i + 1).ToString(CultureInfo.InvariantCulture);
            code.AppendLine($"    // var item{suffix} = data?.{property}?.{screen.Name}?.{firstMetric};")
                .AppendLine($"    // double? mtf{suffix} = item{suffix} is {{ MeasurementUnavailable: false }} ? item{suffix}.Value : null;");
        }
        code.AppendLine();
        var types = new List<Type> { typeof(ObjectiveTestItem) };
        AppendClass(code, typeof(ObjectiveTestResult), ResultProperties([property]), types);
        AppendMtfClass(code, "CustomMTFResults", screens);
        foreach (var (className, members) in layouts)
            AppendMtfClass(code, className, members);
        return CompleteCode(code, types, ignoreMetadata: true);
    }

    private static MtfMember CreateMember(string key, string typeName, HashSet<string> names)
    {
        // 只调整 C# 属性名。JsonProperty 仍读取原始 Key，例如“左眼-1”和“左眼.1”。
        string stem = new(key.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());
        if (char.IsDigit(stem[0]) || stem.StartsWith("get_", StringComparison.Ordinal) || stem.StartsWith("set_", StringComparison.Ordinal))
            stem = "_" + stem;
        string name = stem;
        for (int i = 2; !names.Add(name); i++)
            name = stem + "_" + i.ToString(CultureInfo.InvariantCulture);
        // C# 关键字均以小写字母或双下划线开头。
        if (char.IsAsciiLetterLower(name[0]) || name.StartsWith("__", StringComparison.Ordinal))
            name = "@" + name;
        return new(key, name, typeName);
    }

    private static void AppendMtfClass(StringBuilder code, string className, IEnumerable<MtfMember> members)
    {
        code.AppendLine($"    public class {className}").AppendLine("    {");
        foreach (var member in members)
        {
            if (member.Name != member.Key)
                code.AppendLine($"        [JsonProperty({JsonConvert.ToString(member.Key)})]");
            code.AppendLine($"        public {member.TypeName}? {member.Name} {{ get; set; }}");
        }
        code.AppendLine("    }").AppendLine();
    }
}
