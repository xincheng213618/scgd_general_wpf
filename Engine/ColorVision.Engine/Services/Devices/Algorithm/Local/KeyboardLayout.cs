using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.POI;
using ColorVision.Engine.Templates.POI;
using CVCommCore.CVAlgorithm;
using FlowEngineLib.Base;
using Newtonsoft.Json.Linq;
using System;
using System.IO;

namespace ColorVision.Engine.Services.Devices.Algorithm.Local;

// Each column identifies one original template key. Row 0 is the key, row 1 its halo.
internal sealed record KeyboardLayout(KeyboardRegion[] Keys, uint[] Counts, string TemplateName)
{
    internal static string ResourceKey(string frameId) => "ColorVision.KB.Layout." + frameId;

    internal static KeyboardLayout? ForFrame(CVStartCFC action, string frameId) =>
        action.RuntimeResources.TryGet<KeyboardLayout>(ResourceKey(frameId), out var layout) ? layout : null;

    internal LocalPoiResultSet RawPoints(LocalFlowFrame frame, ushort[] values)
    {
        int channels = frame.Metadata.Channels;
        return Points(frame.FrameId, channels, i => channels == 1
            ? new PoiMeasurementResult(0, values[i], 0, -1, -1, -1, -1, -1, -1)
            : new PoiMeasurementResult(values[3 * i], values[3 * i + 1], values[3 * i + 2], -1, -1, -1, -1, -1, -1));
    }

    internal LocalPoiResultSet Measure(LocalFlowFrameLease frame)
    {
        var info = frame.Metadata;
        if (info.Width != Keys.Length || info.Height != 2 || !frame.IsFlipApplied)
            throw new InvalidDataException("键盘校正图与原按键排列不匹配。");
        PoiMeasurementPoint[] points = new PoiMeasurementPoint[Keys.Length * 2];
        for (int i = 0; i < points.Length; i++)
            points[i] = new(i % Keys.Length, i / Keys.Length, 1, 1, PoiMeasurementShape.Point);
        var samples = frame.HasCie
            ? PoiMeasurementService.CalculateCore(frame.CiePointer, frame.CieLength, info.Width, info.Height, info.CieBpp,
                info.Channels, points, preserveNonPositiveValues: true)
            : PoiMeasurementService.CalculateCalibratedRaw(frame.RawPointer, frame.RawLength,
                frame.ColorCalibration ?? throw new InvalidOperationException("按键灰阶尚未进行亮度或颜色校正。"),
                points, preserveNonPositiveValues: true);
        return Points(frame.FrameId, info.Channels, i => samples[i]);
    }

    private LocalPoiResultSet Points(Guid frameId, int channels, Func<int, PoiMeasurementResult> sample)
    {
        LocalPoiResultSet result = new() { FrameId = frameId.ToString("N"), TemplateName = TemplateName };
        for (int i = 0; i < Keys.Length; i++)
        {
            var key = Keys[i];
            result.Points.Add(new LocalPoiPointResult
            {
                PoiId = i + 1, Name = key.Name, PointType = POIPointTypes.Rect,
                X = key.X + key.Width / 2, Y = key.Y + key.Height / 2, Width = key.Width, Height = key.Height,
                Value = new[] { Reading(i, key.KeyScale), Reading(i + Keys.Length, key.HaloScale) }
            });

            object Reading(int index, float scale)
            {
                var s = sample(index);
                uint count = Counts[index];
                float y = count == 0 ? -1 : s.Y;
                var business = new { Scale = scale, key.Area };
                if (channels == 1) return new { PixNumber = count, Y = y, BizInfo = business };
                return new
                {
                    PixNumber = count, BizInfo = business, X = count == 0 ? -1 : s.X, Y = y, Z = count == 0 ? -1 : s.Z,
                    x = count == 0 ? -1 : s.ChromaX, y = count == 0 ? -1 : s.ChromaY,
                    u = count == 0 ? -1 : s.U, v = count == 0 ? -1 : s.V,
                    CCT = count == 0 ? -1 : s.Cct, Wave = count == 0 ? -1 : s.Wave
                };
            }
        }
        return result;
    }
}

internal sealed record KeyboardRegion(string Name, int X, int Y, int Width, int Height, float KeyScale, float HaloScale, float Area)
{
    internal static KeyboardRegion[]? Parse(string json, LocalFrameMetadata? image)
    {
        // Size the native result buffers from exactly the array supplied to the DLL.
        var root = JObject.Parse(json, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
        if (root["keyRect"] is not JArray { Count: > 0 } keys) return null;
        var regions = new KeyboardRegion[keys.Count];
        for (int i = 0; i < keys.Count; i++)
        {
            if (keys[i] is not JObject item || item["key"] is not JObject key || item["halo"] is not JObject halo) return null;
            int x = item.Value<int?>("x") ?? -1, y = item.Value<int?>("y") ?? -1;
            int w = item.Value<int>("w"), h = item.Value<int>("h");
            if (x < 0 || y < 0 || w <= 0 || h <= 0 || image != null && (x > image.Width - w || y > image.Height - h)) return null;
            regions[i] = new(item.Value<string>("name") ?? string.Empty, x, y, w, h,
                key.Value<float>("KeyScale"), halo.Value<float>("HaloScale"), key.Value<float>("Area"));
        }
        return regions;
    }
}
