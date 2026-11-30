using ColorVision.Engine.FlowProcessing;
using ColorVision.Engine.FlowProcessing.Editor;
using ColorVision.Themes;
using ST.Library.UI.NodeEditor;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

public sealed class FlowEditorSettingsTests
{
    [Fact]
    public void SharedPresentationFollowsApplicationUnlessOverriddenAndDoesNotEditDocuments()
    {
        WpfTestHost.Invoke(() =>
        {
            ThemeManager previousManager = ThemeManager.Current;
            IConfigService previousConfig = ConfigService.Instance;
            ResourceDictionary[] previousResources = Application.Current.Resources.MergedDictionaries.ToArray();
            using var manager = new ThemeManager();
            var directory = Directory.CreateTempSubdirectory("FlowEditorTheme-");
            string configPath = Path.Combine(directory.FullName, "settings.json");
            ThemeManager.Current = manager;
            try
            {
                var handler = new ConfigHandler { ConfigFilePath = configPath, IsAutoSave = false };
                TestEnvironment.SetConfig(handler);
                manager.ApplyTheme(Application.Current, Theme.Light);
                var settings = handler.GetRequiredService<FlowEditorSettings>();
                using var view = new FlowEngineManager().View;
                FlowEditorCanvas first = view.EditorCanvas;
                using var second = new FlowEditorCanvas(settings);
                Assert.Null(first.FindName("ThemeButton"));
                Assert.NotNull(first.FindName("SettingsButton"));
                var node = new PresentationNode();
                node.Create();
                first.NodeEditor.Nodes.Add(node);
                first.NodeEditor.ClearHistory();
                byte[] document = first.NodeEditor.GetCanvasData();

                Assert.Same(STNodeVisualTheme.Light, first.NodeEditor.VisualTheme);
                manager.ApplyTheme(Application.Current, Theme.Dark);
                Assert.Same(STNodeVisualTheme.Dark, first.NodeEditor.VisualTheme);
                settings.ThemeMode = FlowEditorThemeMode.Light;
                Assert.Same(STNodeVisualTheme.Light, first.NodeEditor.VisualTheme);
                Assert.Same(STNodeVisualTheme.Light, second.NodeEditor.VisualTheme);
                AssertExecutionPalette(view);
                Assert.Equal(Theme.Dark, manager.CurrentUITheme);
                manager.ApplyTheme(Application.Current, Theme.Light);
                manager.ApplyTheme(Application.Current, Theme.Dark);
                Assert.Same(STNodeVisualTheme.Light, first.NodeEditor.VisualTheme);

                settings.ThemeMode = FlowEditorThemeMode.Dark;
                Assert.Same(STNodeVisualTheme.Dark, first.NodeEditor.VisualTheme);
                AssertExecutionPalette(view);

                settings.CustomIsDark = false;
                settings.CanvasColor = Colors.MidnightBlue;
                settings.AccentColor = Colors.Coral;
                settings.ShowGrid = false;
                settings.Curvature = 0.6;
                settings.ThemeMode = FlowEditorThemeMode.Custom;
                Assert.Equal(System.Drawing.Color.MidnightBlue.ToArgb(), first.NodeEditor.BackColor.ToArgb());
                Assert.Equal(first.NodeEditor.BackColor, second.NodeEditor.BackColor);
                Assert.Equal(System.Drawing.Color.Coral.ToArgb(), first.NodeEditor.VisualTheme.TitleSurface(System.Drawing.Color.DodgerBlue).ToArgb());
                AssertExecutionPalette(view);
                Assert.False(first.NodeEditor.ShowGrid);
                Assert.Equal(0.6f, first.NodeEditor.Curvature);
                Assert.Equal(document, first.NodeEditor.GetCanvasData());
                Assert.False(first.NodeEditor.IsModified);
                Assert.False(first.NodeEditor.CanUndo);

                settings.ThemeMode = FlowEditorThemeMode.FollowApplication;
                Assert.Same(STNodeVisualTheme.Dark, first.NodeEditor.VisualTheme);
                AssertExecutionPalette(view);
                Assert.Equal(Colors.MidnightBlue, settings.CanvasColor);

                manager.ApplyTheme(Application.Current, Theme.Light);
                Assert.Same(STNodeVisualTheme.Light, first.NodeEditor.VisualTheme);
                AssertExecutionPalette(view);
                first.Dispose();
                var disposedTheme = first.NodeEditor.VisualTheme;
                settings.ThemeMode = FlowEditorThemeMode.Dark;
                Assert.Same(disposedTheme, first.NodeEditor.VisualTheme);
                Assert.Same(STNodeVisualTheme.Dark, second.NodeEditor.VisualTheme);
            }
            finally
            {
                ThemeManager.Current = previousManager;
                TestEnvironment.SetConfig(previousConfig);
                Application.Current.Resources.MergedDictionaries.Clear();
                foreach (ResourceDictionary resource in previousResources) Application.Current.Resources.MergedDictionaries.Add(resource);
                foreach (FileInfo file in directory.EnumerateFiles()) file.Delete();
                directory.Delete();
            }
        });
    }

    private static void AssertExecutionPalette(ViewFlow view)
    {
        Assert.Same(view.EditorCanvas.FindResource("ButtonBackground"), view.RunButton.Background);
        Assert.Same(view.RunButton.Background, view.StopButton.Background);
        Assert.Equal(Colors.Transparent, Assert.IsType<SolidColorBrush>(view.ExecutionAnalysisButton.Background).Color);
        Assert.Same(view.EditorCanvas.FindResource("CV.Text.WorkspaceMuted"), view.ExecutionAnalysisButton.Foreground);
        Assert.Same(view.EditorCanvas.FindResource("GlobalTextBrush"), view.logTextBox.Foreground);
        var processing = Assert.IsType<Button>(view.EditorCanvas.RightToolbarContent);
        Assert.Equal(Colors.Transparent, Assert.IsType<SolidColorBrush>(processing.Background).Color);
    }

