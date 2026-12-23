using cvColorVision;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ColorVision.Engine.Services.Devices.Camera.Local;

internal sealed record VidRangeFocusParameters(double StartMeters = 4, double EndMeters = -4,
    double CoarseDiopters = 0.1, double FineDiopters = 0.02, EvaFunc Evaluation = EvaFunc.Variance,
    double MinimumScore = 0, double FitTolerancePercent = 1, int TimeoutMs = 200000, bool Fast = false)
{
    internal void Validate()
    {
        if (!double.IsFinite(StartMeters * 1000) || !double.IsFinite(EndMeters * 1000) ||
            !double.IsFinite(1 / StartMeters - 1 / EndMeters) || StartMeters == EndMeters)
            throw new ArgumentException(EngineLocalization.Get("VidRange_InvalidEndpoints"));
        if (!double.IsFinite(CoarseDiopters) || !(CoarseDiopters > FineDiopters && FineDiopters > 0))
            throw new ArgumentException(EngineLocalization.Get("VidRange_InvalidSteps"));
        if (!Enum.IsDefined(Evaluation) || !double.IsFinite(MinimumScore) || MinimumScore < 0 || TimeoutMs <= 0)
            throw new ArgumentException(EngineLocalization.Get("VidRange_InvalidSettings"));
        if (FitTolerancePercent is not (>= 0 and <= 100))
            throw new ArgumentException(EngineLocalization.Get("Focus_Edit_InvalidFitTolerance"));
    }
}

// Built once per run from the active motor's travel and calibration. No template, device focus or history lookup.
internal sealed record VidRangeFocusPlan : LocalFocusSettings
{
    internal VidRangeFocusParameters Parameters { get; }
    internal JObject Mapping { get; }
    internal string VidFile { get; }
    internal int[] Coarse { get; }
    private readonly int[] grid;

    private VidRangeFocusPlan(VidRangeFocusParameters parameters, JObject mapping, string file, int[] coarse, int[] grid)
        : base(parameters.Evaluation, grid[0], grid[^1], parameters.TimeoutMs)
    {
        Parameters = parameters;
        Mapping = mapping;
        VidFile = file;
        Coarse = coarse;
        this.grid = grid;
    }

    internal override void Validate() => Parameters.Validate();

    internal int[] FineWindow(int coarsePeak)
    {
        int index = Array.BinarySearch(Coarse, coarsePeak);
        int first = Array.BinarySearch(grid, Coarse[Math.Max(0, index - 1)]);
        int last = Array.BinarySearch(grid, Coarse[Math.Min(Coarse.Length - 1, index + 1)]);
        return grid[first..(last + 1)];
    }

    internal static VidRangeFocusPlan Create(VidRangeFocusParameters parameters, LocalMotorSettings motor, JObject? mapping = null)
    {
        parameters.Validate();
        if (!motor.Enabled || !motor.UseVid || string.IsNullOrWhiteSpace(motor.VidFile))
            throw new InvalidOperationException(EngineLocalization.Get("CameraPanel_VidMoveDisabled"));
        if (!LocalMotorSettings.IsValidTravel(motor.Controller, motor.Minimum, motor.Maximum))
            throw new InvalidOperationException(EngineLocalization.Get("FocusAnalysis_InvalidTravel"));
        mapping ??= LocalCameraMotorSession.ReadVidMapping(motor)!;
        int split = VidMappingCoefficients.SegmentRange(mapping, motor.Minimum).Maximum;
        int Endpoint(double meters)
        {
            int? left = VidMappingCoefficients.FindFirstPosition(mapping, meters * 1000, motor.Minimum, Math.Min(split, motor.Maximum));
            int? right = split < motor.Maximum
                ? VidMappingCoefficients.FindFirstPosition(mapping, meters * 1000, split + 1, motor.Maximum) : null;
            if (left.HasValue && right.HasValue) throw InvalidMap();
            return left ?? right ?? throw new InvalidOperationException(string.Format(
                EngineLocalization.Get("VidRange_Unreachable"), meters, motor.Minimum, motor.Maximum));
        }

        int a = Endpoint(parameters.StartMeters), b = Endpoint(parameters.EndMeters);
        int min = Math.Min(a, b), max = Math.Max(a, b);
        if (min == max) throw InvalidMap();
        var first = VidMappingCoefficients.At(mapping, min);
        var last = VidMappingCoefficients.At(mapping, max);
        // D(p) is continuous through an optical infinity. A zero-distance pole inside a branch is inadmissible.
        double Power(int p)
        {
            var c = p <= split ? first : last;
            double divisor = c.B * p + c.C;
            double result = 1000 * divisor / (p + c.A + c.D * divisor);
            return double.IsFinite(result) ? result : throw InvalidMap();
        }
        double start = Power(min), end = Power(max);
        int direction = Math.Sign(end - start);
        if (direction == 0) throw InvalidMap();
        void CheckBranch(int lo, int hi, VidMappingCoefficients c)
        {
            double Denominator(int p) => p + c.A + c.D * (c.B * p + c.C);
            if (Math.Sign(Denominator(lo)) != Math.Sign(Denominator(hi)) ||
                (lo < hi && Math.Sign(Power(hi) - Power(lo)) != direction)) throw InvalidMap();
        }
        CheckBranch(min, Math.Min(split, max), first);
        if (split < max)
        {
            CheckBranch(split + 1, max, last);
            if ((Power(split + 1) - Power(split)) * direction < 0) throw InvalidMap();
        }

        // Search in integer motor coordinates, including across a gap between calibrated branches.
        int Nearest(double target)
        {
            int lo = min, hi = max;
            while (hi - (long)lo > 1)
            {
                int mid = (int)(lo + ((long)hi - lo) / 2);
                if ((Power(mid) - target) * direction < 0) lo = mid;
                else hi = mid;
            }
            // An exact optical pole cannot produce a finite VID for the panel or the drive readback.
            if (Power(lo) == 0 && lo > min) lo--;
            if (Power(hi) == 0 && hi < max) hi++;
            return Math.Abs(Power(lo) - target) <= Math.Abs(Power(hi) - target) ? lo : hi;
        }

        double span = Math.Abs(1 / parameters.StartMeters - 1 / parameters.EndMeters);
        double intervals = Math.Max(2, Math.Ceiling(span / parameters.CoarseDiopters - 1e-10));
        double subdivisions = Math.Max(2, Math.Ceiling(span / intervals / parameters.FineDiopters - 1e-10));
        if (intervals * subdivisions > 4096)
            throw new ArgumentException(EngineLocalization.Get("VidRange_TooMany"));
        int count = (int)(intervals * subdivisions);
        var coarse = new SortedSet<int> { min, max };
        var grid = new SortedSet<int> { min, max };
        for (int i = 1; i < count; i++)
        {
            int point = Nearest(start + (end - start) * i / count);
            grid.Add(point);
            if (i % (int)subdivisions == 0) coarse.Add(point);
        }
        if (grid.Count < 5 || coarse.Count < 3 || grid.Any(p => Power(p) == 0)) throw InvalidMap();
        return new(parameters, mapping, motor.VidFile, coarse.ToArray(), grid.ToArray());
    }

    private static InvalidOperationException InvalidMap() => new(EngineLocalization.Get("VidRange_InvalidMapping"));
}
