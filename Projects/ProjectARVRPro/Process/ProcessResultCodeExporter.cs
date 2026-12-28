using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using ProjectARVRPro.Process.MTF;
using System.Text;

namespace ProjectARVRPro.Process;

/// <summary>从标准回包的 Json.NET 契约生成独立的接收端类型，不包含界面基类和本地快照。</summary>
internal static partial class ProcessResultCodeExporter
{
    private static readonly DefaultContractResolver Contracts = new();

    internal static string Generate(IProcess process)
    {
        if (process is CustomMTFProcess custom)
            return GenerateCustomMtf([custom.Config]);

        var outputs = ProcessResultOutputs.Get(process);
        if (outputs.Count == 0)
            throw new InvalidOperationException(DisplayText.Get(ProcessTypeCatalog.IsBlankProcess(process)
                ? "空流程没有可导出的业务结果。" : "当前处理类型暂不支持导出解析。"));

        bool observable = outputs.Any(o => o.PropertyName is nameof(ObjectiveTestResult.DynamicTestResults) or nameof(ObjectiveTestResult.DynamicPoixyuvDatas));
        var code = BeginCode(process.GetType().Name, observable);
        AppendExample(code, outputs);
        var types = new List<Type>();
        AppendClass(code, typeof(ObjectiveTestResult), ResultProperties(outputs.Select(o => o.PropertyName).Distinct()), types);
        return CompleteCode(code, types);
    }

    private static StringBuilder BeginCode(string processName, bool observable = false)
    {
        var code = new StringBuilder();
        code.AppendLine("// ProjectARVRResult 标准嵌套回包 · C# 9+ · NuGet: Newtonsoft.Json")
            .AppendLine("#nullable enable")
            .AppendLine("using Newtonsoft.Json;")
            .AppendLine("using System.Collections.Generic;");
        if (observable)
            code.AppendLine("using System.Collections.ObjectModel;");
        return code.AppendLine().AppendLine($"namespace ArvrResults.{processName}").AppendLine("{")
            .AppendLine("    // json 为完整回包。先核对 SerialNumber，再检查 Code 和总判定。")
            .AppendLine("    // var reply = ProjectARVRResult.Parse(json);")
            .AppendLine("    // var data = reply.Data;")
            .AppendLine("    // bool passed = reply.Code == 0 && data?.TotalResult == true;");
    }

    private static IEnumerable<JsonProperty> ResultProperties(IEnumerable<string> outputNames)
    {
        var root = (JsonObjectContract)Contracts.ResolveContract(typeof(ObjectiveTestResult));
        var names = outputNames.Concat(
            [nameof(ObjectiveTestResult.TotalResult), nameof(ObjectiveTestResult.TotalResultString), nameof(ObjectiveTestResult.Msg)]);
        return names.Select(name => root.Properties.First(p => p.UnderlyingName == name));
    }

    private static string CompleteCode(StringBuilder code, List<Type> types, bool ignoreMetadata = false)
    {
        // 按首次引用顺序展开字典值、列表元素和嵌套对象，每个类型只声明一次。
        for (int i = 0; i < types.Count; i++)
        {
            var contract = (JsonObjectContract)Contracts.ResolveContract(types[i]);
            AppendClass(code, types[i], contract.Properties, types);
        }

        // 自定义画面名可以是 $id、$ref 等，接收时将它们作为普通属性。
        string settings = ignoreMetadata ? ", new JsonSerializerSettings { MetadataPropertyHandling = MetadataPropertyHandling.Ignore }" : "";
        code.AppendLine($$"""
                public class ProjectARVRResult
                {
                    public string? EventName { get; set; }
                    public string? SerialNumber { get; set; }
                    public int? Code { get; set; }
                    public string? Msg { get; set; }
                    public ObjectiveTestResult? Data { get; set; }

                    public static ProjectARVRResult Parse(string json)
                    {
                        var reply = JsonConvert.DeserializeObject<ProjectARVRResult>(json{{settings}});
                        if (reply?.EventName != "ProjectARVRResult" || reply.Data == null)
                            throw new JsonSerializationException("缺少 ProjectARVRResult 回包或 Data。");
                        return reply;
                    }
                }
            }
            """);
        return code.ToString();
    }

