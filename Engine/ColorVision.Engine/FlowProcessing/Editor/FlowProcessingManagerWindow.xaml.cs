using ColorVision.Engine.FlowProcessing.PostProcess;
using ColorVision.Engine.FlowProcessing.PreProcess;
using ColorVision.Themes;
using ColorVision.UI;
using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;

namespace ColorVision.Engine.FlowProcessing.Editor;

internal sealed partial class FlowProcessingManagerWindow : Window
{
    private readonly PreProcessManager? _preProcessManager;
    private readonly PostProcessManager? _postProcessManager;

    internal FlowProcessingManagerWindow(PreProcessManager? preProcessManager = null, PostProcessManager? postProcessManager = null)
    {
        _preProcessManager = preProcessManager;
        _postProcessManager = postProcessManager;
        InitializeComponent();
        this.ApplyCaption();
    }

    internal static void Open(PreProcessManager? preProcessManager = null, PostProcessManager? postProcessManager = null)
    {
        var window = new FlowProcessingManagerWindow(preProcessManager, postProcessManager)
        {
            Owner = Application.Current.GetActiveWindow()
        };
        if (postProcessManager != null)
            window.ProcessTabs.SelectedItem = window.PostProcessTab;
        window.ShowDialog();
    }

    private void Window_Loaded(object sender, RoutedEventArgs e) => LoadSelectedPage();

    private void ProcessTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded && ReferenceEquals(e.Source, ProcessTabs))
            LoadSelectedPage();
    }

    private void LoadSelectedPage()
    {
        if (ProcessTabs.SelectedItem == PreProcessTab && PreProcessTab.Content == null)
        {
            PreProcessTab.Content = new PreProcessManagerView { DataContext = _preProcessManager ?? PreProcessManager.GetInstance() };
        }
        else if (ProcessTabs.SelectedItem == PostProcessTab && PostProcessTab.Content == null)
        {
            PostProcessManager manager = _postProcessManager ?? PostProcessManager.GetInstance();
            manager.BindLegacyTemplateNames();
            PostProcessTab.Content = new PostProcessManagerView { DataContext = manager };
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!e.Cancel && PreProcessTab.Content is PreProcessManagerView { DataContext: PreProcessManager manager })
            manager.SavePersisted();
    }

    protected override void OnClosed(EventArgs e)
    {
        (PostProcessTab.Content as IDisposable)?.Dispose();
        base.OnClosed(e);
    }
}
