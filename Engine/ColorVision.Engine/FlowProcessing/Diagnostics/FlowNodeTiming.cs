using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace ColorVision.Engine.FlowProcessing.Diagnostics;

/// <summary>Per-execution, in-memory stage log. Only the completion payload is persisted.</summary>
internal sealed class FlowNodeTiming
{
    internal class Context(FlowNodeTiming owner, int id)
    {
        internal FlowNodeTiming Owner { get; } = owner;
        internal int Id { get; } = id;
    }
    private static readonly AsyncLocal<Context?> Current = new();
    private readonly object sync = new();
    private readonly long started = Stopwatch.GetTimestamp();
    private readonly List<Stage> stages = new();
    private FlowNodeTimingSnapshot? snapshot;
    private int omitted;
    internal const int MaxStages = 256;

    internal IDisposable Activate()
    {
        var activation = new Activation(Current.Value);
        Current.Value = new(this, -1);
        return activation;
    }

    private sealed class Activation(Context? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }

    internal static Stage? Measure(string name) => AddStage(name, skipped: false);

    private static Stage? AddStage(string name, bool skipped)
    {
        Context? context = Current.Value;
        if (context == null) return null;
        FlowNodeTiming owner = context.Owner;
        lock (owner.sync)
        {
            if (owner.snapshot != null) return null;
            if (owner.stages.Count == MaxStages)
            {
                owner.omitted++;
                return null;
            }
            var stage = new Stage(context, owner.stages.Count, name, skipped);
            owner.stages.Add(stage);
            if (!skipped) Current.Value = stage;
            return stage;
        }
    }

    internal static T Run<T>(string name, Func<T> work)
    {
        using Stage? stage = Measure(name);
        try
        {
            T result = work();
            stage?.Complete();
            return result;
        }
        catch (OperationCanceledException) { stage?.Cancel(); throw; }
    }

    internal static void Run(string name, Action work)
    {
        using Stage? stage = Measure(name);
        try { work(); stage?.Complete(); }
        catch (OperationCanceledException) { stage?.Cancel(); throw; }
    }

    internal static void Skip(string name) => AddStage(name, skipped: true);

    internal FlowNodeTimingSnapshot Finish()
    {
        lock (sync)
        {
            long end = Stopwatch.GetTimestamp();
            return snapshot ??= new(1, "ms", Milliseconds(started, end), omitted,
                stages.Select(stage => stage.ToSnapshot(started, end)).ToArray());
        }
    }

    internal string SerializePayload(object? data)
    {
        FlowNodeTimingSnapshot timing = Finish();
        var payload = new StringBuilder(256);
        if (data == null)
        {
            payload.Append('{');
        }
        else
        {
            AppendJson(payload, data);
            int start = SkipWhitespace(payload, 0, payload.Length);
            int end = payload.Length;
            while (end > start && char.IsWhiteSpace(payload[end - 1]))
                end--;

            // Keep an object's original fields and preserve literal JSON from custom converters.
            if (end - start >= 2 && payload[start] == '{' && payload[end - 1] == '}')
            {
                bool hasMember = SkipWhitespace(payload, start + 1, end - 1) < end - 1;
                payload.Length = end - 1;
                if (start > 0)
                    payload.Remove(0, start);
                if (hasMember)
                    payload.Append(',');
            }
            else
            {
                payload.Insert(0, "{\"Data\":");
                payload.Append(',');
            }
        }

        payload.Append("\"Timing\":");
        AppendJson(payload, timing);
        return payload.Append('}').ToString();
    }

    private static int SkipWhitespace(StringBuilder value, int start, int end)
    {
        while (start < end && char.IsWhiteSpace(value[start]))
            start++;
        return start;
    }

    private static void AppendJson(StringBuilder output, object value)
    {
        JsonSerializer serializer = JsonSerializer.CreateDefault();
        serializer.Formatting = Formatting.None;
        using var text = new StringWriter(output, CultureInfo.InvariantCulture);
        using var writer = new JsonTextWriter(text) { Formatting = Formatting.None };
        serializer.Serialize(writer, value);
    }

    private static double Milliseconds(long start, long end) => Math.Round((end - start) * 1000d / Stopwatch.Frequency, 3);

    private static ulong? ReadThreadCpuTicks()
        => GetThreadTimes(GetCurrentThread(), out _, out _, out ulong kernel, out ulong user) ? kernel + user : null;

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetThreadTimes(IntPtr thread, out ulong creation, out ulong exit, out ulong kernel, out ulong user);

    internal sealed class Stage : Context, IDisposable
    {
        private readonly Context previous;
        private readonly string name;
        private readonly long start = Stopwatch.GetTimestamp();
        private readonly int threadId;
        private readonly ulong? threadCpuStart;
        private readonly long gcPauseStart;
        private long? end;
        private double? threadCpuMs;
        private double? processGcPauseMs;
        private string status = "Running";
        internal Stage(Context previous, int id, string name, bool skipped) : base(previous.Owner, id)
        {
            this.previous = previous;
            this.name = name;
            if (skipped)
            {
                end = start;
                status = "Skipped";
                threadCpuMs = 0;
                processGcPauseMs = 0;
            }
            else
            {
                threadId = Environment.CurrentManagedThreadId;
                threadCpuStart = ReadThreadCpuTicks();
                gcPauseStart = GC.GetTotalPauseDuration().Ticks;
            }
        }

        internal void Complete() => Stop("Completed");
        internal void Cancel() => Stop("Canceled");

        private void Stop(string state)
        {
            lock (Owner.sync)
            {
                if (end.HasValue || Owner.snapshot != null) return;
                ulong? cpuEnd = threadId == Environment.CurrentManagedThreadId ? ReadThreadCpuTicks() : null;
                threadCpuMs = cpuEnd.HasValue && threadCpuStart.HasValue && cpuEnd >= threadCpuStart
                    ? Math.Round((cpuEnd.Value - threadCpuStart.Value) / (double)TimeSpan.TicksPerMillisecond, 3) : null;
                processGcPauseMs = Math.Round(Math.Max(0, GC.GetTotalPauseDuration().Ticks - gcPauseStart) / (double)TimeSpan.TicksPerMillisecond, 3);
                end = Stopwatch.GetTimestamp();
                status = state;
            }
        }

        internal FlowNodeTimingStage ToSnapshot(long origin, long now) => new(Id, previous.Id < 0 ? null : previous.Id, name,
            Milliseconds(origin, start), Milliseconds(start, end ?? now), status)
        {
            ThreadCpuMs = threadCpuMs, ProcessGcPauseMs = processGcPauseMs
        };

        public void Dispose()
        {
            Stop("Failed"); // Leaving a stage without Complete preserves the failing boundary.
            Current.Value = previous;
        }
    }
}

internal sealed record FlowNodeTimingSnapshot(int Version, string Unit, double TotalMs, int OmittedStages, IReadOnlyList<FlowNodeTimingStage> Stages);
internal sealed record FlowNodeTimingStage(int Id, int? ParentId, string Name, double StartMs, double ElapsedMs, string Status)
{
    // Thread CPU excludes SDK worker threads. GC pause is process-wide and can overlap nested stages.
    public double? ThreadCpuMs { get; init; }
    public double? ProcessGcPauseMs { get; init; }
}
