using CsvHelper;
using CsvHelper.Configuration;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace ColorVision.Engine.FlowProcessing.Editor;

internal static class IvRepeatCsv
{
    internal static (double[] Sources, double[] Limits) Read(TextReader reader)
    {
        if (reader.Peek() == '\uFEFF') reader.Read();
        var configuration = new CsvConfiguration(CultureInfo.InvariantCulture) { ExceptionMessagesContainRawData = false };
        using var csv = new CsvReader(reader, configuration, leaveOpen: true);
        var sources = new List<double>();
        var limits = new List<double>();

        try
        {
            if (!csv.Read())
                throw new InvalidDataException(EngineLocalization.Get("IV CSV 缺少表头，需包含 No、SrcValue 和 LimitValue 列。"));

            csv.ReadHeader();
            var header = csv.HeaderRecord!;
            int numberColumn = Array.IndexOf(header, "No");
            int sourceColumn = Array.IndexOf(header, "SrcValue");
            int limitColumn = Array.IndexOf(header, "LimitValue");
            if (numberColumn < 0 || sourceColumn < 0 || limitColumn < 0)
                throw new InvalidDataException(EngineLocalization.Get("IV CSV 缺少必需列，需包含 No、SrcValue 和 LimitValue。"));
            if (Array.LastIndexOf(header, "No") != numberColumn || Array.LastIndexOf(header, "SrcValue") != sourceColumn
                || Array.LastIndexOf(header, "LimitValue") != limitColumn)
                throw new InvalidDataException(EngineLocalization.Get("IV CSV 的 No、SrcValue 和 LimitValue 列不能重复。"));

            while (csv.Read())
            {
                int row = csv.Parser.RawRow;
                if (sources.Count == RepeatRegionEditSession.MaximumEditableRounds)
                    throw new InvalidDataException(EngineLocalization.Format($"IV CSV 第 {row} 行超过最多 {RepeatRegionEditSession.MaximumEditableRounds} 轮的限制。"));

                string[] fields = csv.Parser.Record!;
                if (fields.Length <= Math.Max(numberColumn, Math.Max(sourceColumn, limitColumn)))
                    throw new InvalidDataException(EngineLocalization.Format($"IV CSV 第 {row} 行缺少必需字段。"));
                if (!int.TryParse(fields[numberColumn], NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                    throw new InvalidDataException(EngineLocalization.Format($"IV CSV 第 {row} 行的 No 必须是整数。"));

                double source = ReadFiniteValue(fields[sourceColumn], row, "SrcValue");
                double limit = ReadFiniteValue(fields[limitColumn], row, "LimitValue");
                sources.Add(source);
                limits.Add(limit);
            }
        }
        catch (CsvHelperException)
        {
            throw new InvalidDataException(EngineLocalization.Format($"IV CSV 第 {csv.Parser.RawRow} 行的格式无效。"));
        }

        if (sources.Count == 0)
            throw new InvalidDataException(EngineLocalization.Get("IV CSV 至少需要一行数据。"));
        return (sources.ToArray(), limits.ToArray());
    }

    private static double ReadFiniteValue(string field, int row, string name)
    {
        if (!double.TryParse(field, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) || !double.IsFinite(value))
            throw new InvalidDataException(EngineLocalization.Format($"IV CSV 第 {row} 行的 {name} 必须是有限数值。"));
        return value;
    }
}
