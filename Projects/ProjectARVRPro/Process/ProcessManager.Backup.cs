using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.IO;
using System.Windows;
using ProjectARVRPro.PluginConfig;

namespace ProjectARVRPro.Process;

public partial class ProcessManager
{
    internal static bool HasWorkstationGroups => _instance != null || File.Exists(GroupPersistFilePath);

    internal static string? LegacyWorkstationIssue()
    {
        // Older installations shared both file names between projects. Inspect the owner
        // without starting this project or migrating the shared files during export.
        if ((File.Exists(LegacyGroupPersistFilePath) && IsArvrProGroupsFile(LegacyGroupPersistFilePath, [])) ||
            (File.Exists(LegacyPersistFilePath) && IsArvrProLegacyMetasFile(LegacyPersistFilePath, [])))
            return DisplayText.Get("检测到旧流程文件，请先在 ARVRPro 中确认并保存流程组。");
        return null;
    }

    internal static ProcessGroupsRoot? CaptureWorkstationGroups()
    {
        CheckBackupAvailability();
        if (_instance != null) return _instance.CreateProcessGroupsRoot();
        if (!File.Exists(GroupPersistFilePath))
        {
            if (LegacyWorkstationIssue() is { } issue) throw new InvalidDataException(issue);
            return null;
        }
        return ReadSavedWorkstationGroups();
    }

    private static ProcessGroupsRoot ReadSavedWorkstationGroups()
    {
        // Reading a saved project must not construct the manager, migrate old files or load a flow editor.
        using var reader = new JsonTextReader(File.OpenText(GroupPersistFilePath)) { DateParseHandling = DateParseHandling.None };
        var json = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
        if (reader.Read()) throw new InvalidDataException("ARVRPro 流程文件包含多余内容。");
        return ReadWorkstationGroups(json);
    }

    internal static ProcessGroupsRoot ReadWorkstationGroups(JObject json)
    {
        // The disk format has Json.NET type metadata. Only the project's known models and
        // recipe keys are materialized, never a CLR type specified by the incoming file.
        if (json[nameof(ProcessGroupsRoot.Version)]?.Value<int>() != 3)
            throw new InvalidDataException("不支持该 ARVRPro 流程版本，请先用兼容的 ARVRPro 打开并保存。");
        var serializer = JsonSerializer.Create(new JsonSerializerSettings
        {
            TypeNameHandling = TypeNameHandling.None,
            Converters = { new BackupRecipeReader() }
        });
        var root = json.ToObject<ProcessGroupsRoot>(serializer) ?? throw new InvalidDataException("ARVRPro 流程数据为空。");
        if (!ValidateImportedGroups(root, out var error)) throw new InvalidDataException(error);
        if (root.RecipeConfig == null || root.OpticalCalibrations == null || root.ResultParsers == null ||
            root.ActiveGroupIndex < 0 || root.ActiveGroupIndex >= root.Groups.Count ||
            root.Groups.Any(g => g == null || string.IsNullOrWhiteSpace(g.Name) || g.Metas == null) ||
            root.Groups.Select(g => g.Name.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != root.Groups.Count)
            throw new InvalidDataException("ARVRPro 流程组名称、顺序或当前组无效。");

        var processes = typeof(IProcess).Assembly.GetTypes()
            .Where(t => !t.IsAbstract && !t.ContainsGenericParameters && typeof(IProcess).IsAssignableFrom(t))
            .ToDictionary(t => t.FullName!, StringComparer.Ordinal);
        foreach (var meta in root.Groups.SelectMany(g => g.Metas).Concat(root.ResultParsers))
        {
            if (meta == null) throw new InvalidDataException("流程或解析项为空。");
            if (string.IsNullOrWhiteSpace(meta.ProcessTypeFullName)) continue;
            if (!processes.TryGetValue(meta.ProcessTypeFullName, out Type? process))
                throw new InvalidDataException($"缺少 ARVRPro 处理器：{meta.ProcessTypeFullName}");
            if (!string.IsNullOrWhiteSpace(meta.ConfigJson))
            {
                var config = JObject.Parse(meta.ConfigJson, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
                var configType = process.GetProperty("Config")?.PropertyType;
                if (configType != null) _ = config.ToObject(configType, serializer);
            }
        }
        return root;
    }

    internal static void CheckBackupAvailability()
    {
        if (ProjectWindowInstance.WindowInstance?.IsTestExecutionBusy == true ||
            Application.Current?.Windows.OfType<ProcessManagerWindow>().Any(w => w.IsVisible) == true)
            throw new InvalidOperationException(DisplayText.Get("请先结束 ARVRPro 测试，保存并关闭流程编辑器。"));
    }

    internal static void RestoreWorkstationGroups(ProcessGroupsRoot groups)
    {
        CheckBackupAvailability();
        if (_instance != null) _instance.ApplyImportedGroups(groups, groups.RecipeConfig);
        else WriteProcessGroups(groups);

        var saved = ReadSavedWorkstationGroups();
        if (saved.ActiveGroupIndex != groups.ActiveGroupIndex ||
            !saved.Groups.Select(g => (g.Name.Trim(), g.Metas.Count, g.OpticalCalibrationId, g.OpticalCalibrationEnabled))
                .SequenceEqual(groups.Groups.Select(g => (g.Name.Trim(), g.Metas.Count, g.OpticalCalibrationId, g.OpticalCalibrationEnabled))) ||
            !Steps(saved).SequenceEqual(Steps(groups)))
            throw new InvalidDataException("ARVRPro 已写入，但回读的流程组、活动组或步骤与备份不一致。");

        static IEnumerable<(string, string, string, bool)> Steps(ProcessGroupsRoot root) =>
            root.Groups.SelectMany(g => g.Metas).Concat(root.ResultParsers).Select(m => (m.Name, m.FlowTemplate, m.SocketCode, m.IsEnabled));
    }

    private sealed class BackupRecipeReader : JsonConverter<RecipeConfig>
    {
        public override RecipeConfig ReadJson(JsonReader reader, Type type, RecipeConfig? existingValue,
            bool hasExistingValue, JsonSerializer serializer)
        {
            var recipe = new RecipeConfig();
            if (reader.TokenType != JsonToken.StartObject) throw new InvalidDataException("ARVRPro 配方数据无效。");
            var data = JObject.Load(reader);
            if (data[nameof(RecipeConfig.Configs)] is not JObject configs)
                throw new InvalidDataException("ARVRPro 配方缺少配置列表。");
            var known = typeof(IRecipeConfig).Assembly.GetTypes()
                .Where(t => !t.IsAbstract && !t.ContainsGenericParameters && typeof(IRecipeConfig).IsAssignableFrom(t))
                .ToDictionary(t => t.FullName!, StringComparer.Ordinal);
            foreach (var property in configs.Properties())
            {
                if (property.Name == "$type") continue;
                string name = property.Name.Split(',')[0];
                if (!known.TryGetValue(name, out var recipeType) ||
                    property.Value.ToObject(recipeType, serializer) is not IRecipeConfig config ||
                    !recipe.Configs.TryAdd(recipeType, config))
                    throw new InvalidDataException($"无法确认 ARVRPro 配方类型：{name}");
            }
            return recipe;
        }

        public override bool CanWrite => false;
        public override void WriteJson(JsonWriter writer, RecipeConfig? value, JsonSerializer serializer) => throw new NotSupportedException();
    }
}
