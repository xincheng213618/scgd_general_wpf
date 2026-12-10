using ColorVision.UI.Desktop.Feedback;
using System.IO;
using System.Windows.Controls;

namespace ColorVision.UI.Tests;

public sealed class FeedbackLogRangeTests
{
    [Fact]
    public void ChangingLogRangePersistsBeforeClosingAndRestoresOnReopen()
    {
        IConfigService previousConfig = ConfigService.Instance;
        DirectoryInfo directory = Directory.CreateTempSubdirectory("FeedbackLogRange-");
        string path = Path.Combine(directory.FullName, "config.json");
        try
        {
            TestEnvironment.SetConfig(new ConfigHandler { ConfigFilePath = path });
            WpfTestHost.Invoke(() =>
            {
                var window = new FeedbackWindow();
                try
                {
                    var comboBox = (ComboBox)window.FindName("LogRangeComboBox");
                    Assert.Equal(7, Assert.IsType<int>(comboBox.SelectedValue));
                    Assert.False(File.Exists(path));

                    comboBox.SelectedValue = 14;
                    Assert.True(File.Exists(path));
                }
                finally
                {
                    window.Close();
                }
            });

            var reloaded = new ConfigHandler { ConfigFilePath = path };
            reloaded.LoadConfigs();
            TestEnvironment.SetConfig(reloaded);
            WpfTestHost.Invoke(() =>
            {
                var window = new FeedbackWindow();
                try
                {
                    var comboBox = (ComboBox)window.FindName("LogRangeComboBox");
                    Assert.Equal(14, Assert.IsType<int>(comboBox.SelectedValue));
                }
                finally
                {
                    window.Close();
                }
            });
        }
        finally
        {
            TestEnvironment.SetConfig(previousConfig);
            foreach (FileInfo file in directory.EnumerateFiles())
                file.Delete();
            directory.Delete();
        }
    }
}
