using ColorVision.Themes.Controls;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

public class FilePathTextBoxTests
{
    [Theory]
    [InlineData("TextBox.Small", false)]
    [InlineData("TextBoxPlus.Small", true)]
    public void PreviewFitsTheRowAndPreservesTheFullBoundPath(string styleKey, bool compact)
    {
        WpfTestHost.Invoke(() =>
        {
            const string originalPath = @"D:\Capture\Calibration\20241211T132127.4740933_SV6100_Camera_Original_Distortion_Calibration_F5.6W.cvraw";
            const string replacementPath = @"D:\Capture\White51.cvraw";
            var model = new FileSelection { Path = originalPath };
            var field = new FilePathTextBox { MaxWidth = compact ? 180 : double.PositiveInfinity };
            field.SetResourceReference(FrameworkElement.StyleProperty, styleKey);
            field.SetBinding(TextBox.TextProperty, new Binding(nameof(FileSelection.Path))
            {
                Source = model, Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
            });

            var browse = new Button { Content = "...", Width = 30 };
            DockPanel.SetDock(browse, Dock.Right);
            var row = new DockPanel { HorizontalAlignment = compact ? HorizontalAlignment.Left : HorizontalAlignment.Stretch };
            row.Children.Add(browse);
            row.Children.Add(field);
            var window = new Window
            {
                Content = row, Width = 420, Height = 100, WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, ShowActivated = false, Opacity = 0
            };
            window.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("/ColorVision.Themes;component/Themes/Theme.xaml", UriKind.Relative)
            });

            try
            {
                window.Show();
                Layout();

                var host = Assert.IsAssignableFrom<FrameworkElement>(field.Template.FindName("PART_ContentHost", field));
                var layer = Assert.IsType<AdornerLayer>(AdornerLayer.GetAdornerLayer(host));
                var adorner = Assert.Single(layer.GetAdorners(host));
                var caption = Assert.IsType<MiddleEllipsisText>(VisualTreeHelper.GetChild(adorner, 0));
                var label = Assert.IsType<TextBlock>(caption.Child);

                double wideField = field.ActualWidth;
                Assert.Equal(field.ActualWidth, browse.TranslatePoint(new Point(), row).X);
                if (compact)
                {
                    Assert.Equal(field.MaxWidth, wideField);
                    Assert.True(row.ActualWidth < window.ActualWidth);
                }
                else
                {
                    Assert.True(wideField > 180);
                    Assert.Equal(row.ActualWidth - browse.ActualWidth, wideField);
                }
                Assert.StartsWith("2024", label.Text);
                Assert.Contains("…", label.Text);
                Assert.EndsWith("F5.6W.cvraw", label.Text);
                Assert.Equal(originalPath, field.ToolTip);
                Assert.Equal(originalPath, field.Text);
                Assert.Equal(originalPath, model.Path);

                row.Width = 155;
                Layout();
                Assert.True(field.ActualWidth < wideField);
                Assert.EndsWith(".cvraw", label.Text);
                double browseRight = browse.TranslatePoint(new Point(browse.ActualWidth, 0), row).X;
                double devicePixel = 1 / VisualTreeHelper.GetDpi(row).DpiScaleX;
                Assert.InRange(browseRight, row.ActualWidth - devicePixel, row.ActualWidth + devicePixel);

                field.SetCurrentValue(TextBox.TextProperty, replacementPath);
                Layout();
                Assert.Equal("White51.cvraw", label.Text);
                Assert.Equal(replacementPath, field.ToolTip);
                Assert.Equal(replacementPath, model.Path);

                row.Visibility = Visibility.Collapsed;
                Layout();
                Assert.Equal(Visibility.Collapsed, adorner.Visibility);
                row.Visibility = Visibility.Visible;
                Layout();
                Assert.Equal(Visibility.Visible, adorner.Visibility);

                field.SetCurrentValue(TextBox.TextProperty, string.Empty);
                Layout();
                Assert.Equal(Visibility.Collapsed, adorner.Visibility);
                Assert.Equal(1d, host.Opacity);
            }
            finally
            {
                window.Close();
            }

            void Layout()
            {
                Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
                window.UpdateLayout();
            }
        });
    }

    private sealed class FileSelection
    {
        public string Path { get; set; } = string.Empty;
    }
}
