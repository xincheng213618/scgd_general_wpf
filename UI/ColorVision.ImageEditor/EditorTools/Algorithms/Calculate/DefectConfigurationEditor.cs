using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.P2;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.SurfaceDefect;
using ColorVision.UI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using static ColorVision.ImageEditor.DisplayText;

namespace ColorVision.ImageEditor.EditorTools.Algorithms.Calculate;

internal enum DefectTool { Ghost, Surface }

/// <summary>Only edited fields are written back; native options outside the form survive JSON round trips.</summary>
internal sealed class DefectConfigurationEditor : JsonParameterEditor
{
    private enum Group { Basic, Advanced, Grade }
    private sealed record Field(string Key, string Label, Group Group = Group.Basic, double Min = 0, double Max = double.MaxValue);

    private static readonly Field[] GhostFields =
    [
        new("channel", "检测通道"),
        new("brightGridRows", "亮源行数", Min: 1),
        new("brightGridCols", "亮源列数", Min: 1),
        new("brightMinArea", "亮源最小面积"),
        new("ghostMinArea", "鬼影最小面积"),
        new("maxCandidates", "最大输出数"),
        new("brightThresholdMode", "亮源阈值模式", Group.Advanced),
        new("brightThreshold", "亮源阈值", Group.Advanced, 0, 1),
        new("ghostThresholdMode", "鬼影阈值模式", Group.Advanced),
        new("ghostThreshold", "鬼影阈值", Group.Advanced, 0, 1),
        new("brightMaxArea", "亮源最大面积", Group.Advanced),
        new("ghostMaxArea", "鬼影最大面积", Group.Advanced),
        new("sourceMaskPadding", "亮源遮罩扩展 (px)", Group.Advanced, 0, 2047),
        new("minDistanceFromBright", "距亮源最小距离 (px)", Group.Advanced),
        new("minRelativeIntensity", "最小相对强度", Group.Advanced),
        new("normalizeExposure", "曝光归一化", Group.Advanced),
        new("exposureLowPercentile", "曝光下分位", Group.Advanced, 0, 1),
        new("exposureHighPercentile", "曝光上分位", Group.Advanced, 0, 1),
        new("backgroundKernel", "背景核大小", Group.Advanced, 0, 511),
        new("backgroundSigma", "背景标准差", Group.Advanced),
        new("multiScaleLevels", "多尺度层数", Group.Advanced, 1, 8),
        new("multiScaleFactor", "多尺度比例", Group.Advanced, 1, 4),
        new("multiScaleThresholdFactor", "多尺度阈值比例", Group.Advanced, 0.5, 1),
        new("useDirectionalConfidence", "方向置信度", Group.Advanced),
        new("minDirectionConfidence", "最低方向置信度", Group.Advanced, 0, 1)
    ];

    private static readonly Field[] SurfaceFields =
    [
        new("channel", "检测通道"),
        new("scales", "背景尺度"),
        new("darkThreshold", "暗缺陷阈值(%)", Min: double.MinValue),
        new("brightThreshold", "亮缺陷阈值(%)", Min: double.MinValue),
        new("minArea", "最小面积(px)", Group.Advanced, 1),
        new("maxArea", "最大面积(px)", Group.Advanced, 1),
        new("muraMinArea", "Mura 最小面积", Group.Advanced, 1),
        new("maxDefects", "最大输出数", Group.Advanced, 1),
        new("openKernel", "Open Kernel", Group.Advanced),
        new("closeKernel", "Close Kernel", Group.Advanced),
        new("mergeDistance", "合并距离(px)", Group.Advanced),
        new("lineAspectRatio", "线缺陷长宽比", Group.Advanced, 1),
        new("enableDark", "检测暗缺陷", Group.Advanced),
        new("enableBright", "检测亮缺陷", Group.Advanced),
        new("enableLineDetect", "启用线缺陷分类", Group.Advanced),
        new("minSeverity", "最小 severity", Group.Grade),
        new("minorSeverity", "Minor", Group.Grade),
        new("majorSeverity", "Major", Group.Grade),
        new("criticalSeverity", "Critical", Group.Grade)
    ];

    private readonly bool _ghost;
    private readonly Field[] _fields;
    private readonly JObject _defaults;
    private readonly Dictionary<string, (Control Editor, string Initial)> _inputs = [];
    private JObject _source = new();

