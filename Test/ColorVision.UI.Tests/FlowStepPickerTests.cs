using ColorVision.Engine.FlowProcessing.Editor;
using ColorVision.Engine.FlowProcessing.Nodes;
using FlowEngineLib.Logical;
using System.Windows;
using System.Windows.Controls;

namespace ColorVision.UI.Tests;

public sealed class FlowStepPickerTests
{
    [Fact]
    public void FiltersByDisplayedTitleCategoryAndNodeType()
    {
        WpfTestHost.Invoke(() =>
        {
            var reroute = new FlowStepPickerItem(typeof(FlowRerouteNode), "中继", "连接");
            var camera = new FlowStepPickerItem(typeof(LocalCameraNode), "本地取图", "相机");
            var picker = new FlowStepPicker([reroute, camera], "添加到流程末尾", _ => { }, () => { });
            var search = Assert.IsType<TextBox>(picker.FindName("SearchBox"));
            var results = Assert.IsType<ListBox>(picker.FindName("ResultList"));
            var empty = Assert.IsType<TextBlock>(picker.FindName("EmptyText"));

            Assert.Equal(2, results.Items.Count);
            search.Text = "相机 取图";
            Assert.Same(camera, Assert.Single(results.Items));
            Assert.Same(camera, results.SelectedItem);
            search.Text = "reroute";
            Assert.Same(reroute, Assert.Single(results.Items));
            search.Text = "缺少的节点";
            Assert.Empty(results.Items);
            Assert.Null(results.SelectedItem);
            Assert.Equal(Visibility.Visible, empty.Visibility);
        });
    }
}
