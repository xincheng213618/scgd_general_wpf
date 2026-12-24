using Microsoft.Win32;
using System;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;

internal sealed class WorkbenchFileRow : Grid
{
    private readonly TextBlock _file = new() { TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _clear = new() { Content = "\uE711", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 10,
        MinWidth = 0, Width = 24, Height = 24, Padding = new Thickness(0), Margin = new Thickness(4, 0, 0, 0) };
    private readonly TextBlock _error = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12, Visibility = Visibility.Collapsed };
    private readonly Action<string> _select;
    private readonly bool _optional;

    internal string FilePath { get; private set; } = "";

    internal WorkbenchFileRow(string label, string filter, Action<string> select, bool optional = false,
        string? initialPath = null, CheckBox? toggle = null)
    {
        _select = select;
        _optional = optional;
        Margin = new Thickness(5, 3, 5, 5);
        RowDefinitions.Add(new() { Height = GridLength.Auto });
        RowDefinitions.Add(new() { Height = GridLength.Auto });
        ColumnDefinitions.Add(new() { Width = new GridLength(115) });
        ColumnDefinitions.Add(new());
        ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        Children.Add(toggle is not null ? toggle :
            new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 5, 0) });

        var content = new DockPanel();
        var icon = new TextBlock { Text = "\uE8E5", FontFamily = new FontFamily("Segoe MDL2 Assets"), VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(5, 0, 0, 0), FontSize = 13 };
        DockPanel.SetDock(icon, Dock.Right);
        content.Children.Add(icon);
        content.Children.Add(_file);
        Button browse = new() { Content = content, MinWidth = 0, Padding = new Thickness(6, 2, 6, 2),
            HorizontalContentAlignment = HorizontalAlignment.Stretch, Height = 26 };
        AutomationProperties.SetName(browse, label);
        SetColumn(browse, 1);
        Children.Add(browse);
        browse.Click += (_, _) =>
        {
            var dialog = new OpenFileDialog { Title = label, Filter = filter, CheckFileExists = true, RestoreDirectory = true };
            if (File.Exists(FilePath)) dialog.InitialDirectory = Path.GetDirectoryName(FilePath);
            if (dialog.ShowDialog(Window.GetWindow(this)) == true) Choose(dialog.FileName);
        };

        _clear.ToolTip = DisplayText.Get("清空");
        AutomationProperties.SetName(_clear, $"{_clear.ToolTip} {label}");
        SetColumn(_clear, 2);
        Children.Add(_clear);
        _clear.Click += (_, _) => Choose("");
        _error.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");
        SetColumnSpan(_error, 3);
        SetRow(_error, 1);
        Children.Add(_error);

        AllowDrop = true;
        DragOver += (_, e) =>
        {
            e.Effects = e.Data.GetData(DataFormats.FileDrop) is string[] { Length: 1 } ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        };
        Drop += (_, e) =>
        {
            e.Handled = true;
            if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: 1 } files) Choose(files[0]);
        };
        Display(initialPath ?? "");
    }

    private void Display(string path)
    {
        FilePath = path;
        _file.Text = path.Length == 0 ? DisplayText.Get("选择文件") : Path.GetFileName(path);
        _file.ToolTip = path.Length == 0 ? _file.Text : path;
        _clear.Visibility = _optional && path.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        _error.Visibility = Visibility.Collapsed;
    }

    private void Choose(string path)
    {
        try
        {
            if (path.Length != 0)
            {
                path = Path.GetFullPath(path);
                if (!File.Exists(path)) throw new FileNotFoundException(DisplayText.Get("图像文件不存在。"), path);
            }
            _select(path);
            Display(path);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _error.Text = error.Message;
            _error.Visibility = Visibility.Visible;
        }
    }
}
