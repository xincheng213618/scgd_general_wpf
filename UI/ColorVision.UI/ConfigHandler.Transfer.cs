using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.IO;
using System.Reflection;

namespace ColorVision.UI;

public partial class ConfigHandler
{
    /// <summary>
    /// A module declares the portable fields of its own sections. Only local types can
    /// supply the mapping. Files never supply CLR types, section aliases or save paths.
    /// </summary>
    public sealed class SectionTransfer(ConfigHandler owner)
    {
        private readonly Dictionary<Type, (JObject Values, bool ReplaceSection)> changes = new();
        public bool HasChanges => changes.Count != 0;

        public JObject Capture(IReadOnlyDictionary<Type, string[]> fields, IReadOnlyCollection<Type> ambiguousShortNames,
            out IReadOnlyList<string> unresolved)
        {
            var skipped = new List<string>();
            unresolved = skipped;
            string path = Path.GetFullPath(owner.ConfigFilePath);
            JObject saved;
            using (ConfigFileStore.AcquireLock(path))
                saved = ConfigFileStore.ReadForMerge(path, owner.jsonObject);
            var result = new JObject();
            var serializer = JsonSerializer.Create(owner.JsonSerializerSettings);
            foreach (var (type, names) in fields)
            {
                CheckType(type);
                var selected = new JObject();
                owner.Configs.TryGetValue(type, out var live);
                // A short name can belong to a project that isn't installed on this machine.
                // Only use an unambiguous saved section or a typed object already active in A.
                if (live == null && ambiguousShortNames.Contains(type) &&
                    ConfigSectionNames.GetReadCandidates(type).FirstOrDefault(saved.ContainsKey) == type.Name)
                {
                    skipped.Add(type.Name);
                    continue;
                }
                var current = live == null ? ReadSection(saved, type) : null;
                foreach (string name in names)
                {
                    PropertyInfo field = GetField(type, name);
                    if (live != null)
                    {
                        object? value = field.GetValue(live);
                        selected.Add(name, value == null ? JValue.CreateNull() : JToken.FromObject(value, serializer));
                    }
                    else if (current!.TryGetValue(name, out var stored))
                        selected.Add(name, stored.DeepClone());
                }
                if (selected.HasValues) result.Add(ConfigSectionNames.GetSectionName(type), selected);
            }
            return result;
        }

        /// <summary>Validate registered fields and return their local, typed representation for packaging.</summary>
        public JObject Stage(JObject settings, IReadOnlyDictionary<Type, string[]> fields)
        {
            var sections = fields.Keys.ToDictionary(ConfigSectionNames.GetSectionName, StringComparer.Ordinal);
            var serializer = JsonSerializer.Create(owner.JsonSerializerSettings);
            var canonical = new JObject();
            foreach (var section in settings.Properties())
            {
                if (!sections.TryGetValue(section.Name, out var type) || section.Value is not JObject values ||
                    !values.HasValues || changes.ContainsKey(type))
                    throw new InvalidDataException($"设置节不受支持或重复：{section.Name}");
                CheckType(type);
                var patch = new JObject();
                foreach (var field in values.Properties())
                {
                    if (!fields[type].Contains(field.Name, StringComparer.Ordinal))
                        throw new InvalidDataException($"不允许恢复设置 {section.Name}.{field.Name}。");
                    Type fieldType = GetField(type, field.Name).PropertyType;
                    object? value = field.Value.ToObject(fieldType, serializer);
                    if ((value is Enum enumValue && !Enum.IsDefined(enumValue.GetType(), enumValue)) ||
                        (value is double number && !double.IsFinite(number)) ||
                        (value is float single && !float.IsFinite(single)) ||
                        (value == null && fieldType != typeof(string) && Nullable.GetUnderlyingType(fieldType) == null))
                        throw new InvalidDataException($"设置值无效：{section.Name}.{field.Name}");
                    patch.Add(field.Name, value == null ? JValue.CreateNull() : JToken.FromObject(value, serializer));
                }
                changes.Add(type, (patch, false));
                canonical.Add(section.Name, patch);
            }
            return canonical;
        }

        /// <summary>
        /// Replace a complete section owned by this provider, including its old storage names.
        /// Only the supplied snapshot contributes values. Never serialize the destination instance.
        /// </summary>
        public void StageReplacement(IConfig replacement)
        {
            Type type = replacement.GetType();
            CheckType(type);
            var snapshot = new JObject();
            SaveConfig(snapshot, type, replacement, JsonSerializer.Create(owner.JsonSerializerSettings));
            changes.Add(type, (ReadSection(snapshot, type), true));
        }

