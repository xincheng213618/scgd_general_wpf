using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ColorVision.ImageEditor.Settings;

/// <summary>Read-only information from the current image. Never query the connected camera here.</summary>
public sealed class ImageSettingsInformationView : StackPanel
{
    private readonly Func<IEnumerable<ImageInformationGroup>> _getGroups;
    private readonly StackPanel _rows = new();
    private string _copyText = string.Empty;

    internal ImageSettingsInformationView(ImageView view, bool technical)
        : this(() => technical ? Diagnostics(view) :
            ImageStatusBarInfo.Create(view.Config, detailed: true)?.Groups ?? [])
    {
    }

    public ImageSettingsInformationView(Func<IEnumerable<(string Name, string Value)>> getItems)
        : this(() => [new ImageInformationGroup("", getItems().Select(item => new ImageStatusBarField(item.Name, item.Value)).ToArray())])
    {
    }

    private ImageSettingsInformationView(Func<IEnumerable<ImageInformationGroup>> getGroups)
    {
        _getGroups = getGroups;
        StackPanel actions = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(14, 10, 14, 6) };
        Button refresh = new() { Content = SettingsText.Refresh, Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(10, 5, 10, 5) };
        Button copy = new() { Content = SettingsText.Copy, Padding = new Thickness(10, 5, 10, 5) };
        refresh.SetResourceReference(StyleProperty, "ButtonDefault");
        copy.SetResourceReference(StyleProperty, "ButtonDefault");
        refresh.Click += (_, _) => Refresh();
        copy.Click += (_, _) => { if (_copyText.Length > 0) Clipboard.SetText(_copyText); };
        actions.Children.Add(refresh);
        actions.Children.Add(copy);
        Children.Add(actions);
        Children.Add(_rows);
        Refresh();
    }

    private void Refresh()
    {
        _rows.Children.Clear();
        StringBuilder text = new();
        foreach (var group in _getGroups())
        {
            if (group.Fields.Count == 0) continue;
            if (group.Title.Length > 0) text.AppendLine($"[{group.Title}]");
            foreach (var item in group.Fields) text.AppendLine($"{item.Label}: {item.Value}");

            var margin = new Thickness(14, 5, 14, 10);
            if (group.Collapsed)
            {
                var expander = new Expander { Header = $"{group.Title}  ({group.Fields.Count})", Margin = margin };
                expander.Expanded += (_, _) => expander.Content ??= CreateRows(group);
                _rows.Children.Add(expander);
            }
            else
            {
                var section = new StackPanel { Margin = margin };
                if (group.Title.Length > 0)
                    section.Children.Add(new TextBlock { Text = group.Title, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) });
                section.Children.Add(CreateRows(group));
                _rows.Children.Add(section);
            }
        }
        _copyText = text.ToString();
        if (_rows.Children.Count == 0) _rows.Children.Add(new TextBlock { Text = SettingsText.NoImage, Margin = new Thickness(14) });
    }

    private static StackPanel CreateRows(ImageInformationGroup group)
    {
        var rows = new StackPanel();
        foreach (var field in group.Fields)
        {
            Grid row = new() { Margin = new Thickness(0, 3, 0, 3) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            TextBlock label = new() { Text = field.Label, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 12, 0) };
            label.SetResourceReference(TextBlock.ForegroundProperty, "SecondaryTextBrush");
            TextBox value = new() { Text = field.Value, MinHeight = 0, IsReadOnly = true, BorderThickness = new Thickness(0),
                Background = Brushes.Transparent, Padding = new Thickness(0), TextWrapping = TextWrapping.Wrap, FontSize = 13 };
            value.SetResourceReference(TextBox.ForegroundProperty, "GlobalTextBrush");
            System.Windows.Automation.AutomationProperties.SetName(value, field.Label);
            Grid.SetColumn(value, 1);
            row.Children.Add(label);
            row.Children.Add(value);
            rows.Children.Add(row);
        }
        return rows;
    }

    private static IEnumerable<ImageInformationGroup> Diagnostics(ImageView view)
    {
        var entries = view.Config.GetPropertyEntries().OrderBy(e => e.Scope).ThenBy(e => e.Key, StringComparer.Ordinal);
        foreach (var group in entries.GroupBy(e => IsRecord(e.Key) ? SettingsText.OriginalMetadata : ImageViewConfig.GetScopeDisplayName(e.Scope)))
        {
            var fields = group.Select(e => new ImageStatusBarField(
                string.IsNullOrWhiteSpace(e.Owner) ? e.Key : $"{e.Key}\n{e.Owner}", FormatDiagnostic(e))).ToArray();
            yield return new(group.Key, fields, Collapsed: true);
        }
        yield return new(SettingsText.ImageOpeners, view.IEditorToolFactory.IImageOpens.GroupBy(item => item.Value.GetType())
            .Select(g => new ImageStatusBarField(g.Key.Name, string.Join(", ", g.Select(item => item.Key).OrderBy(key => key)))).ToArray(), Collapsed: true);
    }

    private static bool IsRecord(string key) => key is "ColorVision.Calibration" or "ColorVision.CalibrationSummary"
        or "ColorVision.Acquisition" or "ColorVision.RenderedOutput" or "CVRaw.ColorCalibration";

    private static string FormatDiagnostic(ImageViewPropertyEntry entry)
    {
        // Only the known acquisition records are JSON. Runtime objects may retain entire image buffers.
        if (IsRecord(entry.Key) && entry.Value != null)
        {
            try
            {
                if (entry.Value is string json) return JToken.Parse(json).ToString(Formatting.Indented);
                if (entry.Key == "CVRaw.ColorCalibration") return JsonConvert.SerializeObject(entry.Value, Formatting.Indented);
            }
            catch (JsonException) { }
        }
        return ImageViewConfig.FormatPropertyValue(entry.Value);
    }
}
