using ColorVision.Engine.Services.Devices.SMU.Dao;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ColorVision.Engine.FlowProcessing.Monitoring;

internal sealed record LiveIvlPoint(string Series, DateTime Time, double? Voltage, double? Current, double? Luminance, bool IsScan = false);
internal sealed record LiveIvlSnapshot(int BatchId, string Name, FlowStatus Status, DateTime Start,
    IReadOnlyList<LiveIvlPoint> Points, int Unpaired, int Invalid, bool Truncated);

// This projection deliberately excludes images and full spectra from periodic reads.
internal sealed class LiveIvlOpticalRow
{
    public int Id { get; set; }
    public int? SmuId { get; set; }
    public string? Device { get; set; }
    public int? Node { get; set; }
    public string? Poi { get; set; }
    public string? Value { get; set; }
    public DateTime? Time { get; set; }
    public float? Voltage { get; set; }
    public float? Current { get; set; }
    public double? Luminance { get; set; }
}

internal static class LiveIvlData
{
    internal const int MaximumRows = 20000;

    internal static LiveIvlSnapshot Build(MeasureBatchModel batch, IReadOnlyList<SMUResultModel> measurements,
        IReadOnlyList<SmuScanModel> scans, IReadOnlyList<LiveIvlOpticalRow> camera,
        IReadOnlyList<LiveIvlOpticalRow> spectrum, bool truncated = false, bool smuTruncated = false)
    {
        // Omitted SMU rows can hide another source or a competing predecessor.
        var association = new SmuAssociation(batch.Id, measurements, allowLegacyFallback: !smuTruncated);
        var points = new List<LiveIvlPoint>();
        int invalid = 0, unpaired = 0;
        foreach (var p in association.Measurements)
        {
            double? voltage = Finite(p.VResult), current = Finite(p.IResult);
            if (voltage == null && current == null) { invalid++; continue; }
            points.Add(new(SmuSeries(p), p.CreateDate, voltage, current, null));
        }
        int scanBudget = MaximumRows;
        foreach (var scan in scans.Where(p => p.BatchId == batch.Id && p.ResultCode is null or 0).OrderByDescending(p => p.Id))
        {
            try
            {
                var voltages = SmuScanModel.ReadValues(scan.VResult);
                var currents = SmuScanModel.ReadValues(scan.IResult);
                int count = Math.Min(voltages.Length, currents.Length);
                if (voltages.Length != currents.Length) invalid++;
                truncated |= count > scanBudget;
                int start = Math.Max(0, count - scanBudget);
                scanBudget -= count - start;
                for (int i = start; i < count; i++)
                {
                    double? voltage = Finite(voltages[i]), current = Finite(currents[i] * 1000);
                    if (voltage == null && current == null) { invalid++; continue; }
                    // Scan payloads store A. There is no per-point clock: keep the actual completion time.
                    points.Add(new($"Scan {scan.DeviceCode}/{scan.ChannelType}/Z{scan.ZIndex} #{scan.Id}", scan.CreateDate,
                        voltage, current, null, true));
                }
            }
            catch (JsonException) { invalid++; }
        }
        AddOptical(camera, "Camera");
        AddOptical(spectrum, "Spectrum");
        return new(batch.Id, batch.Name ?? batch.Code ?? batch.Id.ToString(), batch.FlowStatus,
            batch.CreateDate ?? points.Select(p => p.Time).DefaultIfEmpty(DateTime.Now).Min(), points, unpaired, invalid, truncated || smuTruncated);

        void AddOptical(IReadOnlyList<LiveIvlOpticalRow> rows, string kind)
        {
            foreach (var row in rows.OrderBy(p => p.Time).ThenBy(p => p.Id))
            {
                double? luminance = Finite(row.Luminance);
                if (luminance == null || row.Time == null) { invalid++; continue; }
                var (voltage, current, match) = association.Resolve(row.SmuId, row.Voltage, row.Current, row.Time);
                if (voltage == null || current == null) unpaired++;
                string source = match == null ? string.Empty : $" / {SmuSeries(match)}";
                points.Add(new($"{kind} {row.Device}/Z{row.Node}{(row.Poi == null ? "" : " / " + row.Poi)}{source}",
                    row.Time.Value, voltage, current, luminance));
            }
        }
    }

    internal sealed class SmuAssociation
    {
        private readonly SMUResultModel[] measurements;
        private readonly Dictionary<int, SMUResultModel> byId;
        private readonly bool canInferLegacySource;

        internal SmuAssociation(int batchId, IEnumerable<SMUResultModel> measurements, bool allowLegacyFallback = true)
        {
            this.measurements = measurements.Where(p => p.BatchId == batchId && p.ResultCode is null or 0)
                .OrderBy(p => p.CreateDate).ThenBy(p => p.Id).ToArray();
            byId = this.measurements.ToDictionary(p => p.Id);
            canInferLegacySource = allowLegacyFallback && this.measurements.Select(SmuSeries).Distinct().Take(2).Count() == 1;
        }

        internal IReadOnlyList<SMUResultModel> Measurements => measurements;

        internal (double? Voltage, double? Current, SMUResultModel? Source) Resolve(
            int? smuId, float? storedVoltage, float? storedCurrent, DateTime? opticalTime)
        {
            SMUResultModel? match = null;
            if (smuId > 0) byId.TryGetValue(smuId.Value, out match);
            double? voltage = Finite(storedVoltage) ?? Finite(match?.VResult);
            double? current = Finite(storedCurrent) ?? Finite(match?.IResult);
            // Legacy records need one source and a unique preceding measurement.
            if ((smuId is null or <= 0) && voltage == null && current == null && canInferLegacySource && opticalTime is DateTime time)
            {
                int low = 0, high = measurements.Length;
                while (low < high)
                {
                    int mid = low + (high - low) / 2;
                    if (measurements[mid].CreateDate <= time) low = mid + 1; else high = mid;
                }
                int index = low - 1;
                if (index >= 0 && (index == 0 || measurements[index - 1].CreateDate != measurements[index].CreateDate))
                {
                    match = measurements[index];
                    voltage = Finite(match.VResult);
                    current = Finite(match.IResult);
                }
            }
            return (voltage, current, match);
        }
    }

    private static string SmuSeries(SMUResultModel p) => $"SMU {p.DeviceCode}/{p.ChannelType}/Z{p.ZIndex}";
    private static double? Finite(double? value) => value.HasValue && double.IsFinite(value.Value) ? value : null;
}
