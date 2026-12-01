using ColorVision.ImageEditor.Algorithms;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;

namespace ColorVision.Engine.Media;

/// <summary>Owns aligned original pixels and CIE planes, sampled along the same path.</summary>
internal sealed class CombinedProfileSource : IBatchedImageProfileMeasurementSource
{
    private readonly CvRawProfileSource _raw;
    private readonly CvcieProfileSource _cie;
    private readonly int[] _rawOutputChannels;
    public int Width => _cie.Width;
    public int Height => _cie.Height;
    public int RawChannelCount => _raw.RawChannelCount + _cie.RawChannelCount;
    public IReadOnlyList<string> ChannelNames { get; }
    public string FormatName => $"{_raw.FormatName} + {_cie.FormatName}";
    public string ValueDescription => $"{_raw.ValueDescription} {_cie.ValueDescription}";

    internal CombinedProfileSource(CvRawProfileSource raw, CvcieProfileSource cie)
    {
        if (raw.Width != cie.Width || raw.Height != cie.Height) throw new ArgumentException("原图与 CIE 测量尺寸不一致。");
        _raw = raw; _cie = cie;
        _rawOutputChannels = Enumerable.Range(0, raw.ChannelNames.Count).Where(index => raw.ChannelNames[index] != "Luminance").ToArray();
        ChannelNames = Array.AsReadOnly(_rawOutputChannels.Select(index => raw.ChannelNames[index]).Concat(cie.ChannelNames).ToArray());
    }
    public string? GetUnit(int channel) => channel < _rawOutputChannels.Length ? _raw.GetUnit(_rawOutputChannels[channel]) : _cie.GetUnit(channel - _rawOutputChannels.Length);
    public double Read(int x, int y, int channel) => channel < _raw.RawChannelCount ? _raw.Read(x, y, channel) : _cie.Read(x, y, channel - _raw.RawChannelCount);
    public double GetChannelValue(int channel, ReadOnlySpan<double> sampledValues) => channel < _rawOutputChannels.Length
        ? _raw.GetChannelValue(_rawOutputChannels[channel], sampledValues[.._raw.RawChannelCount])
        : _cie.GetChannelValue(channel - _rawOutputChannels.Length, sampledValues[_raw.RawChannelCount..]);
    public void ReadPixels(ReadOnlyMemory<(int X, int Y)> pixels, Memory<double> destination)
    {
        int rawChannels = _raw.RawChannelCount, cieChannels = _cie.RawChannelCount;
        int channels = rawChannels + cieChannels;
        if (destination.Length < (long)pixels.Length * channels)
            throw new ArgumentException("The destination is too small for the profile pixels.", nameof(destination));

        double[] rented = ArrayPool<double>.Shared.Rent(pixels.Length * Math.Max(rawChannels, cieChannels));
        try
        {
            Memory<double> scratch = rented.AsMemory();
            _raw.ReadPixels(pixels, scratch);
            CopyComponent(rawChannels, 0);
            _cie.ReadPixels(pixels, scratch);
            CopyComponent(cieChannels, rawChannels);

            void CopyComponent(int componentChannels, int offset)
            {
                ReadOnlySpan<double> source = scratch.Span;
                Span<double> target = destination.Span;
                for (int index = 0; index < pixels.Length; index++)
                    source.Slice(index * componentChannels, componentChannels)
                        .CopyTo(target.Slice(index * channels + offset, componentChannels));
            }
        }
        finally { ArrayPool<double>.Shared.Return(rented); }
    }

    public void Dispose() { try { _raw.Dispose(); } finally { _cie.Dispose(); } }
}
