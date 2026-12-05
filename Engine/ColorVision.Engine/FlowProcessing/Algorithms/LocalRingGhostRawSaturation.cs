using ColorVision.Algorithms;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.POI;
using ColorVision.ImageEditor.Algorithms;
using FlowEngineLib.Algorithm;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;

namespace ColorVision.Engine.FlowProcessing.Algorithms;

internal static class LocalRingGhostRawSaturation
{
    internal static unsafe AlgorithmResult Apply(AlgorithmResult result, LocalFlowFrameLease frame, CancellationToken token)
    {
        if (!frame.HasRaw) return result;
        if (frame.IsBufferFlipFailed(LocalFrameBufferKind.CvRaw))
            throw new InvalidOperationException("RAW 方向变换失败，无法核对主像测量环是否饱和。");

        var metadata = frame.Metadata;
        bool flipX = !frame.IsRawFlipApplied && metadata.FlipMode is CVImageFlipMode.Y or CVImageFlipMode.XY;
        bool flipY = !frame.IsRawFlipApplied && metadata.FlipMode is CVImageFlipMode.X or CVImageFlipMode.XY;
        var raw = new ReadOnlySpan<byte>((void*)frame.RawPointer, frame.RawLength);
        return Apply(result, raw, metadata.Width, metadata.Height, metadata.SourceBpp, metadata.Channels,
            frame.ColorCalibration?.InterleavedBgr == false, flipX, flipY, token);
    }

    internal static AlgorithmResult Apply(AlgorithmResult result, RawColorMeasurementSource source, CancellationToken token)
        => source.BorrowRaw(file => Apply(result, file.Data, file.Cols, file.Rows, file.Bpp, file.Channels,
            source.IsPlanarRgb, false, false, token));

    private static AlgorithmResult Apply(AlgorithmResult result, ReadOnlySpan<byte> raw, int width, int height,
        int bpp, int channels, bool planarRgb, bool flipX, bool flipY, CancellationToken token)
    {
        var measurement = result.GetArtifact<AlgorithmStructuredDataArtifact>("ring-ghost-measurement");
        if (measurement == null) return result;
        var data = measurement.Data;
        float x = data.GetProperty("centerX").GetSingle(), y = data.GetProperty("centerY").GetSingle();
        float angle = data.GetProperty("angleDegrees").GetSingle();
        if (flipX) x = width - 1 - x;
        if (flipY) y = height - 1 - y;
        if (flipX != flipY) angle = -angle;
        var ellipse = new RotatedRect(new Point2f(x, y),
            new Size2f(data.GetProperty("axisWidth").GetSingle(), data.GetProperty("axisHeight").GetSingle()), angle);
        string? warning = DisplayMetrologyProvider.CheckRawPrimaryRing(raw, width, height, bpp, channels, planarRgb, ellipse,
            data.GetProperty("primaryInnerRadius").GetDouble(), data.GetProperty("primaryOuterRadius").GetDouble(), token);
        if (warning == null) return result;

        JsonObject updated = data.Deserialize<JsonObject>()!;
        updated["primarySaturationWarning"] = warning;
        updated["warnings"]!.AsArray().Insert(0, JsonValue.Create(warning));
        IReadOnlyDictionary<string, JsonElement> row = new Dictionary<string, JsonElement> { ["说明"] = AlgorithmJson.ToElement(warning) };
        var artifacts = result.Artifacts.Select(artifact => artifact switch
        {
            AlgorithmStructuredDataArtifact a when a == measurement => a with { Data = AlgorithmJson.ToElement(updated) },
            AlgorithmTableArtifact { Name: "ring-ghost-quality" } a => a with { Rows = a.Rows.Prepend(row).ToArray() },
            _ => artifact
        }).ToArray();
        // Ownership of all unchanged artifacts passes to the new result.
        return new AlgorithmResult
        {
            AlgorithmId = result.AlgorithmId, AlgorithmVersion = result.AlgorithmVersion, InvocationId = result.InvocationId,
            Artifacts = artifacts, Status = result.Status, Diagnostics = result.Diagnostics, Failures = result.Failures
        };
    }
}
