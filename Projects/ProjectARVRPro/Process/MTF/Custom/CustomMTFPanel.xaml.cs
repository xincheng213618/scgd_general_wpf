using System.Windows;
using System.Windows.Controls;

namespace ProjectARVRPro.Process.MTF;

internal partial class CustomMTFPanel : UserControl
{
    private readonly CustomMTFProcess process;
    private readonly IEnumerable<CustomMTFConfig> peers;
    private readonly Action applied;

    internal CustomMTFPanel(CustomMTFProcess process, IEnumerable<CustomMTFConfig> peers, Action applied)
    {
        InitializeComponent();
        this.process = process;
        this.peers = peers;
        this.applied = applied;
        var config = process.Config;
        int count = config.Points().Count();
        DataContext = new
        {
            config.OutputKey,
            config.ResultClassName,
            Source = string.IsNullOrWhiteSpace(config.ResultName) ? DisplayText.Get("自动匹配") : config.ResultName,
            Summary = DisplayText.Format($"{config.Direction} · {count} 个点位 · {count * config.Direction.Length} 个指标"),
            Rows = config.Fields.Select(row => new
            {
                row.Label,
                Locations = string.Join("  ", row.Points(config.Direction).Select(point => DisplayText.Get(point.Position switch
                {
                    "Center" => "中心", "Left" => "左", "Up" => "上", "Right" => "右", "Down" => "下",
                    "LeftUp" => "左上", "RightUp" => "右上", "RightDown" => "右下", "LeftDown" => "左下",
                    _ => point.Position
                }))),
                Limits = $"{row.Min:G} < x < {row.Max:G}"
            })
        };
    }

    private void Edit_Click(object sender, RoutedEventArgs e)
    {
        if (CustomMTFWindow.TryEdit(Window.GetWindow(this), process, peers))
            applied();
    }
}