        // Check the destination before any provider (especially SQL) starts writing.
        // The commit still reads the latest file to preserve concurrent unrelated saves.
        public void ValidateTarget()
        {
            if (!HasChanges) return;
            string path = Path.GetFullPath(owner.ConfigFilePath);
            var live = CaptureLiveSections();
            using var fileLock = ConfigFileStore.AcquireLock(path);
            _ = BuildSnapshot(path, live);
        }

        private JObject CaptureLiveSections()
        {
            // Preserve machine-specific fields only in sections shared with portable settings.
            var live = new JObject();
            var serializer = JsonSerializer.Create(owner.JsonSerializerSettings);
            foreach (var (type, change) in changes)
                if (!change.ReplaceSection && owner.Configs.TryGetValue(type, out var config))
                    SaveConfig(live, type, config, serializer);

            return live;
        }

        private static void WriteReplacement(JObject destination, Type type, JObject values)
        {
            string key = ConfigSectionNames.GetSectionName(type);
            foreach (var alias in ConfigSectionNames.GetReadCandidates(type))
                if (alias != key) destination.Remove(alias);
            destination[key] = values.DeepClone();
        }

        private JObject BuildSnapshot(string path, JObject live)
        {
            JObject saved = ConfigFileStore.ReadForMerge(path, owner.jsonObject);
            foreach (var (type, change) in changes)
            {
                string key = ConfigSectionNames.GetSectionName(type);
                if (change.ReplaceSection)
                {
                    WriteReplacement(saved, type, change.Values);
                    continue;
                }
                var section = (JObject)ReadSection(saved, type).DeepClone();
                if (live[key] is JObject current)
                    foreach (var field in current.Properties()) section[field.Name] = field.Value.DeepClone();
                foreach (var field in change.Values.Properties()) section[field.Name] = field.Value.DeepClone();
                saved[key] = section;
            }
            return saved;
        }

        public void Commit()
        {
            if (!HasChanges) return;
            string path = Path.GetFullPath(owner.ConfigFilePath);
            var live = CaptureLiveSections();
            owner.BeginSaveTransaction();
            bool committed = false;
            try
            {
                using var fileLock = ConfigFileStore.AcquireLock(path);
                JObject saved = BuildSnapshot(path, live);
                ConfigFileStore.Write(path, saved);
                committed = true;
                // Do not leave stale instances in the exit-time auto-save snapshot.
                // Modules absent from the package retain their current instances.
                foreach (var (type, change) in changes)
                {
                    string key = ConfigSectionNames.GetSectionName(type);
                    if (change.ReplaceSection)
                        WriteReplacement(owner.jsonObject, type, change.Values);
                    else
                        owner.jsonObject[key] = saved[key]!.DeepClone();
                    owner.Configs.TryRemove(type, out _);
                }
                var verified = ConfigFileStore.ReadForMerge(path);
                foreach (var (type, change) in changes)
                {
                    var result = ReadSection(verified, type);
                    if (change.ReplaceSection && !JToken.DeepEquals(result, change.Values))
                        throw new InvalidDataException($"设置已写入，但回读检查未通过：{type.Name}");
                    if (!change.ReplaceSection)
                        foreach (var field in change.Values.Properties())
                            if (!JToken.DeepEquals(result[field.Name], field.Value))
                                throw new InvalidDataException($"设置已写入，但回读检查未通过：{type.Name}.{field.Name}");
                }
            }
            finally
            {
                owner.EndSaveTransaction(committed);
            }
        }

        private static void CheckType(Type type)
        {
            if (!typeof(IConfig).IsAssignableFrom(type) || typeof(IConfigSecure).IsAssignableFrom(type))
                throw new InvalidOperationException($"该配置不允许跨工位恢复：{type.FullName}");
        }

        private static PropertyInfo GetField(Type type, string name)
        {
            var property = type.GetProperty(name, BindingFlags.Instance | BindingFlags.Public);
            if (property?.GetMethod?.IsPublic != true || property.SetMethod?.IsPublic != true ||
                property.IsDefined(typeof(JsonIgnoreAttribute)))
                throw new InvalidOperationException($"无法备份设置 {type.Name}.{name}。");
            return property;
        }

        private static JObject ReadSection(JObject data, Type type)
        {
            string? key = ConfigSectionNames.GetReadCandidates(type).FirstOrDefault(data.ContainsKey);
            if (key == null) return new JObject();
            return data[key] as JObject ?? throw new InvalidDataException($"设置节 {key} 无法读取。");
        }
    }
}
