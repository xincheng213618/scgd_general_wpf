using ColorVision.Core;
using ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using static ColorVision.ImageEditor.DisplayText;

namespace ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.P2;

// The two images are always submitted as full frames. A right-image change cannot replace a user calibration.
internal sealed record StereoFusionInput(BitmapSource RightImage, string RightFile, string Configuration)
{
    internal async Task<P2NativeResult> RunAsync(ImageProcessingContext image, RoiRect? search)
    {
        using ImageFrameLease? lease = image.AcquireImageFrame();
        if (lease == null)
        {
            throw new InvalidOperationException(Get("当前左图已经关闭或切换。"));
        }

        long revision = lease.Revision;
        // The native matcher reports pixels in each original camera frame. Never crop or rescale the calibration.
        if (search is { } box && (box.X < 0 || box.Y < 0 || box.Width <= 0 || box.Height <= 0 ||
            box.X > Math.Min(lease.Width, RightImage.PixelWidth) - box.Width ||
            box.Y > Math.Min(lease.Height, RightImage.PixelHeight) - box.Height))
            throw new InvalidOperationException(Get("选区必须同时位于左右图内。"));
        using P2ImageSnapshot rightSnapshot = P2ImageSnapshot.FromBitmap(RightImage);
        RoiRect leftRoi = search ?? P2RoiHelper.WholeImage(lease.Image);
        RoiRect rightRoi = search ?? P2RoiHelper.WholeImage(rightSnapshot.Image);
        P2NativeResult result = await Task.Run(() => P2NativeJson.Invoke(
            "双目标定融合",
            (out IntPtr result) => OpenCVMediaHelper.M_CalStereoBinocularFusion(
                lease.Image,
                rightSnapshot.Image,
                leftRoi,
                rightRoi,
                Configuration,
                out result)));
        if (!image.IsCurrentImageRevision(revision))
        {
            throw new InvalidOperationException(Get("计算期间左图发生了切换，结果已丢弃。"));
        }
        return result;
    }
}

