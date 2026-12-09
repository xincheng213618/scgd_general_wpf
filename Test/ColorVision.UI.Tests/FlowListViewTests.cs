using ColorVision.Engine;
using ColorVision.Engine.FlowProcessing;
using ColorVision.Engine.FlowProcessing.Editor;
using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.Engine.Templates.Flow;
using ColorVision.Themes;
using ColorVision.Themes.Controls;
using ColorVision.UI;
using FlowEngineLib;
using FlowEngineLib.Base;
using FlowEngineLib.Logical;
using FlowEngineLib.Node.OLED;
using FlowEngineLib.Start;
using ST.Library.UI.NodeEditor;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ShapePath = System.Windows.Shapes.Path;
using TimerNode = FlowEngineLib.simulator.Timer;

namespace ColorVision.UI.Tests;

public sealed class FlowListViewTests
{
    [Fact]
    public void CompactSwitchLabelsAlignAcrossCameraSpectrumAndSourceMeterProperties()
    {
        WpfTestHost.Invoke(() =>
        {
            ResourceDictionary previousResources = Application.Current.Resources;
            try
            {
                var resources = new ResourceDictionary();
                foreach (string uri in ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase))
                    resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) });
                Application.Current.Resources = resources;
                var camera = new LocalCameraNode();
                var cameraRows = AssertSwitchAlignment(camera, nameof(LocalCameraNode.ExpTime),
                    nameof(LocalCameraNode.AutoConnect), nameof(LocalCameraNode.IsAutoExp), nameof(LocalCameraNode.SaveFiles));
                var autoExposure = Assert.Single(cameraRows[nameof(LocalCameraNode.IsAutoExp)].Children.OfType<ToggleSwitch>());
                autoExposure.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
                Assert.True(camera.IsAutoExp);
                Assert.Equal(Visibility.Visible, cameraRows[nameof(LocalCameraNode.AutoExposureJson)].Visibility);