    internal DefectConfigurationEditor(DefectTool tool, string? configuration = null)
    {
        _ghost = tool == DefectTool.Ghost;
        _fields = _ghost ? GhostFields : SurfaceFields;
        _defaults = _ghost ? JObject.Parse(GhostLocalAnalysis.CreateDefaultConfig()) : JObject.FromObject(new SurfaceDefectConfig());
        configuration ??= _defaults.ToString(Formatting.Indented);
        if (_ghost)
        {
            // Native fallback for sparse JSON. The application's initial preset explicitly pads by 3.
            _defaults["sourceMaskPadding"] = 2;
            _defaults["brightThreshold"] = 0.85;
            _defaults["ghostThreshold"] = 0.10;
        }
        else
        {
            JudgmentSection.Visibility = Visibility.Visible;
            JudgmentSection.Header = Get("等级阈值");
        }
        InitializeEditor(configuration, _ghost ? Get("更多参数可在 JSON 中编辑。") : Get("背景尺度请用逗号分隔。"));
    }

    protected override bool TryBuildForm(string json)
    {
        if (!TryParse(json, out var source)) return false;
        _source = source;
        _inputs.Clear();
        ResetFields();
        foreach (Field field in _fields)
        {
            string key = field.Key;
            JToken value = Value(source, key);
            Control input;
            if (key == "channel")
                input = Choice([Get("亮度/Luma"), Get("B 通道"), Get("G 通道"), Get("R 通道")], Channel(value) + 1);
            else if (key.EndsWith("ThresholdMode", StringComparison.Ordinal))
                input = Choice([Get("自动"), Get("固定")], Mode(value));
            else if (value.Type == JTokenType.Boolean)
            {
                var check = new CheckBox { IsChecked = value.Value<bool>(), VerticalAlignment = VerticalAlignment.Center };
                check.Click += (_, _) => ClearMessage();
                input = check;
            }
            else
            {
                var text = new TextBox { Text = value is JArray scales ? string.Join(",", scales.Values<int>()) : value.ToString(Formatting.None) };
                text.SetResourceReference(StyleProperty, "TextBox.Small");
                text.PreviewKeyDown += PropertyEditorHelper.TextBox_PreviewKeyDown;
                text.TextChanged += (_, _) => ClearMessage();
                input = text;
            }
            var group = field.Group switch { Group.Advanced => AdvancedForm, Group.Grade => JudgmentForm, _ => BasicForm };
            string description = !_ghost && key is ("darkThreshold" or "brightThreshold")
                ? Get("大于 1 时按百分比计算，否则按比例。") : key;
            AddField(group, key, Get(field.Label), input, description);
            _inputs.Add(key, (input, Text(input)));
        }
        if (_ghost)
        {
            ConnectMode("brightThreshold");
            ConnectMode("ghostThreshold");
        }
        return true;
    }

    private ComboBox Choice(string[] choices, int index)
    {
        var box = new ComboBox { ItemsSource = choices, SelectedIndex = index };
        box.SetResourceReference(StyleProperty, "ComboBox.Small");
        box.SelectionChanged += (_, _) => ClearMessage();
        return box;
    }

    private void ConnectMode(string key)
    {
        var mode = (ComboBox)_inputs[key + "Mode"].Editor;
        var threshold = _inputs[key].Editor;
        threshold.IsEnabled = mode.SelectedIndex == 1;
        mode.SelectionChanged += (_, _) => threshold.IsEnabled = mode.SelectedIndex == 1;
    }

    private static string Text(Control input) => input switch
    {
        ComboBox choice => choice.SelectedIndex.ToString(CultureInfo.InvariantCulture),
        CheckBox check => check.IsChecked == true ? "true" : "false",
        _ => ((TextBox)input).Text
    };

