using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ProjectARVRPro.Process;
using System.IO;

namespace ProjectARVRPro
{
    public static class ObjectiveTestItemCollector
    {
        public static IReadOnlyList<ObjectiveTestItem> CollectFromJson(string? json)
        {
            if (string.IsNullOrWhiteSpace(json))
                return Array.Empty<ObjectiveTestItem>();

            // Every display row requires the exact Name property. An escape can spell Name without the literal text.
            if (!json.Contains("Name", StringComparison.Ordinal) && !json.Contains('\\') && IsCompleteContainer(json))
                return Array.Empty<ObjectiveTestItem>();

            var items = new List<ObjectiveTestItem>();
            CollectToken(JToken.Parse(json), items);
            return items;
        }

        private static bool IsCompleteContainer(string json)
        {
            using var reader = new JsonTextReader(new StringReader(json));
            try
            {
                if (!reader.Read() || reader.TokenType is not (JsonToken.StartObject or JsonToken.StartArray))
                    return false;

                reader.Skip();
                if (reader.Depth != 0 || reader.TokenType is not (JsonToken.EndObject or JsonToken.EndArray))
                    return false;

                // Validate trailing content just as JToken.Parse does.
                while (reader.Read()) { }
                return true;
            }
            catch (JsonException)
            {
                // Let the usual parser report invalid input.
                return false;
            }
        }

        private static void CollectToken(JToken token, ICollection<ObjectiveTestItem> items)
        {
            if (token is JArray array)
            {
                foreach (var child in array)
                    CollectToken(child, items);
                return;
            }

            if (token is not JObject obj)
                return;

            if (obj.ContainsKey("Name") && obj.ContainsKey("Value"))
            {
                try
                {
                    var testItem = ReadCanonicalItem(obj) ?? obj.ToObject<ObjectiveTestItem>();
                    if (testItem != null)
                    {
                        items.Add(testItem);
                        return;
                    }
                }
                catch
                {
                    // A malformed lookalike should not hide valid nested result items.
                }
            }

            if (obj.ContainsKey("Name") && obj.ContainsKey("Y"))
            {
                try
                {
                    var poiData = obj.ToObject<PoixyuvData>();
                    if (poiData != null)
                    {
                        AddPoiItems(poiData, items);
                        return;
                    }
                }
                catch
                {
                    // Continue into child objects when this is not a valid POI record.
                }
            }

            foreach (var property in obj.Properties())
                CollectToken(property.Value, items);
        }

        private static ObjectiveTestItem? ReadCanonicalItem(JObject obj)
        {
            // The generated row has exactly these properties. Leave coercion, aliases and host settings to Newtonsoft.
            if (obj.Count != 7 || JsonConvert.DefaultSettings != null
                || obj[nameof(ObjectiveTestItem.Name)] is not JValue { Value: string name }
                || obj[nameof(ObjectiveTestItem.Value)] is not JValue { Value: double value }
                || obj[nameof(ObjectiveTestItem.LowLimit)] is not JValue { Value: double lowLimit }
                || obj[nameof(ObjectiveTestItem.UpLimit)] is not JValue { Value: double upLimit }
                || obj[nameof(ObjectiveTestItem.TestValue)] is not JValue { Value: string or null } testValue
                || obj[nameof(ObjectiveTestItem.Unit)] is not JValue { Value: string or null } unit
                || obj[nameof(ObjectiveTestItem.TestResult)] is not JValue { Value: bool })
            {
                return null;
            }

            return new ObjectiveTestItem
            {
                Name = name,
                Value = value,
                LowLimit = lowLimit,
                UpLimit = upLimit,
                TestValue = (string)testValue.Value!,
                Unit = (string)unit.Value!,
            };
        }

        private static void AddPoiItems(PoixyuvData poiData, ICollection<ObjectiveTestItem> items)
        {
            AddPoiItem(items, $"{poiData.Name}(Lv)", poiData.Y, "cd/m2");
            AddPoiItem(items, $"{poiData.Name}(Cx)", poiData.x);
            AddPoiItem(items, $"{poiData.Name}(Cy)", poiData.y);
            AddPoiItem(items, $"{poiData.Name}(u')", poiData.u);
            AddPoiItem(items, $"{poiData.Name}(v')", poiData.v);
        }

        private static void AddPoiItem(ICollection<ObjectiveTestItem> items, string name, double value, string unit = "")
        {
            items.Add(new ObjectiveTestItem
            {
                Name = name,
                Value = value,
                TestValue = value.ToString("F4"),
                Unit = unit,
                LowLimit = 0,
                UpLimit = 0,
            });
        }
    }
}
