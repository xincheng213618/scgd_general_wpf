using ColorVision.ImageEditor.Draw;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace ColorVision.ImageEditor.EditorTools.Filters;

internal readonly record struct GainAnchor(int Level, double Gain);

internal sealed class GrayGainCurve
{
    internal const double Minimum = 0.1;
    internal const double Maximum = 20;
    internal static readonly GrayGainCurve Identity = new([new(0, 1), new(255, 1)]);
    internal IReadOnlyList<GainAnchor> Anchors { get; }
    internal bool IsIdentity => Anchors.All(anchor => anchor.Gain == 1);

    internal GrayGainCurve(IEnumerable<GainAnchor> anchors)
    {
        GainAnchor[] points = anchors.ToArray();
        if (points.Length is < 2 or > 256 || points[0].Level != 0 || points[^1].Level != 255)
            throw new ArgumentException(DisplayText.Get("曲线必须包含灰度 0 和 255 两个端点。"));
        for (int i = 0; i < points.Length; i++)
        {
            if (!(points[i].Gain is >= Minimum and <= Maximum) || (i > 0 && points[i].Level <= points[i - 1].Level))
                throw new ArgumentException(DisplayText.Get("灰度必须递增，增益范围为 0.1 到 20。"));
        }
        Anchors = Array.AsReadOnly(points);
    }

    internal double GainAt(int level)
    {
        int i = 1;
        while (level > Anchors[i].Level) i++;
        var left = Anchors[i - 1];
        var right = Anchors[i];
        return left.Gain + (right.Gain - left.Gain) * (level - left.Level) / (right.Level - left.Level);
    }

    internal ImageBrush CreateLookup()
    {
        // Only this 256-entry texture changes during a drag, regardless of the size of the photo.
        int[] pixels = new int[256];
        static int Encode(double value) => (int)Math.Round(Math.Clamp(value, 0, 1) * 255);
        for (int i = 0; i < pixels.Length; i++)
        {
            // WPF can resample the brush before the shader. Keep every channel continuous
            // across segment boundaries, with higher precision for small gains.
            double gain = GainAt(i);
            pixels[i] = (Encode(gain) << 16) | (Encode((gain - 1) / 3) << 8) | Encode((gain - 4) / 16);
        }
        var bitmap = BitmapSource.Create(256, 1, 96, 96, PixelFormats.Bgr32, null, pixels, 256 * 4);
        var brush = new ImageBrush(bitmap);
        brush.Freeze();
        return brush;
    }
}

internal sealed class GrayGainEffect : ShaderEffect
{
    private static readonly DependencyProperty InputProperty = RegisterPixelShaderSamplerProperty("Input", typeof(GrayGainEffect), 0);
    private static readonly DependencyProperty CurveProperty = RegisterPixelShaderSamplerProperty("Curve", typeof(GrayGainEffect), 1, SamplingMode.Bilinear);
    private static readonly DependencyProperty CenterProperty = Register("Center", new Point(0.5, 0.5), 0);
    private static readonly DependencyProperty AxisXProperty = Register("AxisX", new Vector(), 1);
    private static readonly DependencyProperty AxisYProperty = Register("AxisY", new Vector(), 2);
    private static readonly DependencyProperty EllipseProperty = Register("Ellipse", 0d, 3);

    private static DependencyProperty Register(string name, object value, int register) =>
        DependencyProperty.Register(name, value.GetType(), typeof(GrayGainEffect), new UIPropertyMetadata(value, PixelShaderConstantCallback(register)));

    private static readonly Lazy<PixelShader> Shader = new(() =>
    {
        var shader = new PixelShader
        {
            UriSource = new Uri("pack://application:,,,/ColorVision.ImageEditor;component/EditorTools/Filters/Shaders/GrayGain.ps")
        };
        shader.Freeze();
        return shader;
    });

    public GrayGainEffect()
    {
        PixelShader = Shader.Value;
        UpdateShaderValue(InputProperty);
        UpdateShaderValue(CurveProperty);
        UpdateShaderValue(CenterProperty);
        UpdateShaderValue(AxisXProperty);
        UpdateShaderValue(AxisYProperty);
        UpdateShaderValue(EllipseProperty);
    }

    internal void SetCurve(GrayGainCurve curve) => SetValue(CurveProperty, curve.CreateLookup());

    internal bool SetRegion(RegionProperties? region, int width, int height)
    {
        if (region == null)
        {
            SetValue(AxisXProperty, new Vector());
            SetValue(AxisYProperty, new Vector());
            return true;
        }
        Rect box = RegionGeometry.LocalBounds(region);
        if (!(box.Width > 0 && box.Height > 0) || width <= 0 || height <= 0) return false;
        // Inverse rotation in image pixels, then normalise the half-axes to unit length.
        (double sin, double cos) = Math.SinCos(region.Rotation * Math.PI / 180);
        SetValue(CenterProperty, new Point((box.X + box.Width / 2) / width, (box.Y + box.Height / 2) / height));
        SetValue(AxisXProperty, new Vector(2 * width * cos / box.Width, 2 * height * sin / box.Width));
        SetValue(AxisYProperty, new Vector(-2 * width * sin / box.Height, 2 * height * cos / box.Height));
        SetValue(EllipseProperty, region is CircleProperties ? 1d : 0d);
        return true;
    }
}
