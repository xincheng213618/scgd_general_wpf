using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.IO;
using System.Linq;

namespace ColorVision.Engine.Backup;

internal static class BackupJson
{
    internal static T Read<T>(string path) where T : JContainer
    {
        using var stream = File.OpenRead(path);
        if (stream.Length is <= 0 or > WorkstationArchive.MaxSettingsBytes)
            throw new InvalidDataException($"配置文件为空或过大：{Path.GetFileName(path)}");
        using var input = new StreamReader(stream);
        return Parse<T>(input);
    }

    internal static JObject ParseObject(string json)
    {
        using var input = new StringReader(json);
        return Parse<JObject>(input);
    }

    private static T Parse<T>(TextReader input) where T : JContainer
    {
        using var reader = new JsonTextReader(input) { DateParseHandling = DateParseHandling.None, MaxDepth = 64 };
        if (JToken.ReadFrom(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error }) is not T data ||
            reader.Read() || data.DescendantsAndSelf().Any(t => t switch
            {
                JObject o => o.Properties().Any(p => p.Name.StartsWith('$')) ||
                    o.Properties().Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != o.Count,
                JValue { Value: double number } => !double.IsFinite(number),
                _ => t.Type is JTokenType.Constructor or JTokenType.Undefined
            }))
            throw new InvalidDataException("配置包含无效数据、重复属性或类型元数据。");
        return data;
    }

    internal static JsonSerializer Serializer() => JsonSerializer.Create(new JsonSerializerSettings
    {
        TypeNameHandling = TypeNameHandling.None,
        MissingMemberHandling = MissingMemberHandling.Error,
        DateParseHandling = DateParseHandling.None
    });
}