    protected override bool TryRead(out string json)
    {
        json = JsonText.Text;
        if (EditingJson)
        {
            if (!TryParse(json, out var parsed)) return false;
            json = parsed.ToString(Formatting.Indented);
            return true;
        }

        var next = (JObject)_source.DeepClone();
        foreach (var field in _fields)
        {
            string key = field.Key;
            var (input, initial) = _inputs[key];
            if (_ghost && key is ("brightThreshold" or "ghostThreshold") && ((ComboBox)_inputs[key + "Mode"].Editor).SelectedIndex == 0)
                continue;
            string text = Text(input);
            if (text == initial) continue;
            JToken value;
            if (input is ComboBox choice)
                value = key == "channel" ? new JValue(choice.SelectedIndex - 1) : new JValue(choice.SelectedIndex == 0 ? "auto" : "fixed");
            else if (input is CheckBox check)
                value = check.IsChecked == true;
            else if (key == "scales")
            {
                var scales = new SortedSet<int>();
                foreach (string part in text.Split([',', ';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                {
                    if (!int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out int scale) || scale <= 0)
                        return Invalid(Get("背景尺度必须是正整数列表，例如 31,61,121。"), key);
                    scales.Add(scale | 1);
                }
                value = new JArray(scales);
            }
            else if (_defaults[key]!.Type == JTokenType.Integer)
            {
                if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int count)) return InvalidField(field);
                value = count;
            }
            else
            {
                if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) || !double.IsFinite(number))
                    return InvalidField(field);
                value = number;
            }
            next[ActualKey(next, key)] = value;
        }

        if (!ValidateFields(next)) return false;
        json = next.ToString(Formatting.Indented);
        return true;
    }

    private bool TryParse(string json, out JObject result)
    {
        result = new();
        try
        {
            using var reader = new JsonTextReader(new StringReader(json)) { DateParseHandling = DateParseHandling.None };
            if (JToken.ReadFrom(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error }) is not JObject parsed || reader.Read())
                return Invalid(Get("配置 JSON 必须是对象。"));
            result = parsed;
            return ValidateFields(parsed);
        }
        catch (JsonException e) { return Invalid(e.Message); }
    }

    private string ActualKey(JObject source, string key)
    {
        if (_ghost || source.ContainsKey(key)) return key;
        string alias = char.ToUpperInvariant(key[0]) + key[1..];
        return source.ContainsKey(alias) ? alias : key;
    }

    private JToken Value(JObject source, string key)
    {
        if (source[ActualKey(source, key)] is { } token) return token;
        if (_ghost && key.EndsWith("ThresholdMode", StringComparison.Ordinal) && source.ContainsKey(key[..^4])) return "fixed";
        return _defaults[key]!;
    }

    private int Channel(JToken token)
    {
        if (token.Type == JTokenType.Integer && int.TryParse(token.ToString(), out int channel)) return channel;
        if (_ghost || token.Type != JTokenType.String) return int.MinValue;
        return token.ToString().ToLowerInvariant() switch
        {
            "b" or "blue" => 0, "g" or "green" => 1, "r" or "red" => 2, _ => -1
        };
    }

    private static int Mode(JToken token) => token.ToString().ToLowerInvariant() switch
    {
        "auto" or "automatic" or "otsu" => 0, "fixed" => 1, _ => -1
    };

    private bool InvalidField(Field field) => Invalid(Format($"{Get(field.Label)} 的值无效。"), field.Key);

    private bool ValidateFields(JObject document)
    {
        foreach (var field in _fields)
        {
            string key = field.Key;
            JToken value = Value(document, key);
            // The native detector only applies the normalized range to fixed thresholds.
            bool automatic = _ghost && key is ("brightThreshold" or "ghostThreshold") && Mode(Value(document, key + "Mode")) == 0;
            bool valid = key switch
            {
                "channel" => Channel(value) is >= -1 and <= 2,
                "brightThresholdMode" or "ghostThresholdMode" => Mode(value) >= 0,
                "scales" => value is JArray { Count: > 0 } scales && scales.All(v => v.Type == JTokenType.Integer && int.TryParse(v.ToString(), out int n) && n > 0),
                _ when _defaults[key]!.Type == JTokenType.Boolean => value.Type == JTokenType.Boolean,
                _ when _defaults[key]!.Type == JTokenType.Integer => value.Type == JTokenType.Integer &&
                    int.TryParse(value.ToString(), out int count) && count >= field.Min && count <= field.Max,
                _ => value.Type is JTokenType.Integer or JTokenType.Float &&
                    double.TryParse(value.ToString(Formatting.None), NumberStyles.Float, CultureInfo.InvariantCulture, out double number) &&
                    double.IsFinite(number) && (automatic || (number >= field.Min && number <= field.Max))
            };
            if (!valid) return InvalidField(field);
        }
        if (!_ghost) return true;
        double N(string key) => Value(document, key).Value<double>();
        bool Fail(string key) => InvalidField(_fields.First(field => field.Key == key));
        if (N("brightGridRows") * N("brightGridCols") > 100000) return Fail("brightGridCols");
        if (N("brightMaxArea") > 0 && N("brightMaxArea") < N("brightMinArea")) return Fail("brightMaxArea");
        if (N("ghostMaxArea") > 0 && N("ghostMaxArea") < N("ghostMinArea")) return Fail("ghostMaxArea");
        if (N("exposureLowPercentile") >= N("exposureHighPercentile")) return Fail("exposureHighPercentile");
        if (N("multiScaleFactor") <= 1) return Fail("multiScaleFactor");
        return true;
    }
}
