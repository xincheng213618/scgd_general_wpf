#pragma warning disable CA1863
using ColorVision.Common.Utilities;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using Labels = ColorVision.Database.Properties.Resources;
using static ColorVision.Database.GenericQueryConditionSupport;

namespace ColorVision.Database;

/// <summary>Optional presentation hints. Supply entity property names using nameof. Only queryable fields are eligible.</summary>
public sealed class GenericQueryViewOptions
{
    public string? Title { get; init; }
    public string? DateField { get; init; }
    public IReadOnlyList<string> QuickFields { get; init; } = [];
    public IReadOnlyList<string> PreviewFields { get; init; } = [];
}

internal sealed class GenericQueryView
{
    private readonly Dictionary<string, PropertyInfo> _fields;
    internal PropertyInfo? DateField { get; }
    internal IReadOnlyList<PropertyInfo> QuickFields { get; }
    internal IReadOnlyList<PropertyInfo> PreviewFields { get; }

    internal GenericQueryView(GenericQueryBase query, GenericQueryViewOptions options)
    {
        _fields = query.PropertyInfos.ToDictionary(item => item.Value.Name, item => item.Value);
        var dateFields = options.DateField == null ? new[] { "CreateTime", "CreateDate", "SendTime", "MessageTime" } : [options.DateField];
        DateField = Resolve(dateFields).FirstOrDefault(p => p.PropertyType == typeof(DateTime) || p.PropertyType == typeof(DateTime?));
        string[] defaults = ["SN", "BatchId", "DeviceCode", "MsgID", "EventName", "Code", "Name", "Model", "LuminousFlux", "Id"];
        QuickFields = Resolve(options.QuickFields.Count > 0 ? options.QuickFields : defaults).Where(p => p != DateField).Take(2).ToArray();
        // No automatic traversal of payloads, lazy JSON properties or arbitrary string columns.
        string[] preview = ["Id", .. QuickFields.Select(p => p.Name), "Model", "ResultCode", "FlowStatus", "LuminousFlux", DateField?.Name ?? ""];
        PreviewFields = Resolve(options.PreviewFields.Count > 0 ? options.PreviewFields : preview).ToArray();
    }

    private IEnumerable<PropertyInfo> Resolve(IEnumerable<string> names) =>
        names.Distinct(StringComparer.Ordinal).Select(name => _fields.GetValueOrDefault(name)).OfType<PropertyInfo>();

    internal IEnumerable<QueryCondition> Restore(GenericQuerySessionState state)
    {
        foreach (var saved in state.Conditions)
            if (_fields.TryGetValue(saved.PropertyName, out var property))
                yield return new QueryCondition
                {
                    Property = property, Operator = saved.Operator, InputText = saved.InputText, Value = saved.Value
                };
    }

    internal string Describe(GenericQuerySessionState state)
    {
        var filters = Restore(state).Select(condition =>
        {
            var property = condition.Property!;
            if (condition.Value is QueryDateRange range) return DescribeDate(range);
            var comparison = GetOperatorOptions(property.PropertyType).First(op => op.Value == condition.Operator);
            return $"{GetDisplayName(property)} {comparison.DisplayName} {FormatValue(condition.Value ?? condition.InputText)}";
        });
        var order = state.OrderByType == SqlSugar.OrderByType.Desc ? Labels.DB_IdDescending : Labels.DB_IdAscending;
        return $"{string.Join(" · ", filters.DefaultIfEmpty(Labels.DB_NoFilters))}    {order} · {state.Count}";
    }

    private static string DescribeDate(QueryDateRange range) => range.Preset switch
    {
        QueryDatePreset.Today => Labels.DB_Today,
        QueryDatePreset.Yesterday => Labels.DB_Yesterday,
        QueryDatePreset.LastSevenDays => Labels.DB_LastSevenDays,
        QueryDatePreset.Custom => $"{range.Start:d} – {range.End:d}",
        _ => Labels.DB_AllTime
    };

    internal static string FormatValue(object? value)
    {
        var text = value switch
        {
            bool flag => flag ? Labels.DB_BooleanTrue : Labels.DB_BooleanFalse,
            Enum item => item.ToDescription(),
            DateTime date => date.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.CurrentCulture),
            _ => Convert.ToString(value, CultureInfo.CurrentCulture) ?? string.Empty
        };
        if (text.Length > 100) text = string.Concat(text.AsSpan(0, 99), "…");
        return text.ReplaceLineEndings(" ");
    }
}
