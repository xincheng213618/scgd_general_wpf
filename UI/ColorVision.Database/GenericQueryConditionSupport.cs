#pragma warning disable CA1863
using ColorVision.Common.Utilities;
using ColorVision.Database.Properties;
using SqlSugar;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Linq;
using System.Reflection;

namespace ColorVision.Database
{
    internal sealed record QueryOperatorOption(QueryOperator Value, string DisplayName);
    internal sealed record QueryValueOption(object? Value, string DisplayName);

    internal enum QueryDatePreset { All, Today, Yesterday, LastSevenDays, Custom }

    internal sealed record QueryDateRange(QueryDatePreset Preset, DateTime? Start = null, DateTime? End = null)
    {
        internal (DateTime? Start, DateTime? End) Resolve(DateTime today) => Preset switch
        {
            QueryDatePreset.Today => (today, today),
            QueryDatePreset.Yesterday => (today.AddDays(-1), today.AddDays(-1)),
            QueryDatePreset.LastSevenDays => (today.AddDays(-6), today),
            QueryDatePreset.Custom => (Start?.Date, End?.Date),
            _ => (null, null)
        };
    }

    internal sealed class QueryInputException(QueryCondition condition, string message) : FormatException(message)
    {
        internal QueryCondition Condition { get; } = condition;
    }

    internal static class GenericQueryConditionSupport
    {
        private static readonly Type[] NumericTypes =
        [
            typeof(byte),
            typeof(sbyte),
            typeof(short),
            typeof(ushort),
            typeof(int),
            typeof(uint),
            typeof(long),
            typeof(ulong),
            typeof(float),
            typeof(double),
            typeof(decimal)
        ];