internal sealed class StereoFusionEditor : StackPanel
{
    private readonly int _width;
    private readonly int _height;
    private readonly TextBox _json = new()
    {
        AcceptsReturn = true, AcceptsTab = true, FontFamily = new FontFamily("Consolas"), FontSize = 12,
        TextWrapping = TextWrapping.NoWrap, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalContentAlignment = VerticalAlignment.Top,
        MinWidth = 0, Height = 190, Margin = new Thickness(5, 2, 4, 4)
    };
    private JObject _example;
    private JObject? _loadedCalibration;
    private readonly TextBlock _caption = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(5, 4, 4, 4), FontSize = 12 };
    private readonly Image _preview = new() { Height = 75, Stretch = Stretch.Uniform, Visibility = Visibility.Collapsed };
    internal BitmapSource? RightImage { get; private set; }
    internal string RightFile { get; private set; } = "";
    internal string Configuration => _json.Text;
    internal event EventHandler? RightChanged;

    internal StereoFusionEditor(int width, int height)
    {
        _width = width;
        _height = height;
        _example = CreateDefaultConfig(width, height, width, height);
        _json.TextChanged += (_, _) =>
        {
            _caption.Text = UsesExample(ReadConfiguration()) ? Get("融合配置 JSON（标定值必须替换为真实数据）") : Get("配置 JSON（可直接编辑）");
            AutomationProperties.SetName(_json, _caption.Text);
        };
        _json.Text = _example.ToString(Formatting.Indented);
        Children.Add(new WorkbenchFileRow(Get("右图"), Get("图像文件|*.bmp;*.png;*.jpg;*.jpeg;*.tif;*.tiff;*.webp|所有文件|*.*"), LoadRightImage));
        Children.Add(_preview);
        Children.Add(new WorkbenchFileRow(Get("标定 JSON"), Get("JSON 文件|*.json|所有文件|*.*"), LoadCalibration));
        _caption.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
        Children.Add(_caption);
        Children.Add(_json);
    }

    private void LoadRightImage(string path)
    {
        var right = P2BitmapLoader.Load(path);
        var current = ReadConfiguration();
        bool updateExample = UsesExample(current);
        _example = CreateDefaultConfig(_width, _height, right.PixelWidth, right.PixelHeight);
        if (updateExample && current != null)
        {
            current["calibration"] = _example["calibration"];
            _json.Text = current.ToString(Formatting.Indented);
        }
        RightImage = right;
        RightFile = path;
        _preview.Source = right;
        _preview.ToolTip = Format($"右图：{Path.GetFileName(path)} ({right.PixelWidth} x {right.PixelHeight})");
        _preview.Visibility = Visibility.Visible;
        RightChanged?.Invoke(this, EventArgs.Empty);
    }

    private void LoadCalibration(string path)
    {
        if (JToken.Parse(File.ReadAllText(path)) is not JObject loaded)
            throw new InvalidOperationException(Get("标定 JSON 必须是对象。"));
        if (loaded["calibration"] is not JObject)
        {
            var root = JObject.Parse(_json.Text);
            root["calibration"] = loaded;
            loaded = root;
        }
        _loadedCalibration = (JObject)loaded["calibration"]!;
        _json.Text = loaded.ToString(Formatting.Indented);
    }

    private JObject? ReadConfiguration()
    {
        try { return JObject.Parse(_json.Text); }
        catch (JsonException) { return null; }
    }

    private bool UsesExample(JObject? config) => _loadedCalibration == null &&
        JToken.DeepEquals(config?["calibration"], _example["calibration"]);

    internal void ResetParameters()
    {
        var defaults = (JObject)_example.DeepClone();
        var calibration = ReadConfiguration()?["calibration"] as JObject ?? _loadedCalibration;
        if (calibration != null) defaults["calibration"] = calibration;
        _json.Text = defaults.ToString(Formatting.Indented);
    }

    internal StereoFusionInput Snapshot()
    {
        if (RightImage == null) throw new InvalidOperationException(Get("请先选择右图。"));
        if (JToken.Parse(_json.Text) is not JObject) throw new InvalidOperationException(Get("配置 JSON 必须是对象。"));
        return new(RightImage, RightFile, _json.Text);
    }

    private static JObject CreateDefaultConfig(int leftWidth, int leftHeight, int rightWidth, int rightHeight)
    {
        JObject detection = new()
        {
            ["threshold"] = -1.0,
            ["blurKernel"] = 5,
            ["morphKernel"] = 3,
            ["minArea"] = 20,
            ["maxArea"] = 0,
            ["maxCandidates"] = 128
        };
        JObject root = new()
        {
            ["leftDetection"] = detection.DeepClone(),
            ["rightDetection"] = detection.DeepClone(),
            ["minimumParallaxPixels"] = 0.25,
            ["maximumReprojectionErrorPixels"] = 2.0,
            ["requirePositiveDepth"] = true,
            ["calibration"] = new JObject
            {
                ["leftCameraMatrix"] = new JArray(1000.0, 0.0, leftWidth * 0.5, 0.0, 1000.0, leftHeight * 0.5, 0.0, 0.0, 1.0),
                ["rightCameraMatrix"] = new JArray(1000.0, 0.0, rightWidth * 0.5, 0.0, 1000.0, rightHeight * 0.5, 0.0, 0.0, 1.0),
                ["leftDistCoeffs"] = new JArray(0.0, 0.0, 0.0, 0.0, 0.0),
                ["rightDistCoeffs"] = new JArray(0.0, 0.0, 0.0, 0.0, 0.0),
                ["rotation"] = new JArray(1.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 1.0),
                ["translation"] = new JArray(-60.0, 0.0, 0.0)
            }
        };
        return root;
    }
}
