#pragma warning disable CA1822
using ColorVision.Common.Utilities;
using ColorVision.Solution;
using ColorVision.Solution.Workspace;
using ColorVision.Themes;
using ColorVision.Update;
using ColorVision.Startup;
using ColorVision.UI;
using ColorVision.UI.HotKey;
using ColorVision.UI.LogImp;
using ColorVision.UI.Menus;
using ColorVision.UI.Plugins;
using ColorVision.UI.Views;
using AvalonDock.Controls;
using AvalonDock.Layout;
using log4net;
using Microsoft.Xaml.Behaviors;
using Microsoft.Xaml.Behaviors.Layout;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace ColorVision
{


        /// <summary>
        /// Interaction logic for MarkdownViewWindow.xaml
        /// </summary>
        /// 
    public partial class MainWindow : Window
    {
        private const double RightMenuGlyphFontSize = 15;
        private const string PinDocumentTabMenuUid = "ColorVision.PinDocumentTab";
        private const string OpenDocumentFolderMenuUid = "ColorVision.OpenDocumentFolder";
        private const string OpenDocumentFolderSeparatorUid = "ColorVision.OpenDocumentFolder.Separator";

        private static readonly ILog log = LogManager.GetLogger(typeof(MainWindow));
        public DockViewManager DockViewManager => DockViewManager.GetInstance();
        public static MainWindowConfig Config => MainWindowConfig.Instance;

        public MainWindow() : this(useStandardWindowAppearance: true)
        {
        }

        protected MainWindow(bool useStandardWindowAppearance)
        {
            Stopwatch constructionStopwatch = Stopwatch.StartNew();
            InitializeComponent();
            log.Info($"Main window XAML construction took {constructionStopwatch.ElapsedMilliseconds} ms (includes Initialized event).");
            DockingManager1.PreviewMouseRightButtonDown += DockingManager1_PreviewMouseRightButtonDown;
            Config.SetWindow(this);
            ConfigureFullScreenLayout();

            var IsAdministrator = Tool.IsAdministrator();
            //Title += $"- {(IsAdministrator ? Properties.Resources.RunAsAdmin : Properties.Resources.NotRunAsAdmin)}";
            Title = "ColorVision";
            if (useStandardWindowAppearance)
            {
                this.ApplyCaption();
                this.SetWindowFull(Config);
            }
            HookUpdateNotification();
            PreviewKeyDown += MainWindow_NewUserGuidePreviewKeyDown;
            
        }

        protected virtual void UpdateRightMenuVisibility()
        {
            RightMenuItemPanel.Visibility = ActualWidth < Menu1.ActualWidth + RightMenuItemPanel.ActualWidth + 100
                ? Visibility.Collapsed : Visibility.Visible;
        }

        private void DockingManager1_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            var source = e.OriginalSource as DependencyObject;
            var tabItem = FindVisualAncestor<LayoutDocumentTabItem>(source);
            var document = tabItem?.Model as LayoutDocument
                ?? FindVisualAncestor<LayoutDocumentPaneControl>(source)?.SelectedContent as LayoutDocument;
            var contextMenu = DockingManager1.DocumentContextMenu;
            if (document == null || contextMenu == null)
                return;

            PrepareDocumentContextMenu(contextMenu, document);
        }

        internal static void PrepareDocumentContextMenu(ContextMenu contextMenu, LayoutDocument document)
        {
            ArgumentNullException.ThrowIfNull(contextMenu);
            ArgumentNullException.ThrowIfNull(document);

            var pinItem = contextMenu.Items
                .OfType<MenuItem>()
                .FirstOrDefault(item => item.Uid == PinDocumentTabMenuUid);
            if (pinItem == null)
            {
                pinItem = new MenuItem
                {
                    Uid = PinDocumentTabMenuUid,
                    Command = DocumentTabPinManager.ToggleCommand,
                };
                contextMenu.Items.Insert(0, pinItem);
            }
            pinItem.Header = DocumentTabPinManager.GetToggleText(document);
            pinItem.CommandParameter = document;

            var openFolderItem = contextMenu.Items
                .OfType<MenuItem>()
                .FirstOrDefault(item => item.Uid == OpenDocumentFolderMenuUid);
            var separator = contextMenu.Items
                .OfType<Separator>()
                .FirstOrDefault(item => item.Uid == OpenDocumentFolderSeparatorUid);
            if (openFolderItem == null)
            {
                openFolderItem = new MenuItem
                {
                    Header = ColorVision.UI.Properties.Resources.OpenFolder,
                    Uid = OpenDocumentFolderMenuUid,
                };
                openFolderItem.Click += OpenDocumentFolder_Click;
                separator = new Separator { Uid = OpenDocumentFolderSeparatorUid };
                contextMenu.Items.Insert(Math.Min(1, contextMenu.Items.Count), openFolderItem);
                contextMenu.Items.Insert(Math.Min(2, contextMenu.Items.Count), separator);
            }

            var visibility = EditorDocumentService.TryGetFilePath(document, out _)
                ? Visibility.Visible
                : Visibility.Collapsed;
            openFolderItem.CommandParameter = document;
            openFolderItem.Visibility = visibility;
            if (separator != null)
                separator.Visibility = Visibility.Visible;
        }

        private static void OpenDocumentFolder_Click(object sender, RoutedEventArgs e)
        {
            if (sender is MenuItem { CommandParameter: LayoutDocument document }
                && EditorDocumentService.TryGetFilePath(document, out var filePath))
            {
                PlatformHelper.OpenFolderAndSelectFile(filePath);
            }
        }

        private static T? FindVisualAncestor<T>(DependencyObject? source)
            where T : DependencyObject
        {
            for (var current = source; current != null; current = GetParent(current))
            {
                if (current is T match)
                    return match;
            }
            return null;
        }

        private static DependencyObject? GetParent(DependencyObject current)
        {
            if (current is FrameworkContentElement contentElement)
                return contentElement.Parent;
            return VisualTreeHelper.GetParent(current);
        }

        private void Window_Initialized(object sender, EventArgs e)
        {
            Stopwatch initializationStopwatch = Stopwatch.StartNew();
            this.SizeChanged += (s, e) =>
            {
                UpdateRightMenuVisibility();
            };

            this.DataContext = Config;

            // 初始化 AvalonDock 主题
            void ApplyAvalonDockTheme(Theme theme)
            {
                // 先设置为 null 以强制 AvalonDock 重新加载资源
                DockingManager1.Theme = null;
                DockingManager1.Theme = new AvalonDockTheme(theme == Theme.Dark);
            }
            ThemeManager.Current.CurrentUIThemeChanged += ApplyAvalonDockTheme;

            // 设置 WorkspaceManager 指向当前的 DockingManager
            WorkspaceManager.layoutRoot = _layoutRoot;
            WorkspaceManager.LayoutDocumentPane = LayoutDocumentPane;


            // 初始化停靠面板管理器
            var layoutManager = new DockLayoutManager(DockingManager1);
            _ = new WorkspaceFileDropRouter(this, DockingManager1);
            // The workspace service remains available to templates and file commands;
            // only the explorer UI and its saved tree expansion wait for first display.
            layoutManager.RegisterPanel("ProjectPanel", () => new TreeViewControl(), Properties.Resources.SolutionExplorer, PanelPosition.Left, isDefaultVisible: false);
            layoutManager.RegisterPanel("AcquirePanel", StackPanelSPD.Parent, Properties.Resources.DeviceControl, PanelPosition.Left);

            var logOutput = new LogOutput("%date{HH:mm:ss} [%thread] %-5level %message%newline", LogPanelConfig.Instance);
            layoutManager.RegisterPanel("LogPanel", logOutput, Properties.Resources.Log, PanelPosition.Bottom, isDefaultVisible: false);
            WorkspaceManager.LayoutManager = layoutManager;

            // 扫描并注册所有 IDockPanelProvider 提供的面板（在 LoadLayout 之前确保所有面板正确注册）
            foreach (var provider in AssemblyHandler.GetInstance().LoadImplementations<IDockPanelProvider>()
                .OrderBy(p => p.Order))
            {
                try
                {
                    provider.RegisterPanels();
                }
                catch (Exception ex)
                {
                    log.Warn($"IDockPanelProvider {provider.GetType().Name} failed: {ex.Message}");
                }
            }

            // 初始化 DockViewManagerHost，注册 AvalonDock 回调等
            DockViewManagerHost.Initialize();

            // 初始化显示控件管理器
            DisPlayManager.GetInstance().Init(this, StackPanelSPD);

            Debug.WriteLine(Properties.Resources.LaunchSuccess);

            // 加载已保存的布局
            if (!layoutManager.LoadLayout())
                layoutManager.ResetLayout();

            // 重新应用主题以修复 AvalonDock 问题，确保所有切换元素使用正确的主题
            ApplyAvalonDockTheme(ThemeManager.Current.CurrentUITheme);

            // 将所有已注册的视图显示为文档标签页
            DockViewManager.ShowAllViews();

            HookTerminalPanelActivation();

            // 执行延迟加载的操作
            foreach (var action in WorkspaceManager.DealyLoad)
            {
                action();
            }
            WorkspaceManager.DealyLoad.Clear();

            CommandBindings.Add(CreateCloseDocumentBinding(DockingManager1));
            DockingManager1.CommandBindings.Add(CreateNewTabBinding(DockingManager1));
            InputBindings.Add(new KeyBinding(WorkspaceTabCommands.NewTab, Key.N, ModifierKeys.Control) { CommandTarget = DockingManager1 });

            MenuManager.GetInstance().LoadMenuForWindow(MenuItemConstants.MainWindowTarget, Menu1);
            this.LoadHotKeyFromAssembly();
            _ = new RoutedCommandHotkeyGuard(this, HotkeyService.GetInstance(),
                [ApplicationCommands.Open, ApplicationCommands.Save, ApplicationCommands.SaveAs,
                 ApplicationCommands.Close, SolutionWorkspaceCommands.OpenFolder],
                [new Hotkey(Key.F, ModifierKeys.Control)]);

            // 监听 DockingManager 活动文档切换和状态变化，更新视图管理器并通知视图变更
            DockingManager1.ActiveContentChanged += (s, e) =>
            {
                StatusBarManager.GetInstance().OnActiveDocumentChanged(DockingManager1.ActiveContent);

                var viewManager = DockViewManager.GetInstance();
                var activeControl = DockingManager1.ActiveContent as System.Windows.Controls.Control;
                var activeView = activeControl != null && viewManager.Views.Contains(activeControl) ? activeControl : null;
                viewManager.RaiseActiveViewChanged(activeView);
            };

            Application.Current.MainWindow = this;
            ContentRendered += MainWindow_ContentRendered;
            Application.Current.Dispatcher.BeginInvoke(new Action(() =>
            {
                FluidMoveBehavior fluidMoveBehavior = new()
                {
                    AppliesTo = FluidMoveScope.Children,
                    Duration = TimeSpan.FromSeconds(0.1)
                };
                Interaction.GetBehaviors(StackPanelSPD).Add(fluidMoveBehavior);
            }));

            InitRightMenuItemPanel();
            Closed += (_, _) => StatusBarManager.GetInstance().OnActiveDocumentChanged(null);

            // 窗口关闭时自动保存布局
            this.Closing += (s, e) =>
            {
                if (ApplicationUpdateOperation.IsPreparing
                    || (!ApplicationUpdateOperation.IsCommitted && !EditorDocumentService.TryCloseAllDocuments()))
                {
                    e.Cancel = true;
                    return;
                }
                WorkspaceManager.LayoutManager?.SaveLayout();
            };
            initializationStopwatch.Stop();
            log.Info($"Main window initialized event completed in {initializationStopwatch.ElapsedMilliseconds} ms.");
        }

        private void HookTerminalPanelActivation()
        {
            var terminalPanel = DockingManager1.Layout.Descendents()
                .OfType<AvalonDock.Layout.LayoutAnchorable>()
                .FirstOrDefault(a => a.ContentId == ColorVision.Solution.Terminal.TerminalService.PanelId);
            if (terminalPanel == null)
                return;

            void ActivateTerminalPanel()
            {
                if (terminalPanel.IsActive && !terminalPanel.IsHidden)
                    ColorVision.Solution.Terminal.TerminalService.GetInstance().NotifyPanelActivated();
            }

            terminalPanel.IsActiveChanged += (_, _) => ActivateTerminalPanel();
            ActivateTerminalPanel();
        }

        private void HookUpdateNotification()
        {
            CombinedUpdateCoordinator.PendingStartupUpdateChanged += CombinedUpdateCoordinator_PendingStartupUpdateChanged;
            Closed += (_, _) => CombinedUpdateCoordinator.PendingStartupUpdateChanged -= CombinedUpdateCoordinator_PendingStartupUpdateChanged;
            RefreshUpdateNotification();
        }

        private void CombinedUpdateCoordinator_PendingStartupUpdateChanged(object? sender, EventArgs e)
        {
            Dispatcher.BeginInvoke(RefreshUpdateNotification);
        }

        private void RefreshUpdateNotification()
        {
            var notification = CombinedUpdateCoordinator.GetStartupUpdateNotification();
            UpdateNotificationButton.Content = notification?.Label;
            UpdateNotificationButton.ToolTip = notification?.ToolTip;
            UpdateNotificationButton.Visibility = notification.HasValue ? Visibility.Visible : Visibility.Collapsed;
            // The content template can still report the previous label's width until WPF has laid it out.
            Dispatcher.BeginInvoke(UpdateRightMenuVisibility, DispatcherPriority.Loaded);
        }

        private async void UpdateNotificationButton_Click(object sender, RoutedEventArgs e)
        {
            UpdateNotificationButton.IsEnabled = false;
            try
            {
                await CombinedUpdateCoordinator.StartPendingStartupUpdateAsync();
            }
            finally
            {
                UpdateNotificationButton.IsEnabled = true;
                RefreshUpdateNotification();
            }
        }

        private void InitRightMenuItemPanel() =>
            PopulateRightMenu(RightMenuItemPanel, AssemblyService.Instance.LoadImplementations<IRightMenuItemProvider>());

        internal static void PopulateRightMenu(Panel panel, IEnumerable<IRightMenuItemProvider> providers)
        {
            var items = new List<(Type Provider, MenuItemMetadata Item)>();
            foreach (IRightMenuItemProvider provider in providers)
            {
                try
                {
                    // A deferred iterator can throw on MoveNext or Dispose. Publish only complete contributions.
                    var supplied = provider.GetMenuItems()?.ToArray();
                    if (supplied == null) continue;
                    foreach (var item in supplied)
                    {
                        if (item != null && item.Visibility == Visibility.Visible)
                            items.Add((provider.GetType(), item));
                    }
                }
                catch (Exception ex)
                {
                    log.Warn($"Cannot enumerate right menu provider '{provider.GetType().FullName}'.", ex);
                }
            }

            foreach (var (provider, item) in items.OrderBy(entry => entry.Item.Order))
            {
                try { panel.Children.Add(CreateRightMenuButton(item)); }
                catch (Exception ex)
                {
                    log.Warn($"Cannot create right menu button '{item.Header}' from '{provider.FullName}'.", ex);
                }
            }
        }

        internal static Button CreateRightMenuButton(MenuItemMetadata item)
        {
            var button = new Button
            {
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Width = 20,
                Padding = new Thickness(0),
                Margin = new Thickness(0, 0, 5, 0),
                Content = NormalizeRightMenuIcon(item.Icon),
                Command = item.ContextMenu == null ? item.Command : null,
                ContextMenu = item.ContextMenu,
                ToolTip = item.Header,
                Tag = item
            };
            if (item.ContextMenu is { } menu)
                button.Click += (_, _) => OpenRightMenu(button, menu);
            if (!string.IsNullOrWhiteSpace(item.Header))
                System.Windows.Automation.AutomationProperties.SetName(button, item.Header);
            return button;
        }

        internal static void OpenRightMenu(FrameworkElement anchor, ContextMenu menu)
        {
            menu.PlacementTarget = anchor;
            menu.IsOpen = true;
        }

        private static object? NormalizeRightMenuIcon(object? icon)
        {
            // ContentPresenter may not attach the icon until the first layout, outside the provider guard.
            if (icon is UIElement element && (LogicalTreeHelper.GetParent(element) != null || VisualTreeHelper.GetParent(element) != null))
                throw new InvalidOperationException("A right menu icon must not be attached to another control.");

            switch (icon)
            {
                case TextBlock textBlock:
                    textBlock.FontSize = RightMenuGlyphFontSize;
                    textBlock.HorizontalAlignment = HorizontalAlignment.Center;
                    textBlock.VerticalAlignment = VerticalAlignment.Center;
                    textBlock.TextAlignment = TextAlignment.Center;
                    textBlock.SetBinding(TextBlock.ForegroundProperty, new Binding(nameof(Control.Foreground))
                    {
                        RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(Button), 1)
                    });
                    break;
                case Image image:
                    image.Width = RightMenuGlyphFontSize;
                    image.Height = RightMenuGlyphFontSize;
                    image.Stretch = Stretch.Uniform;
                    break;
                case Viewbox viewbox:
                    viewbox.Width = RightMenuGlyphFontSize;
                    viewbox.Height = RightMenuGlyphFontSize;
                    break;
            }

            return icon;
        }


        private void MainWindow_ContentRendered(object? sender, EventArgs e)
        {
            StartupUiTrace? startupTrace = StartupUiTrace.Current;
            startupTrace?.CaptureAndStop();
            ContentRendered -= MainWindow_ContentRendered;
            ProgramTimer.StopAndReport();
            startupTrace?.WriteReport();
            if (Application.Current is App app)
                app.StartupSession.MarkFirstFrame();
            _ = CompleteStartupAsync();
        }

        private async Task CompleteStartupAsync()
        {
            try
            {
                await Dispatcher.Yield(DispatcherPriority.Loaded);
                await LoadIMainWindowInitialized();
            }
            catch (Exception ex) { log.Error("Main-window startup coordination failed.", ex); }
            if (Dispatcher.HasShutdownStarted)
                return;
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                StatusBarManager.GetInstance().Init(StatusBarGrid, MenuItemConstants.MainWindowTarget);
            }), DispatcherPriority.Background);
            ScheduleNewUserGuideAfterFirstRender();
        }

        public static async Task LoadIMainWindowInitialized()
        {
            Stopwatch stopwatch = Stopwatch.StartNew();
            var results = new List<StartupInitializerResult>();
            List<IMainWindowInitialized> initializers = StartupInitializerDiscovery.Load<IMainWindowInitialized>(results);
            results.AddRange(await MainWindowInitializerRunner.RunRequiredAsync(initializers));
            if (Application.Current is App app)
            {
                app.StartupSession.AddResults(results);
                app.StartupSession.MarkInitializationCompleted();
                if (app.StartupSession.TryPublishCompletion())
                {
                    StartupRegistryChecker.Clear();
                    ApplicationUpdateScanProtection.CompleteAfterUpdateRestart();
                    if (app.StartupSession.Readiness == StartupReadiness.Ready && app.InterruptedUpdate is { } interrupted)
                        ApplicationUpdateJournal.Acknowledge(AppContext.BaseDirectory, interrupted.Intent.OperationId);
                    if (app.StartupSession.Readiness == StartupReadiness.Ready && app.CanCreateAutomaticSnapshotAfterHealthyStartup)
                    {
                        PluginRecoveryBackupService.Instance.ScheduleHealthyStartupBackups(app.StartupPluginReport);
                        ApplicationSnapshotService.Instance.ScheduleHealthyStartupAutomaticSnapshot();
                    }
                    log.Info($"Startup readiness={app.StartupSession.Readiness}. Failures={app.StartupSession.Results.Count(item => !item.Succeeded)}.");
                }
            }
            log.Info($"Main window required initializers completed in {stopwatch.ElapsedMilliseconds} ms. Count={results.Count}, Failures={results.Count(item => !item.Succeeded)}.");
            _ = MainWindowInitializerRunner.RunBackgroundAsync(initializers);
        }
    }
}