        public static IReadOnlyList<KeyValuePair<string, PropertyInfo>> GetQueryableProperties(Type entityType)
        {
            return entityType.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(IsQueryableProperty)
                .Select(property => new KeyValuePair<string, PropertyInfo>(GetDisplayName(property), property))
                .OrderBy(item => GetPropertyPriority(item.Value.Name))
                .ThenBy(item => item.Key, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }

        public static string GetDisplayName(PropertyInfo property)
        {
            var display = property.GetCustomAttribute<DisplayAttribute>();
            if (display != null)
            {
                try
                {
                    var name = display.GetName();
                    if (!string.IsNullOrWhiteSpace(name))
                        return name;
                }
                catch (InvalidOperationException)
                {
                    // Fall through to the next available metadata source.
                }
            }

            var displayName = property.GetCustomAttribute<DisplayNameAttribute>()?.DisplayName;
            if (!string.IsNullOrWhiteSpace(displayName))
                return displayName;

            return property.Name switch
            {
                "Id" => Resources.DB_FieldId,
                "Name" => Resources.DB_FieldName,
                "Code" => Resources.DB_FieldCode,
                "Model" => Resources.DB_FieldModel,
                "Result" => Resources.DB_FieldResult,
                "FlowStatus" => Resources.DB_FieldFlowStatus,
                "CreateTime" or "CreateDate" => Resources.DB_FieldCreateTime,
                "UpdateTime" => Resources.DB_FieldUpdateTime,
                "FileName" => Resources.DB_FieldFileName,
                "Msg" => Resources.DB_FieldMessage,
                "ZIndex" or "Zindex" => Resources.DB_FieldZIndex,
                "DeviceCode" => Resources.DB_FieldDeviceCode,
                "ResultCode" => Resources.DB_FieldResultCode,
                "TName" => Resources.DB_FieldTemplateName,
                "MsgID" => Resources.DB_FieldMessageId,
                "SendTime" => Resources.DB_FieldSendTime,
                "ReciveTime" => Resources.DB_FieldReceiveTime,
                "MessageTime" => Resources.DB_FieldMessageTime,
                "Direction" => Resources.DB_FieldDirection,
                "MsgRecordState" => Resources.DB_FieldState,
                "EventName" => Resources.DB_FieldEventName,
                "SendTopic" => Resources.DB_FieldSendTopic,
                "ResponseCode" => Resources.DB_FieldResponseCode,
                "ContentPreview" => Resources.DB_FieldContentPreview,
                "LuminousFlux" => Resources.DB_FieldLuminousFlux,
                "TotalTime" => Resources.DB_FieldTotalTime,
                "NDPort" => Resources.DB_FieldNdPort,
                "BatchId" => Resources.DB_FieldBatchId,
                "TestType" => Resources.DB_FieldTestType,
                "RunTime" => Resources.DB_FieldRunTime,
                _ => property.Name
            };
        }

        public static string GetColumnName(PropertyInfo property)
        {
            var sugarColumn = property.GetCustomAttribute<SugarColumn>();
            return string.IsNullOrWhiteSpace(sugarColumn?.ColumnName) ? property.Name : sugarColumn.ColumnName;
        }

        internal static QueryCondition CreateCondition(PropertyInfo property) => new()
        {
            Property = property,
            Operator = GetOperatorOptions(property.PropertyType)[0].Value
        };

        internal static bool MatchesField(KeyValuePair<string, PropertyInfo> field, string search)
        {
            search = search.Trim();
            return field.Key.Contains(search, StringComparison.CurrentCultureIgnoreCase)
                || field.Value.Name.Contains(search, StringComparison.OrdinalIgnoreCase)
                || GetColumnName(field.Value).Contains(search, StringComparison.OrdinalIgnoreCase);
        }

        internal readonly record struct CapturedCondition(string Column, QueryOperator Operator, object Value);

        internal static IReadOnlyList<CapturedCondition> CaptureConditions(IEnumerable<QueryCondition> conditions)
        {
            var captured = new List<CapturedCondition>();
            DateTime today = DateTime.Today;
            foreach (var condition in conditions)
            {
                if (condition.Property == null)
                {
                    if (string.IsNullOrWhiteSpace(condition.FieldInputText)) continue;
                    throw new QueryInputException(condition, Resources.DB_SelectFilterField);
                }
                if (!HasConditionValue(condition)) continue;

                if (!TryGetConditionValue(condition, out var value, out var error))
                    throw new QueryInputException(condition, error);

                string column = GetColumnName(condition.Property);
                var propertyType = Nullable.GetUnderlyingType(condition.Property.PropertyType) ?? condition.Property.PropertyType;
                if (propertyType == typeof(DateTime) && (condition.Operator == QueryOperator.OnDay || value is QueryDateRange))
                {
                    DateTime? day = (value as DateTime?)?.Date;
                    var (start, end) = value is QueryDateRange range ? range.Resolve(today) : (day, day);
                    if (start == null || end == null || end < start)
                        throw new QueryInputException(condition, Resources.DB_InvalidDateRange);
                    // Use exclusive next-day boundaries so fractional seconds are included, without wrapping the indexed column.
                    captured.Add(new(column, QueryOperator.GreaterOrEqual, start.Value));
                    if (end.Value < DateTime.MaxValue.Date)
                        captured.Add(new(column, QueryOperator.Less, end.Value.AddDays(1)));
                    continue;
                }
                if (propertyType.IsEnum)
                    value = Convert.ToInt32(value, CultureInfo.InvariantCulture);
                else if (condition.Operator == QueryOperator.Like)
                    value = $"%{value}%";
                captured.Add(new(column, condition.Operator, value!));
            }
            return captured;
        }

        internal static ISugarQueryable<T> ApplyCapturedConditions<T>(ISugarQueryable<T> query, IReadOnlyList<CapturedCondition> conditions)
        {
            for (int i = 0; i < conditions.Count; i++)
            {
                var (column, comparison, value) = conditions[i];
                string parameter = $"queryValue{i}";
                var parameters = new Dictionary<string, object> { [parameter] = value };
                string predicate = $"{column} {comparison.ToDescription()} @{parameter}";
                // SqlSugar stores SQLite timestamps both with and without a fractional part.
                // All zero-padded representations of midnight sort before even the first tick.
                if (value is DateTime date && date.TimeOfDay == TimeSpan.Zero && query.Context.CurrentConnectionConfig.DbType == DbType.Sqlite)
                {
                    string midnight = date.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                    string padded = midnight + ".0000000";
                    parameters[parameter] = comparison is QueryOperator.Greater or QueryOperator.LessOrEqual ? padded : midnight;
                    if (comparison is QueryOperator.Equal or QueryOperator.NotEqual)
                    {
                        parameters[parameter + "End"] = padded;
                        string op = comparison == QueryOperator.Equal ? "BETWEEN" : "NOT BETWEEN";
                        predicate = $"({column} {op} @{parameter} AND @{parameter}End)";
                    }
                }
                query = query.Where(predicate, parameters);
            }
            return query;
        }

        internal static bool HasConditionValue(QueryCondition condition)
        {
            if (condition.Property == null)
                return false;
            var propertyType = Nullable.GetUnderlyingType(condition.Property.PropertyType) ?? condition.Property.PropertyType;
            return propertyType.IsEnum || propertyType == typeof(bool) || propertyType == typeof(DateTime)
                ? condition.Value != null
                : !string.IsNullOrWhiteSpace(condition.InputText);
        }

        internal static bool TryGetConditionValue(QueryCondition condition, out object? value, out string error)
        {
            if (condition.Property == null)
            {
                value = null;
                error = Resources.DB_SelectFilterField;
                return false;
            }
            var propertyType = Nullable.GetUnderlyingType(condition.Property.PropertyType) ?? condition.Property.PropertyType;
            var displayName = GetDisplayName(condition.Property);

            if (propertyType == typeof(string))
            {
                value = condition.InputText?.Trim();
                if (string.IsNullOrWhiteSpace((string?)value))
                {
                    error = string.Format(Resources.DB_FilterValueRequired, displayName);
                    return false;
                }

                error = string.Empty;
                return true;
            }

            if (propertyType.IsEnum || propertyType == typeof(bool) || propertyType == typeof(DateTime))
            {
                value = condition.Value;
                if (value == null)
                {
                    error = string.Format(Resources.DB_FilterValueRequired, displayName);
                    return false;
                }

                error = string.Empty;
                return true;
            }

            var input = condition.InputText?.Trim();
            if (string.IsNullOrWhiteSpace(input))
            {
                value = null;
                error = string.Format(Resources.DB_FilterValueRequired, displayName);
                return false;
            }

            try
            {
                var converter = TypeDescriptor.GetConverter(propertyType);
                value = converter.ConvertFromString(null, CultureInfo.CurrentCulture, input);
                error = string.Empty;
                return value != null;
            }
            catch (Exception ex) when (ex is ArgumentException or FormatException or NotSupportedException or OverflowException)
            {
                value = null;
                error = string.Format(Resources.DB_FilterValueInvalid, displayName, input);
                return false;
            }
        }

        internal static IReadOnlyList<QueryOperatorOption> GetOperatorOptions(Type type)
        {
            var propertyType = Nullable.GetUnderlyingType(type) ?? type;
            if (propertyType == typeof(string))
            {
                return
                [
                    new(QueryOperator.Like, Resources.DB_OperatorContains),
                    new(QueryOperator.Equal, Resources.DB_OperatorEqual),
                    new(QueryOperator.NotEqual, Resources.DB_OperatorNotEqual)
                ];
            }

            if (propertyType.IsEnum || propertyType == typeof(bool))
            {
                return
                [
                    new(QueryOperator.Equal, Resources.DB_OperatorEqual),
                    new(QueryOperator.NotEqual, Resources.DB_OperatorNotEqual)
                ];
            }

            var options = new List<QueryOperatorOption>();
            if (propertyType == typeof(DateTime))
                options.Add(new(QueryOperator.OnDay, Resources.DB_OperatorOnDay));
            options.AddRange([
                new(QueryOperator.Equal, propertyType == typeof(DateTime) ? Resources.DB_OperatorAtMidnight : Resources.DB_OperatorEqual),
                new(QueryOperator.NotEqual, Resources.DB_OperatorNotEqual),
                new(QueryOperator.Greater, Resources.DB_OperatorGreater),
                new(QueryOperator.GreaterOrEqual, Resources.DB_OperatorGreaterOrEqual),
                new(QueryOperator.Less, Resources.DB_OperatorLess),
                new(QueryOperator.LessOrEqual, Resources.DB_OperatorLessOrEqual)
            ]);
            return options;
        }

        private static bool IsQueryableProperty(PropertyInfo property)
        {
            if (!property.CanRead || property.GetIndexParameters().Length != 0)
                return false;

            var sugarColumn = property.GetCustomAttribute<SugarColumn>();
            if (sugarColumn?.IsIgnore == true)
                return false;

            if (property.GetCustomAttribute<BrowsableAttribute>()?.Browsable == false)
                return false;

            var propertyType = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
            return propertyType == typeof(string)
                || propertyType == typeof(bool)
                || propertyType == typeof(DateTime)
                || propertyType == typeof(Guid)
                || propertyType.IsEnum
                || NumericTypes.Contains(propertyType);
        }

        private static int GetPropertyPriority(string propertyName)
        {
            return propertyName switch
            {
                "SN" => 0,
                "BatchId" => 1,
                "DeviceCode" or "MsgID" or "Code" => 2,
                "Name" => 2,
                "Model" => 3,
                "Result" => 4,
                "FlowStatus" => 5,
                "CreateTime" or "CreateDate" or "SendTime" or "MessageTime" => 6,
                "UpdateTime" => 7,
                "Id" => 8,
                _ => 100
            };
        }
    }
}
