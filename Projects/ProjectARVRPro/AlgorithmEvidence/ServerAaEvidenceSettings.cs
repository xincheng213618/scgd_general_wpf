using ColorVision.Engine.Templates.Jsons.AAFindPoints;
using System.IO;
using System.Text.Json;

namespace ProjectARVRPro.AlgorithmEvidence;

internal sealed record AaEvidenceParameters(string Name, string Json);

internal static class ServerAaEvidenceSettings
{
    internal static IReadOnlyList<AaEvidenceParameters> ReadParameters()
    {
        // Use the provider-maintained schema default, explicitly labelled as a reference.
        var assembly = typeof(TemplateAAFindPoints).Assembly;
        string resource = assembly.GetManifestResourceNames().First(name => name.Replace('\\', '/') == "Templates/Jsons/AAFindPoints/FindLightArea.schema.json");
        using Stream schema = assembly.GetManifestResourceStream(resource)
            ?? throw new FileNotFoundException("AA 参数定义缺失，请修复主程序安装。");
        using JsonDocument document = JsonDocument.Parse(schema);
        List<AaEvidenceParameters> choices = [new(DisplayText.Get("AA 参考参数（非历史参数）"), document.RootElement.GetProperty("default").GetRawText())];
        choices.AddRange(TemplateAAFindPoints.Params.Select(template => new AaEvidenceParameters(DisplayText.Format($"当前模板 · {template.Key}"), template.Value.JsonValue)));
        return choices;
    }
}
