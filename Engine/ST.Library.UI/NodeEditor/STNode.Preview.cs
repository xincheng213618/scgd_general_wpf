using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Text;

namespace ST.Library.UI.NodeEditor;

/// <summary>Detached display information. Reading it never restores node properties or connects options.</summary>
public sealed record STNodePreviewAppearance(string Title, Color TitleColor, string FontName, float FontSize,
    FontStyle FontStyle, GraphicsUnit FontUnit, int TitleHeight, int ItemHeight, STNodePreviewText[] Texts,
    STNodePreviewPort[] Inputs, STNodePreviewPort[] Outputs)
{
    public int OptionRowsTop { get; init; } = TitleHeight;
    public int? CompactWidth { get; init; }
    public STNodeEndCap EndCap { get; init; }
    public string Detail { get; init; }
}

public sealed record STNodePreviewText(Rectangle Bounds, string Label, string Value, bool Centered = false);
public sealed record STNodePreviewPort(string Name, bool IsSingle, bool IsEmpty, int DotSize, Color DotColor)
{
    public int? DisplayAnchorIndex { get; init; }
    public int DisplayRow { get; init; }
}

public abstract partial class STNode
{
    public STNodePreviewAppearance CapturePreviewAppearance(IReadOnlyDictionary<string, byte[]> savedProperties)
    {
        var texts = _ShowControls ? _Controls.Cast<STNodeControl>().Where(control => control.Visable)
            .Select(control => control.CapturePreviewText(savedProperties)).Where(text => text != null).Cast<STNodePreviewText>().ToArray()
            : Array.Empty<STNodePreviewText>();
        string title = savedProperties.TryGetValue(nameof(Title), out byte[] bytes) ? Encoding.UTF8.GetString(bytes) : Title;
        return new STNodePreviewAppearance(PreviousTitles.Contains(title) ? Title : title, TitleColor, Font.Name, Font.Size, Font.Style, Font.Unit,
            TitleHeight, ItemHeight, texts, CapturePorts(GetAllInputOptions()), CapturePorts(GetAllOutputOptions()))
        {
            OptionRowsTop = this.OptionRowsTop,
            CompactWidth = this.CompactWidth,
            EndCap = this.EndCap,
            Detail = GetEndCapDetail(savedProperties)
        };
    }

    private static STNodePreviewPort[] CapturePorts(STNodeOption[] options)
    {
        var preview = new STNodePreviewPort[options.Length];
        int row = 0;
        for (int i = 0; i < options.Length; i++)
        {
            var option = options[i];
            int anchorIndex = option.DisplayAnchor == null ? -1 : Array.IndexOf(options, option.DisplayAnchor);
            preview[i] = new STNodePreviewPort(option.Text, option.IsSingle, ReferenceEquals(option, STNodeOption.Empty), option.DotSize, option.DotColor)
            {
                DisplayAnchorIndex = anchorIndex >= 0 ? anchorIndex : null,
                DisplayRow = anchorIndex < 0 ? row++ : -1
            };
        }
        return preview;
    }

    /// <summary>Reads an ordinary saved display value by the control's localized property label, without invoking a setter.</summary>
    public string ReadPreviewValue(string label, IReadOnlyDictionary<string, byte[]> savedProperties)
    {
        if (savedProperties == null) return null;
        static string Normalize(string text) => new((text ?? string.Empty).Where(char.IsLetterOrDigit).ToArray());
        string key = Normalize(label);
        if (key.Length == 0) return null;
        foreach (var property in GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            var attribute = property.GetCustomAttribute<STNodePropertyAttribute>(inherit: true);
            if (attribute?.DescriptorType != typeof(STNodePropertyDescriptor)
                || (key != Normalize(attribute.Name) && key != Normalize(Lang.Get(attribute.Name)))) continue;
            if (savedProperties.TryGetValue(property.Name, out var bytes) && bytes.Length <= 4096)
                return Encoding.UTF8.GetString(bytes);
        }
        return null;
    }
}
