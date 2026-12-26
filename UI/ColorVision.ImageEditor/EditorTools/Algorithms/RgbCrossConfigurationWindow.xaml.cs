using ColorVision.ImageEditor.Algorithms;
using ColorVision.Themes;
using System.Windows;

namespace ColorVision.ImageEditor.EditorTools.Algorithms;

public partial class RgbCrossConfigurationWindow : Window
{
    private readonly RgbCrossConfigurationEditor _editor;
    public RgbCrossRegistrationParameters? ResultParameters { get; private set; }
    public string? ResultJson { get; private set; }

    public RgbCrossConfigurationWindow(string json, bool includeJudgment = false)
    {
        InitializeComponent();
        this.ApplyCaption();
        _editor = new RgbCrossConfigurationEditor(json, includeJudgment);
        EditorHost.Content = _editor;
    }

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (!_editor.TryApply()) return;
        ResultParameters = _editor.Parameters;
        ResultJson = _editor.ConfigurationJson;
        DialogResult = true;
    }
}