    [Fact]
    public void SettingsWindowPreviewsLiveAndCanResetToOpeningOrDefaultValues()
    {
        WpfTestHost.Invoke(() =>
        {
            ThemeManager previousManager = ThemeManager.Current;
            ResourceDictionary[] previousResources = Application.Current.Resources.MergedDictionaries.ToArray();
            using var manager = new ThemeManager();
            FlowEditorSettingsWindow? window = null;
            try
            {
                ThemeManager.Current = manager;
                manager.ApplyTheme(Application.Current, Theme.Light);
                var settings = new FlowEditorSettings { ThemeMode = FlowEditorThemeMode.Dark, ShowGrid = false, AccentColor = Colors.Coral };
                using var canvas = new FlowEditorCanvas(settings);
                window = new FlowEditorSettingsWindow(settings);
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
                var customTheme = Assert.IsType<RadioButton>(window.FindName("CustomThemeButton"));
                var palette = Assert.IsAssignableFrom<FrameworkElement>(window.FindName("CustomColorsSection"));
                var showGrid = Assert.IsAssignableFrom<ToggleButton>(window.FindName("ShowGridCheckBox"));
                var reset = Assert.IsType<Button>(window.FindName("ResetButton"));
                var defaults = Assert.IsType<Button>(window.FindName("ResetDefaultsButton"));

                Assert.Equal(Visibility.Collapsed, palette.Visibility);
                Assert.False(canvas.NodeEditor.ShowGrid);
                customTheme.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                showGrid.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
                showGrid.GetBindingExpression(ToggleButton.IsCheckedProperty)?.UpdateSource();
                Assert.Equal(FlowEditorThemeMode.Custom, settings.ThemeMode);
                Assert.Equal(Visibility.Visible, palette.Visibility);
                Assert.Equal(System.Drawing.Color.Coral.ToArgb(), canvas.NodeEditor.VisualTheme.Accent.ToArgb());
                Assert.Equal(Assert.IsType<SolidColorBrush>(Application.Current.FindResource("CV.Surface.Window")).Color,
                    Assert.IsType<SolidColorBrush>(window.Background).Color);
                Assert.True(settings.ShowGrid);
                Assert.True(canvas.NodeEditor.ShowGrid);

                defaults.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(FlowEditorThemeMode.FollowApplication, settings.ThemeMode);
                Assert.Equal(new FlowEditorSettings().AccentColor, settings.AccentColor);
                Assert.Same(STNodeVisualTheme.Light, canvas.NodeEditor.VisualTheme);
                Assert.Equal(Visibility.Collapsed, palette.Visibility);

                reset.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(FlowEditorThemeMode.Dark, settings.ThemeMode);
                Assert.Equal(Colors.Coral, settings.AccentColor);
                Assert.Same(STNodeVisualTheme.Dark, canvas.NodeEditor.VisualTheme);
                Assert.False(settings.ShowGrid);
                Assert.False(canvas.NodeEditor.ShowGrid);
            }
            finally
            {
                window?.Close();
                ThemeManager.Current = previousManager;
                Application.Current.Resources.MergedDictionaries.Clear();
                foreach (ResourceDictionary resource in previousResources) Application.Current.Resources.MergedDictionaries.Add(resource);
            }
        });
    }

    [Fact]
    public void SavedCustomPaletteAndCanvasPreferencesSurviveColdReloadAndReset()
    {
        string directory = Directory.CreateTempSubdirectory("FlowEditorSettings-").FullName;
        try
        {
            string path = Path.Combine(directory, "settings.json");
            var handler = new ConfigHandler { ConfigFilePath = path };
            var settings = handler.GetRequiredService<FlowEditorSettings>();
            settings.ThemeMode = FlowEditorThemeMode.Custom;
            settings.CanvasColor = Colors.AliceBlue;
            settings.CustomIsDark = false;
            settings.ShowGrid = false;
            settings.NodeCornerRadius = 18;
            Assert.True(handler.TrySave(settings, out string error), error);

            var reloaded = new ConfigHandler { ConfigFilePath = path };
            reloaded.LoadConfigs();
            var restored = reloaded.GetRequiredService<FlowEditorSettings>();
            Assert.Equal(FlowEditorThemeMode.Custom, restored.ThemeMode);
            Assert.Equal(Colors.AliceBlue, restored.CanvasColor);
            Assert.False(restored.CustomIsDark);
            Assert.False(restored.ShowGrid);
            Assert.Equal(18, restored.NodeCornerRadius);
            var session = PropertyEditSession.Create(restored, PropertyEditorEditMode.Immediate);
            session.ResetToDefaults();
            Assert.Equal(FlowEditorThemeMode.FollowApplication, restored.ThemeMode);
            Assert.True(restored.ShowGrid);
            session.Reset();
            Assert.Equal(FlowEditorThemeMode.Custom, restored.ThemeMode);
            Assert.Equal(Colors.AliceBlue, restored.CanvasColor);
        }
        finally
        {
            foreach (string file in Directory.EnumerateFiles(directory)) File.Delete(file);
            Directory.Delete(directory);
        }
    }

    private sealed class PresentationNode : STNode
    {
        protected override void OnCreate()
        {
            base.OnCreate();
            Title = "Theme sample";
            TitleColor = System.Drawing.Color.DodgerBlue;
        }
    }
}
