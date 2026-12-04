using ColorVision.Engine;
using ColorVision.Engine.Services.Devices.Sensor.Templates;
using ColorVision.Themes;
using MQTTMessageLib.Sensor;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

public sealed class SensorTemplateSelectionTests
{
    [Fact]
    public void EditingAsciiEchoKeepsTheEncodingUnlessTheLegacyFieldsNeedHex()
    {
        var model = new ModDetailModel { ValueA = "Q,OK,Ascii,1500/20,3", ValueB = "metadata" };
        var command = new SensorCommand(model);
        command.RequestEcho = "AT[CR][LF]";
        Assert.True(command.TryApplyEchoEdits());
        Assert.Equal(SensorCmdType.Ascii, command.SensorCmdType);
        Assert.Equal("AT\r\n", command.Request);

        command.RequestEcho = "PG,ON[LF]";
        Assert.True(command.TryApplyEchoEdits());
        Assert.Equal("50 47 2C 4F 4E 0A,4F 4B,Hex,1500/20,3", model.ValueA);
        Assert.Equal("metadata", model.ValueB);
        Assert.Equal("PG,ON[LF]", command.RequestEcho);
        Assert.Equal("OK", command.ResponseEcho);
    }

    [Fact]
    public void SelectingTemplatesUpdatesTheCompactFormAndConvertsOnlyTheChosenCommand()
    {
        WpfTestHost.Invoke(() =>
        {
            ResourceDictionary previousResources = Application.Current.Resources;
            try
            {
                ResourceDictionary resources = new();
                foreach (string uri in ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase))
                    resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) });
                Application.Current.Resources = resources;

                var firstModel = new ModDetailModel { ValueA = "41,42,Hex,1000/0,0" };
                var secondModel = new ModDetailModel { ValueA = "51,52,Hex,2000/10,1" };
                var first = new SensorParam { ModMaster = new ModMasterModel { Name = "First" }, SensorCommands = [new SensorCommand(firstModel)] };
                var second = new SensorParam { ModMaster = new ModMasterModel { Name = "Second" }, SensorCommands = [new SensorCommand(secondModel)] };
                var editor = new EditTemplateSensor();
                var selector = (ComboBox)editor.FindName("CommandSelector");
                var selectionPanel = (StackPanel)editor.FindName("CommandSelectionPanel");
                var form = (StackPanel)editor.FindName("CommandForm");
                var request = (TextBox)editor.FindName("TextBoxSendCommand");
                var response = (TextBox)editor.FindName("TextBoxResCommand");
                var requestEcho = (TextBox)editor.FindName("TextBoxSendEcho");
                var responseEcho = (TextBox)editor.FindName("TextBoxResEcho");
                var applyEcho = (Button)editor.FindName("ApplyRequestEchoButton");

                editor.SetParam(first);
                Assert.Equal(0, selector.SelectedIndex);
                Assert.Same(first.SensorCommands[0], form.DataContext);
                Assert.Equal(Visibility.Collapsed, selectionPanel.Visibility);

                editor.SetParam(second);
                Assert.Equal(0, selector.SelectedIndex);
                Assert.Same(second.SensorCommands[0], form.DataContext);
                editor.Dispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
                Assert.Equal("51", request.Text);
                Assert.Equal("52", response.Text);
                Assert.Equal("Q", requestEcho.Text);
                Assert.Equal("R", responseEcho.Text);

                response.Text = "53 0D 0A";
                response.GetBindingExpression(TextBox.TextProperty).UpdateSource();
                editor.Dispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
                Assert.Equal("S[CR][LF]", responseEcho.Text);
                requestEcho.Text = "PG,IMAGE,w128.png[LF]";
                requestEcho.GetBindingExpression(TextBox.TextProperty).UpdateSource();
                Assert.Equal("51", request.Text);
                applyEcho.Command.Execute(applyEcho.CommandParameter);
                editor.Dispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
                Assert.Equal("50 47 2C 49 4D 41 47 45 2C 77 31 32 38 2E 70 6E 67 0A", request.Text);
                Assert.Equal("S[CR][LF]", responseEcho.Text);

                responseEcho.Text = "OK[CR][LF]";
                responseEcho.GetBindingExpression(TextBox.TextProperty).UpdateSource();
                Assert.True(editor.TryCommitPendingEdits());
                Assert.Equal("41,42,Hex,1000/0,0", firstModel.ValueA);
                Assert.EndsWith(",4F 4B 0D 0A,Hex,2000/10,1", secondModel.ValueA);

                editor.SetParam(first);
                Assert.Same(first.SensorCommands[0], form.DataContext);
                editor.Dispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
                Assert.Equal("41", request.Text);
                Assert.Equal("42", response.Text);

                editor.SetParam(new SensorParam());
                editor.Dispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
                Assert.Equal(Visibility.Collapsed, selectionPanel.Visibility);
                Assert.Empty(request.Text);
                Assert.Empty(requestEcho.Text);

                first.SensorCommands.Add(new SensorCommand(new ModDetailModel { ValueA = "43,44,Hex,1000/0,0" }));
                editor.SetParam(first);
                Assert.Equal(Visibility.Visible, selectionPanel.Visibility);
                selector.SelectedIndex = 1;
                Assert.Same(first.SensorCommands[1], editor.SelectedCommand);
            }
            finally
            {
                Application.Current.Resources = previousResources;
            }
        });
    }
}