    private static void AppendExample(StringBuilder code, IReadOnlyList<ProcessResultOutput> outputs)
    {
        for (int i = 0; i < outputs.Count; i++)
        {
            var output = outputs[i];
            string suffix = outputs.Count == 1 ? "" : (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            string variable = "result" + suffix;
            if (output.Key == null)
            {
                code.AppendLine($"    // var {variable} = data?.{output.PropertyName};");
                continue;
            }

            code.AppendLine($"    // var map{suffix} = data?.{output.PropertyName};")
                .AppendLine($"    // var {variable} = map{suffix} != null && map{suffix}.TryGetValue({JsonConvert.ToString(output.Key)}, out var value{suffix}) ? value{suffix} : null;");
            if (output.PropertyName == nameof(ObjectiveTestResult.LuminanceChromaticityTestResults))
            {
                code.AppendLine($"    // var center = {variable}?.CenterLuminance;")
                    .AppendLine("    // double? nit = center is { MeasurementUnavailable: false } ? center.Value : null;");
            }
            if (output.PropertyName == nameof(ObjectiveTestResult.TrailingWidthTestResults))
            {
                code.AppendLine($"    // var max = {variable}?.MaxTrailingWidth;")
                    .AppendLine("    // double? maxPx = max is { MeasurementUnavailable: false } ? max.Value : null;")
                    .AppendLine($"    // foreach (var point in {variable}?.Points ?? new List<TrailingWidthPointResult>())")
                    .AppendLine("    // {")
                    .AppendLine("    //     int number = point.Point;")
                    .AppendLine("    //     double? topPx = point.Top is { MeasurementUnavailable: false } ? point.Top.Value : null;")
                    .AppendLine("    //     double? topLimit = point.Top?.UpLimit;")
                    .AppendLine("    //     bool? topPassed = point.Top?.TestResult;")
                    .AppendLine("    //     double? bottomPx = point.Bottom is { MeasurementUnavailable: false } ? point.Bottom.Value : null;")
                    .AppendLine("    //     double? leftPx = point.Left is { MeasurementUnavailable: false } ? point.Left.Value : null;")
                    .AppendLine("    //     double? rightPx = point.Right is { MeasurementUnavailable: false } ? point.Right.Value : null;")
                    .AppendLine("    // }");
            }
        }
        code.AppendLine();
    }

    private static void AppendClass(StringBuilder code, Type type, IEnumerable<JsonProperty> properties, List<Type> types)
    {
        code.AppendLine($"    public class {type.Name}").AppendLine("    {");
        foreach (var property in properties.Where(p => p.Readable && !p.Ignored))
        {
            var memberType = property.PropertyType!;
            string name = type == typeof(ObjectiveTestResult) && property.UnderlyingName == nameof(ObjectiveTestResult.CustomMTFTestResults)
                ? "CustomMTFResults" : TypeName(memberType, types);
            bool initialize = memberType.IsGenericType && !memberType.IsValueType && property.NullValueHandling != NullValueHandling.Ignore;
            // 缺测时保留 null，避免构造一个看似测量值为 0 的 ObjectiveTestItem。
            if (!initialize && !memberType.IsValueType) name += "?";
            var options = new List<string>();
            if (property.PropertyName != property.UnderlyingName) options.Add(JsonConvert.ToString(property.PropertyName));
            if (property.NullValueHandling == NullValueHandling.Ignore) options.Add("NullValueHandling = NullValueHandling.Ignore");
            if (property.DefaultValueHandling == DefaultValueHandling.Ignore) options.Add("DefaultValueHandling = DefaultValueHandling.Ignore");
            if (options.Count > 0) code.AppendLine($"        [JsonProperty({string.Join(", ", options)})]");
            code.Append($"        public {name} {property.UnderlyingName} {{ get; set; }}")
                .AppendLine(initialize ? " = new();" : "");
        }
        code.AppendLine("    }").AppendLine();
    }

    private static string TypeName(Type type, List<Type> types)
    {
        if (type == typeof(string)) return "string";
        if (type == typeof(double)) return "double";
        if (type == typeof(int)) return "int";
        if (type == typeof(bool)) return "bool";
        if (Nullable.GetUnderlyingType(type) is { } valueType) return TypeName(valueType, types) + "?";
        if (type.IsArray) return TypeName(type.GetElementType()!, types) + "[]";
        if (type.IsGenericType)
        {
            var arguments = type.GetGenericArguments().Select(t => TypeName(t, types));
            return $"{type.Name.Split('`')[0]}<{string.Join(", ", arguments)}>";
        }
        if (!types.Contains(type)) types.Add(type);
        return type.Name;
    }
}
