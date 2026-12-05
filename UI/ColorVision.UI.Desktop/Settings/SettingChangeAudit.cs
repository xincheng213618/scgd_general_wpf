using ColorVision.Common.MVVM;
using log4net;
using log4net.Core;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.ComponentModel;
using System.Reflection;

namespace ColorVision.UI.Desktop.Settings;

internal sealed class SettingChangeAudit
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(SettingChangeAudit));
    private readonly Dictionary<(object Source, PropertyInfo Property), JToken> _initialValues = new();

    public static SettingChangeAudit Capture(IEnumerable<SettingEntry> entries)
    {
        var audit = new SettingChangeAudit();
        foreach (SettingEntry entry in entries)
        {
            if (entry.Metadata.Source is not { } source) continue;

            if (entry.PropertyInfo is { } property)
                audit.CaptureValue(source, property);
            else if (entry.Metadata.Type == ConfigSettingType.Class && source is ViewModelBase)
            {
                foreach (PropertyInfo classProperty in SettingRowFactory.GetEditableProperties(source))
                    audit.CaptureValue(source, classProperty);
            }
            else if (entry.Metadata.Type == ConfigSettingType.TabItem && source is IConfig)
            {
                foreach (PropertyInfo pageProperty in PropertyEditorHelper.GetEditableProperties(source.GetType()))
                    audit.CaptureValue(source, pageProperty);
            }
        }
        return audit;
    }

    public void LogChanges()
    {
        if (!Log.IsInfoEnabled) return;

        JArray changes = GetChanges();
        if (changes.Count == 0) return;

        var entry = new JObject
        {
            ["Event"] = "SettingsChanged",
            ["Changes"] = changes
        };
        Log.Info(entry.ToString(Formatting.None));
    }

    internal JArray GetChanges()
    {
        var changes = new JArray();
        foreach (var (key, before) in _initialValues)
        {
            var (source, property) = key;
            JToken? after = ReadValue(source, property);
            if (after == null || JToken.DeepEquals(before, after)) continue;

            changes.Add(new JObject
            {
                ["Setting"] = $"{source.GetType().FullName}.{property.Name}",
                ["PreviousValue"] = ForLog(source, property, before),
                ["Value"] = ForLog(source, property, after)
            });
        }
        return changes;
    }

    private void CaptureValue(object source, PropertyInfo property)
    {
        if (!property.CanRead || !property.CanWrite || property.GetIndexParameters().Length != 0
            || property.GetCustomAttribute<ReadOnlyAttribute>()?.IsReadOnly == true)
            return;

        var key = (source, property);
        if (!_initialValues.ContainsKey(key) && ReadValue(source, property) is { } value)
            _initialValues.Add(key, value);
    }

    private static JToken? ReadValue(object source, PropertyInfo property)
    {
        try
        {
            return property.GetValue(source) switch
            {
                null => JValue.CreateNull(),
                Level level => new JValue(level.Name),
                Enum value => new JValue(value.ToString()),
                object value => JToken.FromObject(value)
            };
        }
        catch (Exception ex)
        {
            Log.Debug($"Cannot snapshot setting {source.GetType().FullName}.{property.Name} ({ex.GetType().Name}).");
            return null;
        }
    }

    private static JToken ForLog(object source, PropertyInfo property, JToken value)
    {
        // Free text and structured values can contain credentials regardless of the property name.
        Type type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
        bool sensitive = source is IConfigSecure || CopilotBusinessContextBuilder.IsSensitivePropertyName(property.Name);
        if (sensitive || value.Type is not (JTokenType.Null or JTokenType.Boolean or JTokenType.Integer or JTokenType.Float)
            && !type.IsEnum && type != typeof(Level))
            return new JValue("[REDACTED]");

        return value.DeepClone();
    }
}