                AssertSwitchAlignment(new LocalSpectrumNode(), nameof(LocalSpectrumNode.IntegralTime),
                    nameof(LocalSpectrumNode.AutoIntegration), nameof(LocalSpectrumNode.IsWithND), nameof(LocalSpectrumNode.AutoInitDark),
                    nameof(LocalSpectrumNode.SelfAdaptionInitDark), nameof(LocalSpectrumNode.AutoConnect));
                AssertSwitchAlignment(new LocalSmuNode(), nameof(LocalSmuNode.Channel),
                    nameof(LocalSmuNode.AutoConnect), nameof(LocalSmuNode.CloseOutputOnFinish));
            }
            finally
            {
                Application.Current.Resources = previousResources;
            }

            static Dictionary<string, DockPanel> AssertSwitchAlignment(STNode node, string referenceProperty, params string[] switchProperties)
            {
                node.Create();
                StackPanel editor = PropertyEditorHelper.GenPropertyEditorControl(node,
                    PropertyEditorHelper.GetResourceManager(node), metadataProvider: FlowNodePropertyMetadataProvider.Instance,
                    advancedOptions: FlowNodePropertyMetadataProvider.GetInspectorOptions(useCompactLabels: true));
                var rows = editor.Children.OfType<StackPanel>().SelectMany(category => category.Children.OfType<DockPanel>())
                    .Where(row => row.Tag is PropertyInfo).ToDictionary(row => ((PropertyInfo)row.Tag).Name);

                var size = new Size(600, 580);
                editor.Measure(size);
                editor.Arrange(new Rect(size));
                var referenceLabel = Assert.Single(rows[referenceProperty].Children.OfType<TextBlock>());
                double labelLeft = referenceLabel.TranslatePoint(new Point(), editor).X;
                foreach (string property in switchProperties)
                {
                    DockPanel row = rows[property];
                    var label = Assert.Single(row.Children.OfType<TextBlock>());
                    var toggle = Assert.Single(row.Children.OfType<ToggleSwitch>());
                    Assert.Equal(labelLeft, label.TranslatePoint(new Point(), editor).X);
                    Assert.Equal(row.ActualWidth, toggle.TranslatePoint(new Point(toggle.ActualWidth, 0), row).X);
                }

                return rows;
            }
        });
    }

    [Fact]
    public void ToolbarSwitchesPresentationOnTheSameEditorAndKeepsTheSelectedStep()
    {
        WpfTestHost.Invoke(() =>
        {
            ResourceDictionary previousResources = Application.Current.Resources;
            try
            {
                var resources = new ResourceDictionary();
                foreach (string uri in ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase))
                    resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) });
                Application.Current.Resources = resources;
                using var view = new ViewFlow(new FlowEngineManager(), isStandalone: true);
                FlowEditorCanvas canvas = view.EditorCanvas;
                STNodeEditor editor = canvas.NodeEditor;
                var preset = FlowTemplatePresets.Find("flow-camera-mtf-roi")!;
                view.LoadStandaloneFlowParam(FlowTemplatePresets.CreateDraft(preset), saveToTemplate: false);
                byte[] document = editor.GetCanvasData();
                var list = (ListBox)canvas.FindName("FlowStepsList");
                var switchView = (ToggleButton)canvas.FindName("FlowViewSelector");

                Assert.False(canvas.IsListView);
                Assert.Equal(Visibility.Visible, switchView.Visibility);
                switchView.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Equal(Visibility.Hidden, editor.Visibility);
                Assert.True(canvas.IsListView);
                Assert.True(switchView.IsChecked);
                Assert.Equal(3, list.Items.Count);
                Assert.Equal(0, list.SelectedIndex);
                Assert.IsType<LVCameraNode>(editor.ActiveNode);
                Assert.Equal(Visibility.Collapsed, canvas.NodePropertyPanelContainer.Visibility);
                Assert.Equal(document, editor.GetCanvasData());
                Assert.False(editor.IsModified);
                view.Measure(new Size(980, 570));
                view.Arrange(new Rect(0, 0, 980, 570));
                view.UpdateLayout();
                var graphTools = Assert.Single(((StackPanel)canvas.ToolbarContent).Children.OfType<StackPanel>());
                Assert.Equal(Visibility.Collapsed, graphTools.Visibility);
                var headers = Enumerable.Range(0, 3).Select(i => ColumnPart<Border>(i, "StepHeader")).ToArray();
                for (int i = 0; i < headers.Length; i++)
                {
                    var card = ColumnPart<Border>(i, "StepCard");
                    var header = headers[i];
                    var column = ColumnPart<Border>(i, "ParameterColumn");
                    var connector = ColumnPart<Grid>(i, "StepConnector");
                    Assert.True(card.ActualWidth >= 296);
                    Assert.Equal(i == headers.Length - 1 ? Visibility.Collapsed : Visibility.Visible, connector.Visibility);
                    Assert.Equal(header.TranslatePoint(new Point(), list).X, column.TranslatePoint(new Point(), list).X);
                    Assert.Equal(header.ActualWidth, column.ActualWidth);
                    Assert.True(column.TranslatePoint(new Point(), list).Y >= header.TranslatePoint(new Point(0, header.ActualHeight), list).Y);
                    Assert.Equal(headers[0].TranslatePoint(new Point(), list).Y, header.TranslatePoint(new Point(), list).Y);
                    if (i > 0)
                        Assert.True(header.TranslatePoint(new Point(), list).X >= headers[i - 1].TranslatePoint(new Point(headers[i - 1].ActualWidth, 0), list).X);
                }
                var scroll = ViewHelper.FindVisualChild<ScrollViewer>(list);
                Assert.Equal(0d, scroll.ScrollableWidth);
                double left = headers[0].TranslatePoint(new Point(), canvas).X;
                double right = headers[^1].TranslatePoint(new Point(headers[^1].ActualWidth, 0), canvas).X;
                Assert.Equal(canvas.ActualWidth / 2, (left + right) / 2, 1);
                var cameraScroll = ColumnPart<ScrollViewer>(0, "StepScroll");
                var poiScroll = ColumnPart<ScrollViewer>(1, "StepScroll");
                poiScroll.ScrollToBottom();
                view.UpdateLayout();
                Assert.True(poiScroll.VerticalOffset > 0);
                Assert.Equal(0d, cameraScroll.VerticalOffset);
                Assert.True(cameraScroll.ActualHeight < poiScroll.ActualHeight);
                list.SelectedIndex = 2;
                STNode algorithm = editor.Nodes.OfType<Algorithm2InNode>().Single();
                Assert.Same(algorithm, editor.ActiveNode);
                Assert.Equal(Visibility.Collapsed, canvas.NodePropertyPanelContainer.Visibility);
                Assert.All(Enumerable.Range(0, 3), i => Assert.Equal(Visibility.Visible, CardPart<ContentPresenter>(i, "Parameters").Visibility));
                switchView.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Equal(Visibility.Visible, editor.Visibility);
                Assert.False(switchView.IsChecked);
                Assert.Equal(Visibility.Visible, graphTools.Visibility);
                Assert.Same(editor, canvas.NodeEditor);
                Assert.Same(algorithm, editor.ActiveNode);
                Assert.Same(algorithm, Assert.Single(editor.GetSelectedNode()));
                Assert.Equal(Visibility.Collapsed, canvas.NodePropertyPanelContainer.Visibility);
                canvas.RefreshNodePropertyPanel();
                canvas.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
                Assert.Equal(Visibility.Collapsed, canvas.NodePropertyPanelContainer.Visibility);

                var camera = editor.Nodes.OfType<LVCameraNode>().Single();
                algorithm.SetSelected(false, false);
                editor.SetActiveNode(camera, bringToFront: false);
                Assert.Equal(Visibility.Visible, canvas.NodePropertyPanelContainer.Visibility);
                Assert.False(editor.IsModified);
                Assert.False(editor.CanUndo);

                switchView.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                var branch = new ConditionBranchNode();
                branch.Create();
                editor.Nodes.Add(branch);
                canvas.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
                Assert.False(canvas.IsListView);
                Assert.Equal(Visibility.Collapsed, switchView.Visibility);
                Assert.Equal(Visibility.Visible, editor.Visibility);
                Assert.Equal(Visibility.Collapsed, canvas.NodePropertyPanelContainer.Visibility);
                editor.Nodes.Remove(branch);
                canvas.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
                Assert.Equal(Visibility.Visible, switchView.Visibility);
                Assert.False(canvas.IsListView);

                switchView.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                list.SelectedIndex = 2;
                ContextMenu actions = OpenSelectedStepActions();
                var delete = Assert.Single(actions.Items.OfType<MenuItem>());
                actions.IsOpen = false;
                delete.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Assert.False(editor.Nodes.Contains(algorithm));
                editor.Undo();
                canvas.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
                Assert.True(editor.Nodes.Contains(algorithm));
                Assert.Equal(3, list.Items.Count);

                // Connections are edited in the graph. Returning to the list keeps the node and its form.
                var points = editor.Nodes.OfType<BuildPOINode>().Single();
                var input = points.GetAllInputOptions().Single(port => port.Text == "IN");
                var originalSource = Assert.Single(input.ConnectedOption);
                list.SelectedIndex = 1;
                switchView.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Same(points, editor.ActiveNode);
                Assert.Equal(ConnectionStatus.DisConnected, originalSource.DisConnectOption(input));
                switchView.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                view.UpdateLayout();
                Assert.Equal(Visibility.Visible, canvas.FlowListNotice.Visibility);
                int disconnectedIndex = FlowListProjection.Build(editor).Rows.Single(row => ReferenceEquals(row.Node, points)).Number - 1;
                Assert.Equal(EngineLocalization.Get("未连接"), ColumnPart<TextBlock>(disconnectedIndex, "StepSummary").Text);
                switchView.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Equal(ConnectionStatus.Connected, originalSource.ConnectOption(input));
                switchView.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                list.SelectedIndex = 2;
                view.UpdateLayout();
                Assert.Equal(Visibility.Collapsed, canvas.FlowListNotice.Visibility);
                canvas.ShowNodeDocumentation(true);
                Assert.Equal(Visibility.Visible, CardPart<ContentPresenter>(2, "Help").Visibility);
                Assert.Equal(Visibility.Visible, CardPart<ContentPresenter>(0, "Parameters").Visibility);
                canvas.ShowNodeDocumentation(false);
                Assert.Equal(Visibility.Visible, CardPart<ContentPresenter>(2, "Parameters").Visibility);
                var step0DocToggle = ColumnPart<ToggleButton>(0, "StepDocumentationButton");
                step0DocToggle.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
                step0DocToggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                view.UpdateLayout();
                Assert.Equal(Visibility.Visible, CardPart<ContentPresenter>(0, "Help").Visibility);
                Assert.Equal(Visibility.Visible, CardPart<ContentPresenter>(2, "Parameters").Visibility);
                list.SelectedIndex = 1;
                view.UpdateLayout();
                Assert.Equal(Visibility.Visible, CardPart<ContentPresenter>(0, "Help").Visibility);
                step0DocToggle.SetCurrentValue(ToggleButton.IsCheckedProperty, false);
                step0DocToggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                view.UpdateLayout();
                Assert.Equal(Visibility.Visible, CardPart<ContentPresenter>(0, "Parameters").Visibility);
                Assert.Same(camera, editor.ActiveNode);
                Assert.Equal(0, list.SelectedIndex);

                editor.Nodes.Clear();
                canvas.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
                Assert.Empty(list.Items);
                Assert.Null(list.SelectedItem);
                Assert.Null(editor.ActiveNode);
                Assert.Equal(Visibility.Collapsed, canvas.NodePropertyPanelContainer.Visibility);

                var startAgain = new MQTTStartNode();
                var end = new FlowEngineLib.End.CVEndNode();
                var captures = Enumerable.Range(0, 6).Select(_ => new LVCameraNode()).ToArray();
                startAgain.Create();
                end.Create();
                foreach (var capture in captures)
                    capture.Create();
                Assert.True(FlowListEditing.TryInsertFirst(editor, startAgain, captures[0], end));
                for (int i = 1; i < captures.Length; i++)
                    Assert.True(FlowListEditing.TryInsertAfter(editor, captures[i - 1], captures[i]));
                canvas.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
                Assert.Equal(captures.Length, list.Items.Count);
                // Overflow starts flush-left (no artificial half-screen left blank) and only scrolls when clipped.
                list.SelectedIndex = 0;
                view.UpdateLayout();
                view.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                view.UpdateLayout();
                Assert.Equal(Visibility.Visible, scroll.ComputedHorizontalScrollBarVisibility);
                Assert.Equal(0d, scroll.HorizontalOffset, 1);
                var firstCard = ColumnPart<Border>(0, "StepCard");
                Assert.Equal(0d, firstCard.TranslatePoint(new Point(0, 0), scroll).X, 1);

                // Selecting an already-visible column does not jump the horizontal scroll offset.
                list.SelectedIndex = 1;
                view.UpdateLayout();
                view.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                view.UpdateLayout();
                Assert.Equal(0d, scroll.HorizontalOffset, 1);

                // Mouse wheel over a header or a non-vertically-overflowing step scrolls horizontally.
                var secondHeader = ColumnPart<Border>(1, "StepHeader");
                secondHeader.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120) { RoutedEvent = Mouse.MouseWheelEvent });
                view.UpdateLayout();
                Assert.True(scroll.HorizontalOffset > 0);
                Assert.Equal(1, list.SelectedIndex);

                // Selecting an off-screen step brings its full card cleanly into the viewport.
                list.SelectedIndex = captures.Length - 1;
                view.UpdateLayout();
                view.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                view.UpdateLayout();
                var tailCard = ColumnPart<Border>(captures.Length - 1, "StepCard");
                double tailLeft = tailCard.TranslatePoint(new Point(0, 0), scroll).X;
                Assert.True(tailLeft >= 0);
                Assert.True(tailLeft + tailCard.ActualWidth <= scroll.ViewportWidth + 1);

                foreach (double width in new[] { 2200d, 600d })
                {
                    view.Measure(new Size(width, 570));
                    view.Arrange(new Rect(0, 0, width, 570));
                    view.UpdateLayout();
                    view.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    view.UpdateLayout();
                    if (width == 2200)
                    {
                        Assert.Equal(0d, scroll.ScrollableWidth);
                        Assert.True(ColumnPart<Border>(0, "StepCard").ActualWidth >= 340);
                        Assert.Equal(width / 2, list.TranslatePoint(new Point(list.ActualWidth / 2, 0), canvas).X, 1);
                    }
                    else
                    {
                        var lastCard = ColumnPart<Border>(list.SelectedIndex, "StepCard");
                        double cardLeft = lastCard.TranslatePoint(new Point(0, 0), scroll).X;
                        Assert.True(cardLeft >= 0);
                        Assert.True(cardLeft + lastCard.ActualWidth <= scroll.ViewportWidth + 1);
                    }
                }
                Assert.Same(captures[^1], editor.ActiveNode);
                var form = Assert.IsType<StackPanel>(CardPart<ContentPresenter>(captures.Length - 1, "Parameters").Content);
                var propertyGrid = form.Children.OfType<StackPanel>().Last();
                var rows = propertyGrid.Children.OfType<StackPanel>().SelectMany(category => category.Children.OfType<DockPanel>())
                    .Where(row => row.Tag is PropertyInfo).ToDictionary(row => ((PropertyInfo)row.Tag).Name);
                var exposure = rows[nameof(LVCameraNode.ExpTime)];
                var gain = rows[nameof(LVCameraNode.Gain)];
                Assert.Equal(gain.TranslatePoint(new Point(), form).X, exposure.TranslatePoint(new Point(), form).X);
                Assert.True(exposure.TranslatePoint(new Point(), form).Y > gain.TranslatePoint(new Point(), form).Y);
                var editorBox = ViewHelper.FindVisualChild<TextBox>(exposure);
                editorBox.SetCurrentValue(TextBox.TextProperty, "37");
                editorBox.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
                canvas.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
                Assert.Equal(37f, captures[^1].ExpTime);
                Assert.All(captures[..^1], capture => Assert.NotEqual(37f, capture.ExpTime));
                Assert.Same(form, CardPart<ContentPresenter>(captures.Length - 1, "Parameters").Content);
                canvas.SetExecutionReadOnly(true);
                Assert.False(form.IsEnabled);
                canvas.SetExecutionReadOnly(false);
                Assert.True(form.IsEnabled);

                var join = new LogicalANDNode();
                join.Create();
                editor.Nodes.Add(join);
                var tail = captures[^1].GetAllOutputOptions().Single(port => port.DataType == typeof(CVStartCFC));
                var endInput = Assert.Single(tail.ConnectedOption);
                Assert.Equal(ConnectionStatus.DisConnected, tail.DisConnectOption(endInput));
                Assert.Equal(ConnectionStatus.Connected, tail.ConnectOption(join.GetAllInputOptions()[0]));
                Assert.Equal(ConnectionStatus.Connected, join.GetAllOutputOptions()[0].ConnectOption(endInput));
                canvas.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
                Assert.Equal(captures.Length, list.Items.Count);
                Assert.True(canvas.AddFlowStepButton.IsEnabled);

                var timer = new TimerNode { Time = 350 };
                timer.Create();
                Assert.True(FlowListEditing.TryInsertAfter(editor, join, timer));
                canvas.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
                Assert.Equal(captures.Length + 1, list.Items.Count);
                list.SelectedIndex = captures.Length;
                var timerForm = Assert.IsType<StackPanel>(CardPart<ContentPresenter>(captures.Length, "Parameters").Content);
                var delay = Assert.Single(timerForm.Children.OfType<StackPanel>()
                    .SelectMany(panel => panel.Children.OfType<StackPanel>())
                    .SelectMany(category => category.Children.OfType<DockPanel>()),
                    row => row.Tag is PropertyInfo { Name: nameof(TimerNode.Time) });
                var delayBox = ViewHelper.FindVisualChild<TextBox>(delay);
                delayBox.SetCurrentValue(TextBox.TextProperty, "750");
                delayBox.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
                canvas.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
                Assert.Equal(750, timer.Time);
                Assert.Equal("750 ms", ColumnPart<TextBlock>(captures.Length, "StepSummary").Text);
                switchView.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Same(timer, editor.ActiveNode);
                Assert.Contains(join, editor.Nodes.Cast<STNode>());

                T CardPart<T>(int index, string name) where T : FrameworkElement
                {
                    var presenter = ColumnPart<ContentPresenter>(index, "StepContent");
                    return Assert.IsType<T>(list.ItemTemplate.FindName(name, presenter));
                }

                T ColumnPart<T>(int index, string name) where T : FrameworkElement
                {
                    list.ScrollIntoView(list.Items[index]);
                    view.UpdateLayout();
                    var item = Assert.IsType<ListBoxItem>(list.ItemContainerGenerator.ContainerFromIndex(index));
                    return Assert.IsType<T>(item.Template.FindName(name, item));
                }

                ContextMenu OpenSelectedStepActions()
                {
                    view.UpdateLayout();
                    var button = ColumnPart<Button>(list.SelectedIndex, "StepActions");
                    Assert.Equal(Visibility.Visible, button.Visibility);
                    button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    return OpenMenu();
                }

                ContextMenu OpenMenu() => Assert.IsType<ContextMenu>(typeof(FlowEditorCanvas)
                    .GetField("_flowListMenu", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(canvas));
            }
            finally
            {
                Application.Current.Resources = previousResources;
            }
        });
    }

    [Fact]
    public void OpeningUsesTheShapeDefaultUntilTheUserChoosesAViewForThatDocument()
    {
        WpfTestHost.Invoke(() =>
        {
            string database = Path.Combine(Path.GetTempPath(), $"flow-view-{Guid.NewGuid():N}.db");
            ResourceDictionary previousResources = Application.Current.Resources;
            try
            {
                var resources = new ResourceDictionary();
                foreach (string uri in ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase))
                    resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) });
                Application.Current.Resources = resources;
                var manager = new FlowEngineManager();
                using var view = new ViewFlow(manager, isStandalone: true);
                var preferences = new FlowViewPreferenceStore(database);
                view.EditorCanvas.FlowViewPreferences = preferences;
                view.EditorCanvas.ResetCanvasInteractionMode();
                var list = (ListBox)view.EditorCanvas.FindName("FlowStepsList");
                var selector = (ToggleButton)view.EditorCanvas.FindName("FlowViewSelector");
                Assert.True(view.EditorCanvas.IsListView);
                Assert.Empty(list.Items);
                Assert.Null(list.SelectedItem);

                FlowParam linear = FlowTemplatePresets.CreateDraft(FlowTemplatePresets.Find("flow-camera-tv-distortion")!);
                linear.FlowKey = "flow:linear";
                string linearKey = FlowViewPreferenceStore.TemplateKey(linear)!;
                FlowParam split = FlowTemplatePresets.CreateDraft(FlowTemplatePresets.Find("flow-camera-mtf-roi")!);
                split.FlowKey = "flow:split";
                string splitKey = FlowViewPreferenceStore.TemplateKey(split)!;
                view.LoadStandaloneFlowParam(linear, saveToTemplate: false);

                Assert.True(view.EditorCanvas.IsListView);
                Assert.True(selector.IsChecked);
                Assert.Equal(2, list.Items.Count);
                Assert.Equal(0, list.SelectedIndex);
                Assert.IsType<LVCameraNode>(view.STNodeEditorMain.ActiveNode);
                Assert.Null(preferences.Read(linearKey).ExplicitChoice);
                selector.ApplyTemplate();
                var surface = (Border)selector.Template.FindName("ModeSurface", selector);
                var bullets = (ShapePath)selector.Template.FindName("ModeListBullets", selector);
                Assert.NotEqual(Brushes.Transparent.Color, Assert.IsType<SolidColorBrush>(bullets.Fill).Color);
                var selectedBackground = surface.Background;
                string? selectedHelp = AutomationProperties.GetHelpText(selector);

                selector.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.False(selector.IsChecked);
                Assert.Equal(Brushes.Transparent.Color, Assert.IsType<SolidColorBrush>(bullets.Fill).Color);
                Assert.NotSame(selectedBackground, surface.Background);
                Assert.NotEqual(selectedHelp, AutomationProperties.GetHelpText(selector));
                Assert.False(preferences.Read(linearKey).ExplicitChoice);
                Assert.False(view.STNodeEditorMain.IsModified);

                view.LoadStandaloneFlowParam(split, saveToTemplate: false);
                Assert.False(view.EditorCanvas.IsListView);
                Assert.Null(preferences.Read(splitKey).ExplicitChoice);
                selector.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.True(preferences.Read(splitKey).ExplicitChoice);

                using var reopened = new ViewFlow(manager, isStandalone: true);
                reopened.EditorCanvas.FlowViewPreferences = new FlowViewPreferenceStore(database);
                reopened.LoadStandaloneFlowParam(linear, saveToTemplate: false);
                Assert.False(reopened.EditorCanvas.IsListView);
                reopened.LoadStandaloneFlowParam(split, saveToTemplate: false);
                Assert.True(reopened.EditorCanvas.IsListView);

                var branch = new ConditionBranchNode();
                branch.Create();
                reopened.STNodeEditorMain.Nodes.Add(branch);
                var unsupported = new FlowParam
                {
                    Name = split.Name,
                    FlowKey = split.FlowKey,
                    DataBase64 = Convert.ToBase64String(reopened.STNodeEditorMain.GetCanvasData())
                };
                reopened.LoadStandaloneFlowParam(unsupported, saveToTemplate: false);
                Assert.False(reopened.EditorCanvas.IsListView);
                Assert.Equal(Visibility.Collapsed, ((ToggleButton)reopened.EditorCanvas.FindName("FlowViewSelector")).Visibility);
                Assert.True(preferences.Read(splitKey).ExplicitChoice);
            }
            finally
            {
                Application.Current.Resources = previousResources;
                File.Delete(database);
            }
        });
    }

    [Fact]
    public void GlobalViewResetUpdatesOpenFlowsAndPreservesTheDraft()
    {
        WpfTestHost.Invoke(() =>
        {
            string database = Path.Combine(Path.GetTempPath(), $"flow-view-{Guid.NewGuid():N}.db");
            ResourceDictionary previousResources = Application.Current.Resources;
            FlowEditorSettingsWindow? settings = null;
            try
            {
                var resources = new ResourceDictionary();
                foreach (string uri in ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase))
                    resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) });
                Application.Current.Resources = resources;
                var manager = new FlowEngineManager();
                var preferences = new FlowViewPreferenceStore(database);
                using var linearView = new ViewFlow(manager, isStandalone: true);
                using var splitView = new ViewFlow(manager, isStandalone: true);
                linearView.EditorCanvas.FlowViewPreferences = preferences;
                splitView.EditorCanvas.FlowViewPreferences = preferences;
                FlowParam linear = FlowTemplatePresets.CreateDraft(FlowTemplatePresets.Find("flow-camera-tv-distortion")!);
                linear.FlowKey = "flow:linear";
                FlowParam split = FlowTemplatePresets.CreateDraft(FlowTemplatePresets.Find("flow-camera-mtf-roi")!);
                split.FlowKey = "flow:split";
                linearView.LoadStandaloneFlowParam(linear, saveToTemplate: false);
                splitView.LoadStandaloneFlowParam(split, saveToTemplate: false);
                var linearSelector = (ToggleButton)linearView.EditorCanvas.FindName("FlowViewSelector");
                var splitSelector = (ToggleButton)splitView.EditorCanvas.FindName("FlowViewSelector");
                splitSelector.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.True(linearView.EditorCanvas.IsListView);
                Assert.True(splitView.EditorCanvas.IsListView);

                STNodeEditor editor = linearView.STNodeEditorMain;
                editor.Nodes.OfType<LVCameraNode>().Single().Title = "Unsaved camera title";
                byte[] draft = editor.GetCanvasData();
                Assert.True(editor.IsModified);

                settings = new FlowEditorSettingsWindow(new FlowEditorSettings(), preferences);
                ClickReset("ResetViewsToGraphButton");
                Assert.False(linearView.EditorCanvas.IsListView);
                Assert.False(splitView.EditorCanvas.IsListView);
                Assert.True(preferences.Read(null).UseGraphByDefault);
                Assert.Equal(Visibility.Visible, ((TextBlock)settings.FindName("ViewResetStatus")).Visibility);

                using var reopened = new ViewFlow(manager, isStandalone: true);
                reopened.EditorCanvas.FlowViewPreferences = new FlowViewPreferenceStore(database);
                reopened.LoadStandaloneFlowParam(linear, saveToTemplate: false);
                Assert.False(reopened.EditorCanvas.IsListView);
                linearSelector.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                reopened.LoadStandaloneFlowParam(linear, saveToTemplate: false);
                Assert.True(reopened.EditorCanvas.IsListView);

                splitSelector.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                ClickReset("ResetViewsToAdaptiveButton");
                Assert.True(linearView.EditorCanvas.IsListView);
                Assert.False(splitView.EditorCanvas.IsListView);
                Assert.False(preferences.Read(null).UseGraphByDefault);
                Assert.Equal(draft, editor.GetCanvasData());
                Assert.True(editor.IsModified);

                void ClickReset(string buttonName)
                {
                    ((Button)settings.FindName(buttonName)).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    settings.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
                }
            }
            finally
            {
                settings?.Close();
                Application.Current.Resources = previousResources;
                File.Delete(database);
            }
        });
    }
}
