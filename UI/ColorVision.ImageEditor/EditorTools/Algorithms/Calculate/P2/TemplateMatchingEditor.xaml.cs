using ColorVision.Core;
using ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;
using Microsoft.Win32;
using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using static ColorVision.ImageEditor.DisplayText;

namespace ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.P2;

/// <summary>Shared template and parameter editor for the workbench and the flow node.</summary>
internal partial class TemplateMatchingEditor : UserControl
{
    private TemplateMatchingDocument _document = new();
    private string SelectedPath { get; set; } = "";
    internal event EventHandler? ReferenceChanged;

    internal TemplateMatchingEditor(TemplateMatchingDocument document)
    {
        InitializeComponent();
        SetDocument(document);
    }

    internal void LoadTemplate(string path) => SetDocument(TemplateMatchingFile.Load(path), Path.GetFullPath(path));

    private void SetDocument(TemplateMatchingDocument next, string path = "")
    {
        // Decode before replacing the current draft. Import failures leave the last reference usable.
        var preview = next.Image.Pixels.Length == 0 ? null : next.Image.CreatePreview();
        var fields = WorkbenchToolEditor.ParameterForm(next.Options);
        _document = next;
        SelectedPath = path;
        NameText.Text = next.Name;
        ParameterEditor.Content = fields;
        ShowReference(preview);
    }

    internal void SetReference(TemplateMatchingImage reference)
    {
        var preview = reference.CreatePreview();
        _document.Image = reference;
        SelectedPath = "";
        ShowReference(preview);
    }

    private void ShowReference(ImageSource? preview)
    {
        TemplatePreview.Source = preview;
        PreviewFrame.Visibility = preview == null ? Visibility.Collapsed : Visibility.Visible;
        var image = _document.Image;
        ImageInfo.Text = preview == null ? Get("导入参考图，或在图像中框选目标并设为模板。")
            : Format($"{image.Width} × {image.Height} · {image.Depth} 位 · {image.Channels} 通道");
        FileText.Text = SelectedPath.Length == 0 ? Get("尚未导出") : SelectedPath;
        FileText.Visibility = preview == null ? Visibility.Collapsed : Visibility.Visible;
        StatusText.Visibility = Visibility.Collapsed;
        ReferenceChanged?.Invoke(this, EventArgs.Empty);
    }

    internal TemplateMatchingDocument Snapshot()
    {
        CommitEditor(ParameterEditor);
        if (_document.Image.Pixels.Length == 0)
            throw new InvalidOperationException(Get("导入参考图，或在图像中框选目标并设为模板。"));
        var snapshot = new TemplateMatchingDocument { Name = NameText.Text.Trim(), Image = _document.Image, Options = _document.Options.Copy() };
        snapshot.Validate();
        return snapshot;
    }

    private static void CommitEditor(DependencyObject control)
    {
        if (control is TextBox textBox) textBox.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        if (Validation.GetHasError(control)) throw new InvalidOperationException(Get("请修正参数中的错误输入。"));
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(control); i++) CommitEditor(VisualTreeHelper.GetChild(control, i));
    }

    private string ExistingDirectory => SelectedPath.Length == 0 ? TemplateMatchingFile.DefaultDirectory : Path.GetDirectoryName(SelectedPath)!;

    private void Load_Click(object sender, RoutedEventArgs e) => TryAction(() =>
    {
        var dialog = new OpenFileDialog { Filter = TemplateMatchingFile.Filter, InitialDirectory = ExistingDirectory, RestoreDirectory = true };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) LoadTemplate(dialog.FileName);
    });

    private void New_Click(object sender, RoutedEventArgs e) => SetDocument(new());

    private void Reset_Click(object sender, RoutedEventArgs e) => ResetParameters();

    internal void ResetParameters() =>
        SetDocument(new() { Name = NameText.Text.Trim(), Image = _document.Image }, SelectedPath);

    private void Import_Click(object sender, RoutedEventArgs e) => TryAction(() =>
    {
        var dialog = new OpenFileDialog { Filter = Get("图像文件|*.png;*.tif;*.tiff;*.bmp;*.jpg;*.jpeg|所有文件|*.*"), RestoreDirectory = true };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        using var source = P2ImageSnapshot.FromBitmap(P2BitmapLoader.Load(dialog.FileName));
        SetReference(TemplateMatchingImage.Capture(source.Image, default));
    });

    private void Export_Click(object sender, RoutedEventArgs e) => TryAction(() =>
    {
        var snapshot = Snapshot();
        Directory.CreateDirectory(TemplateMatchingFile.DefaultDirectory);
        var dialog = new SaveFileDialog { Filter = TemplateMatchingFile.Filter, DefaultExt = TemplateMatchingFile.Extension,
            AddExtension = true, OverwritePrompt = true, RestoreDirectory = true, InitialDirectory = ExistingDirectory, FileName = Path.GetFileName(SelectedPath) };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        TemplateMatchingFile.Save(dialog.FileName, snapshot);
        SelectedPath = Path.GetFullPath(dialog.FileName);
        FileText.Text = SelectedPath;
    });

    internal void ShowError(Exception error)
    {
        StatusText.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");
        StatusText.Text = error.Message;
        StatusText.Visibility = Visibility.Visible;
    }

    private void TryAction(Action action)
    {
        StatusText.Visibility = Visibility.Collapsed;
        try { action(); }
        catch (Exception error) when (error is not OutOfMemoryException) { ShowError(error); }
    }
}
