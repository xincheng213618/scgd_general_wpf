using ColorVision.Themes.Controls;
using System.Windows;
using System.Windows.Controls;

namespace ColorVision.Themes.Tests;

public partial class ThemeResourceTests
{
    [Fact]
    public void MessageBoxDefaultChoiceDoesNotConfirmOnClose() => Run((app, manager) =>
    {
        manager.ApplyTheme(app, Theme.Light);
        var window = new MessageBoxWindow("确认操作？", "ColorVision", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Yes);
        window.Close();
        Assert.Equal(MessageBoxResult.Cancel, window.MessageBoxResult);
    });

    [Fact]
    public void MessageBoxCancelledCloseDoesNotLeaveAnAffirmativeResult() => Run((app, manager) =>
    {
        manager.ApplyTheme(app, Theme.Light);
        var window = new MessageBoxWindow("内容", "ColorVision", MessageBoxButton.OKCancel);
        bool cancel = true;
        window.Closing += (_, e) => e.Cancel = cancel;
        ((Button)window.FindName("ButtonOK")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(MessageBoxResult.None, window.MessageBoxResult);
        cancel = false;
        window.Close();
        Assert.Equal(MessageBoxResult.Cancel, window.MessageBoxResult);
    });
}
