using OpenCvSharp;
using System;
using System.Collections.Generic;

namespace ColorVision.FrameDifferenceDemo;

// A deterministic, camera-free test signal. Static leaves and drops share one BGR image.
internal sealed class RainScene : IDisposable
{
    private const int Width = 960, Height = 540;
    private const float Perspective = 0.55f;
    private readonly Mat _water = new(Height, Width, MatType.CV_8UC3);
    private readonly Random _random = new(24);
    private readonly List<(int X, int Y, int Start)> _drops = new();
    private readonly float[] _slope = new float[Width * Height];
    private readonly bool[] _leaves = new bool[Width * Height];
    private int _frame;

    public RainScene()
    {
        DrawWater();
        DrawLeaf(82, 390, 106, 0.4f);
        DrawLeaf(225, 480, 84, 2.8f);
        DrawLeaf(46, 521, 119, -0.8f);
        DrawLeaf(285, 414, 31, -2.4f);
        DrawLeaf(866, 32, 105, 2.1f);
        DrawLeaf(945, 117, 69, 3.4f);
        DrawLeaf(741, 76, 42, -1.2f);
        for (int i = 0; i < 90; i++) Advance(true);
    }

    private static byte Clip(float value) => (byte)Math.Clamp(value, 0, 255);

    private unsafe void DrawWater()
    {
        Random noise = new(84);
        for (int y = 0; y < Height; y++)
        {
            byte* row = (byte*)_water.Ptr(y);
            float v = y / (float)Height;
            for (int x = 0; x < Width; x++)
            {
                float u = x / (float)Width;
                float sky = MathF.Exp(-6 * ((u - 0.58f) * (u - 0.58f) + v * v));
                float glint = MathF.Sin(x * 0.018f + MathF.Sin(y * 0.11f)) * MathF.Cos(y * 0.05f) * 2
                    + noise.NextSingle() * 3;
                row[3 * x] = Clip(42 + 88 * (1 - v) + 48 * sky + glint);
                row[3 * x + 1] = Clip(35 + 69 * (1 - v) + 72 * sky + glint);
                row[3 * x + 2] = Clip(10 + 29 * (1 - v) + 126 * sky + glint);
            }
        }
    }

    private unsafe void DrawLeaf(int cx, int cy, int radius, float angle)
    {
        for (int y = Math.Max(0, cy - radius); y < Math.Min(Height, cy + radius); y++)
        {
            byte* row = (byte*)_water.Ptr(y);
            for (int x = Math.Max(0, cx - radius - 10); x < Math.Min(Width, cx + radius + 10); x++)
            {
                float dx = (x - cx) / (float)radius, dy = (y - cy) / (radius * Perspective);
                float a = MathF.Atan2(dy, dx) - angle;
                float r = MathF.Sqrt(dx * dx + dy * dy) / (1 + 0.024f * MathF.Sin(7 * a) + 0.01f * MathF.Cos(15 * a));
                if (r > 1 || MathF.Cos(a) > 0.97f) continue;
                _leaves[y * Width + x] = true;
                float vein = MathF.Pow(MathF.Abs(MathF.Cos(9 * a + r * 0.45f)), 40);
                float light = 1 - dy * 0.35f + 0.35f * vein * (1 - r) + (r > 0.97f ? 0.48f : 0);
                row[3 * x] = Clip(53 * light);
                row[3 * x + 1] = Clip(126 * light);
                row[3 * x + 2] = Clip((86 + dx * 28) * light);
            }
        }
    }

    private void Advance(bool raining)
    {
        _frame++;
        if (raining && _frame % 14 == 0)
        {
            int x, y;
            do { x = _random.Next(48, Width - 48); y = _random.Next(32, Height - 32); }
            while (_leaves[y * Width + x]);
            _drops.Add((x, y, _frame));
        }
        if (_drops.Count != 0 && _frame - _drops[0].Start >= 90) _drops.RemoveAt(0);
    }

    public unsafe void Render(Mat output, bool raining)
    {
        Advance(raining);
        _water.CopyTo(output);
        if (_drops.Count == 0) return;
        Array.Clear(_slope);
        foreach (var (x, y, start) in _drops) AddWave(x, y, _frame - start);
        for (int y = 0; y < Height; y++)
        {
            byte* row = (byte*)output.Ptr(y);
            for (int x = 0; x < Width; x++)
            {
                int i = y * Width + x;
                float light = _slope[i];
                if (light == 0 || _leaves[i]) continue;
                for (int c = 3 * x; c < 3 * x + 3; c++) row[c] = Clip(row[c] + light);
            }
        }
    }

    private void AddWave(int cx, int cy, int age)
    {
        float radius = age * 3.3f, amplitude = 85 * MathF.Pow(1 - age / 90f, 1.65f);
        int extent = (int)radius + 16;
        for (int y = Math.Max(0, cy - extent); y < Math.Min(Height, cy + extent); y++)
        {
            float dy = (y - cy) / Perspective;
            for (int x = Math.Max(0, cx - extent); x < Math.Min(Width, cx + extent); x++)
            {
                float dx = x - cx, r = MathF.Sqrt(dx * dx + dy * dy);
                float d = r - radius;
                if (d is < -64 or > 16) continue;
                float envelope = MathF.Exp(d > 0 ? -d * d / 58 : d / 22);
                float slope = MathF.Sin(0.48f * d) * (dy + dx * 0.25f) / (r + 1);
                _slope[y * Width + x] += amplitude * envelope * (slope + 0.42f * slope * slope);
            }
        }
    }

    public void Dispose() => _water.Dispose();
}
