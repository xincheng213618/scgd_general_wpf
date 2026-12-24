using ColorVision.Core;
using ColorVision.Themes;
using System;
using System.Windows;
using static ColorVision.ImageEditor.DisplayText;

namespace ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.P2;

public partial class TemplateMatchingWindow : Window
{
    public string ResultJson { get; private set; } = "";

    private TemplateMatchingWindow()
    {
        InitializeComponent();
        this.ApplyCaption();
    }

    public static TemplateMatchingWindow ForNode(string parameterJson)
    {
        var draft = string.IsNullOrWhiteSpace(parameterJson) ? new TemplateMatchingDocument() : TemplateMatchingDocument.FromJson(parameterJson);
        var window = new TemplateMatchingWindow();
        window.EditorScroll.Content = new TemplateMatchingEditor(draft);
        window.EditorHost.Visibility = Visibility.Visible;
        window.StatusText.Text = Get("编辑完成后点击“应用到节点”，再保存流程；取消或关闭不会修改节点。");
        return window;
    }

    internal static TemplateMatchingWindow ForResult(TemplateMatchingResult result)
    {
        var window = new TemplateMatchingWindow { Width = 720, Height = 500, Title = Get("匹配结果") };
        window.ResultHost.Visibility = Visibility.Visible;
        window.ResultText.Text = result.RawJson;
        window.MatchesGrid.ItemsSource = result.Matches;
        window.StatusText.Text = $"{(result.Success ? Get("成功") : Get("未匹配"))} · {result.StatusCode} · {result.Message} {string.Join("；", result.Warnings)}";
        return window;
    }

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (EditorScroll.Content is not TemplateMatchingEditor editor) return;
        try
        {
            ResultJson = editor.Snapshot().ToJson();
            DialogResult = true;
        }
        catch (Exception error) when (error is not OutOfMemoryException) { editor.ShowError(error); }
    }
}
