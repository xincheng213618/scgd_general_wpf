using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;

namespace ColorVision.Engine.Services.Devices.Spectrum.Dao;

internal static class SpectrumStoredJson
{
    internal static float[]? ReadSamples(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        if (JsonConvert.DefaultSettings != null) return Read<float[]>(json);

        // Older ORM rows wrap the array in a JSON string. Unwrap only the string
        // so the numeric reader below does not allocate a JToken for every sample.
        while (json.AsSpan().TrimStart()[0] == '"')
        {
            var wrapper = JToken.Parse(json);
            if (wrapper.Type != JTokenType.String) return wrapper.ToObject<float[]>();
            json = wrapper.Value<string>();
            if (string.IsNullOrWhiteSpace(json)) return null;
        }
        if (json.AsSpan().TrimStart()[0] != '[') return Read<float[]>(json);

        using var text = new StringReader(json);
        using var reader = new JsonTextReader(text);
        reader.Read(); // The first non-whitespace character is '['.
        List<float> samples = [];
        while (reader.Read())
        {
            switch (reader.TokenType)
            {
                case JsonToken.Integer when reader.Value is long integer:
                    // Preserve the double intermediate used by Json.NET for floating-point array elements.
                    samples.Add((float)(double)integer);
                    break;
                case JsonToken.Float when reader.Value is double number:
                    samples.Add((float)number);
                    break;
                case JsonToken.Comment:
                    break;
                case JsonToken.EndArray:
                    while (reader.Read()) { } // Validate trailing content as JToken.Parse does.
                    return samples.ToArray();
                default:
                    return Read<float[]>(json);
            }
        }

        // Use the original reader error for an unfinished array.
        return Read<float[]>(json);
    }

    // String-valued JSON columns were historically serialized again by the ORM.
    // Accept those existing rows without changing the stored spectrum or rewriting the database.
    internal static T? Read<T>(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return default;
        JToken token = JToken.Parse(json);
        while (token.Type == JTokenType.String)
        {
            string? nested = token.Value<string>();
            if (string.IsNullOrWhiteSpace(nested)) return default;
            token = JToken.Parse(nested);
        }
        return token.Type == JTokenType.Null ? default : token.ToObject<T>();
    }
}
