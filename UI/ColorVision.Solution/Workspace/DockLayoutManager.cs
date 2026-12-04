using AvalonDock;
using AvalonDock.Layout;
using AvalonDock.Serializer.Xml;
using ColorVision.UI;
using ColorVision.UI.Docking;
using log4net;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace ColorVision.Solution.Workspace
{
    /// <summary>
    /// 工作区停靠布局管理器，负责 AvalonDock 布局的持久化、重置和面板可见性管理。
    /// 维护持久化内容注册表，确保面板内容在关闭/隐藏/重置后不丢失。
    /// 相比 Spectrum 简化版，增加了面板元数据、动态注册和更灵活的默认布局构建。
    /// </summary>
    public class DockLayoutManager
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(DockLayoutManager));

        private const int DefaultBottomPaneHeight = 200;
        private const int DefaultSidePaneWidth = 303;

        /// <summary>
        /// 布局文件存储在用户 AppData 目录，避免 Program Files 等受保护目录的权限问题。
        /// </summary>
        private static string LayoutFilePath => Path.Combine(
            Environments.DirStateLayout, "MainWindowDockLayout.xml");

        private readonly DockingManager _dockingManager;

        /// <summary>
        /// 持久化内容注册表，按 ContentId 索引。
        /// 初始化时填充，确保内容在关闭/重置/加载后始终可恢复。
        /// </summary>
        private readonly Dictionary<string, DockContentRegistration> _contentRegistry = new();

        /// <summary>
        /// 面板元数据注册表，存储每个面板的标题和默认位置信息。
        /// </summary>
        private readonly Dictionary<string, PanelInfo> _panelInfoRegistry = new();
        private readonly Dictionary<string, (LayoutAnchorable Panel, PanelPosition Position)> _transientPanels = new();

        /// <summary>
        /// 文档注册表，存储 LayoutDocument 的内容信息。
        /// </summary>
        private readonly Dictionary<string, DocumentInfo> _documentRegistry = new();

        public DockLayoutManager(DockingManager dockingManager)
        {
            _dockingManager = dockingManager;
        }

        /// <summary>
        /// 注册面板内容及元数据，以便在关闭/重置/加载操作后恢复。
        /// 初始化时为每个面板调用一次。
        /// </summary>
        /// <param name="contentId">面板唯一标识</param>
        /// <param name="content">面板内容（UI 元素）</param>
        /// <param name="title">面板标题</param>
        /// <param name="position">面板默认停靠位置</param>
        public void RegisterPanel(string contentId, object content, string title, PanelPosition position = PanelPosition.Bottom, bool isDefaultVisible = true)
        {
            _contentRegistry[contentId] = DockContentRegistration.FromContent(content);
            _panelInfoRegistry[contentId] = new PanelInfo(title, position, isDefaultVisible);
        }

        /// <summary>
        /// Registers panel metadata immediately while deferring heavyweight content
        /// construction until the saved layout or an explicit show action needs it.
        /// </summary>
        public void RegisterPanel(string contentId, Func<object> contentFactory, string title, PanelPosition position = PanelPosition.Bottom, bool isDefaultVisible = true)
        {
            ArgumentNullException.ThrowIfNull(contentFactory);
            _contentRegistry[contentId] = DockContentRegistration.FromFactory(contentId, contentFactory);
            _panelInfoRegistry[contentId] = new PanelInfo(title, position, isDefaultVisible);
        }

        /// <summary>
        /// 注册文档内容，以便在关闭/重置/加载操作后恢复。
        /// </summary>
        /// <param name="contentId">文档唯一标识</param>
        /// <param name="content">文档内容（UI 元素）</param>
        /// <param name="title">文档标题</param>
        /// <param name="canClose">是否允许关闭</param>
        public void RegisterDocument(string contentId, object content, string title, bool canClose = true)
        {
            _contentRegistry[contentId] = DockContentRegistration.FromContent(content);
            _documentRegistry[contentId] = new DocumentInfo(title, canClose);
        }

        /// <summary>
        /// 保存当前 AvalonDock 布局到文件。
        /// </summary>
        public void SaveLayout()
        {
            try
            {
                var serializer = new XmlLayoutSerializer(_dockingManager);
                WriteLayoutAtomically(LayoutFilePath, serializer.Serialize);
                log.Info("主窗口布局已保存");
            }
            catch (Exception ex)
            {
                log.Warn("保存主窗口布局失败", ex);
            }
        }

        internal static void WriteLayoutAtomically(string path, Action<StreamWriter> serialize)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
            try
            {
                using (var writer = new StreamWriter(temporaryPath))
                    serialize(writer);

                File.Move(temporaryPath, path, overwrite: true);
            }
            catch
            {
                try
                {
                    File.Delete(temporaryPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    log.Warn("删除未保存的主窗口布局临时文件失败", ex);
                }
                throw;
            }
        }

        /// <summary>
        /// 从文件加载已保存的 AvalonDock 布局。
        /// 使用持久化内容注册表恢复面板内容。
        /// </summary>
        /// <returns>是否成功加载</returns>
        public bool LoadLayout()
        {
            if (!File.Exists(LayoutFilePath)) return false;
            try
            {
                using var reader = new StreamReader(LayoutFilePath);
                RestoreLayout(reader);
                return true;
            }
            catch (Exception ex)
            {
                log.Warn("Failed to load the saved main-window layout; the default layout will be used.", ex);
                return false;
            }
        }

        internal void RestoreLayout(TextReader reader)
        {
            var serializer = new XmlLayoutSerializer(_dockingManager);
            serializer.LayoutSerializationCallback += (s, args) =>
            {
                if (args.Model.ContentId != null && TryGetRegisteredLayoutContent(args.Model.ContentId, out object? content))
                    args.Content = content;
                else if (args.Model is LayoutDocument && args.Model.ContentId is { } id && DockViewManagerHost.TryRestoreView(id, out var view))
                    args.Content = view;
                else
                    args.Cancel = true; // Unregistered editor tabs and tool sessions have no content to restore.
            };
            serializer.Deserialize(reader);

            RefreshTitlesFromRegistry();
            WorkspaceManager.layoutRoot = _dockingManager.Layout;
            var docPane = _dockingManager.Layout.Descendents().OfType<LayoutDocumentPane>().FirstOrDefault();
            if (docPane != null) WorkspaceManager.LayoutDocumentPane = docPane;
            else
            {
                log.Warn("The saved layout did not contain a LayoutDocumentPane; creating a replacement pane.");
                WorkspaceManager.LayoutDocumentPane = GetOrCreateDocumentPane(_dockingManager.Layout);
            }

            // ShowAllViews adopts restored documents in their original panes, adding only missing views.
            DockViewManagerHost.ClearViewDocuments();
        }

        /// <summary>
        /// 重置 AvalonDock 布局到默认状态。
        /// 通过编程方式重建布局，并从持久化注册表恢复内容。
        /// </summary>
        public void ResetLayout()
        {
            try
            {
                if (File.Exists(LayoutFilePath))
                    File.Delete(LayoutFilePath);

                var defaultLayout = new LayoutRoot();
                var rootPanel = new LayoutPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };

                // 左侧面板
                var leftPanels = _panelInfoRegistry
                    .Where(kvp => kvp.Value.Position == PanelPosition.Left && kvp.Value.IsDefaultVisible)
                    .ToList();

                if (leftPanels.Count > 0)
                {
                    var leftGroup = new LayoutAnchorablePaneGroup { DockWidth = new GridLength(DefaultSidePaneWidth) };
                    var leftPane = new LayoutAnchorablePane();

                    foreach (var panel in leftPanels)
                    {
                        var anchorable = new LayoutAnchorable
                        {
                            Title = panel.Value.Title,
                            ContentId = panel.Key,
                            CanClose = true,
                            CanAutoHide = true,
                            CanFloat = true
                        };
                        if (TryGetRegisteredLayoutContent(panel.Key, out object? content))
                            anchorable.Content = content;
                        leftPane.Children.Add(anchorable);
                    }

                    leftGroup.Children.Add(leftPane);
                    rootPanel.Children.Add(leftGroup);
                }

                // 中央 + 底部面板 (Vertical 布局)
                var centerPanel = new LayoutPanel { Orientation = System.Windows.Controls.Orientation.Vertical };

                // 中央文档区域
                var docGroup = new LayoutDocumentPaneGroup();
                var docPane = new LayoutDocumentPane();

                // 恢复已注册的文档
                foreach (var doc in _documentRegistry)
                {
                    var layoutDoc = new LayoutDocument
                    {
                        Title = doc.Value.Title,
                        ContentId = doc.Key,
                        CanClose = doc.Value.CanClose
                    };
                    if (TryGetRegisteredLayoutContent(doc.Key, out object? content))
                        layoutDoc.Content = content;
                    docPane.Children.Add(layoutDoc);
                }

                docGroup.Children.Add(docPane);
                centerPanel.Children.Add(docGroup);

                // 底部面板
                var bottomPanels = _panelInfoRegistry
                    .Where(kvp => kvp.Value.Position == PanelPosition.Bottom && kvp.Value.IsDefaultVisible)
                    .ToList();

                if (bottomPanels.Count > 0)
                {
                    var bottomGroup = new LayoutAnchorablePaneGroup { DockHeight = new GridLength(DefaultBottomPaneHeight) };
                    var bottomPane = new LayoutAnchorablePane();

                    foreach (var panel in bottomPanels)
                    {
                        var anchorable = new LayoutAnchorable
                        {
                            Title = panel.Value.Title,
                            ContentId = panel.Key,
                            CanClose = true,
                            CanAutoHide = true,
                            CanFloat = true
                        };
                        if (TryGetRegisteredLayoutContent(panel.Key, out object? content))
                            anchorable.Content = content;
                        bottomPane.Children.Add(anchorable);
                    }

                    bottomGroup.Children.Add(bottomPane);
                    centerPanel.Children.Add(bottomGroup);
                }

                rootPanel.Children.Add(centerPanel);

                // 右侧面板
                var rightPanels = _panelInfoRegistry
                    .Where(kvp => kvp.Value.Position == PanelPosition.Right && kvp.Value.IsDefaultVisible)
                    .ToList();

                if (rightPanels.Count > 0)
                {
                    var rightGroup = new LayoutAnchorablePaneGroup { DockWidth = new GridLength(DefaultSidePaneWidth) };
                    var rightPane = new LayoutAnchorablePane();

                    foreach (var panel in rightPanels)
                    {
                        var anchorable = new LayoutAnchorable
                        {
                            Title = panel.Value.Title,
                            ContentId = panel.Key,
                            CanClose = true,
                            CanAutoHide = true,
                            CanFloat = true
                        };
                        if (TryGetRegisteredLayoutContent(panel.Key, out object? content))
                            anchorable.Content = content;
                        rightPane.Children.Add(anchorable);
                    }

                    rightGroup.Children.Add(rightPane);
                    rootPanel.Children.Add(rightGroup);
                }

                defaultLayout.RootPanel = rootPanel;

                // Move the live documents before AvalonDock tears down the old layout and floating windows.
                var openDocuments = _dockingManager.Layout.Descendents().OfType<LayoutDocument>()
                    .Where(document => EditorDocumentService.IsManagedDocument(document) || WorkspaceTabCommands.IsWorkspaceTab(document))
                    .ToArray();
                LayoutDocument? activeDocument = openDocuments.FirstOrDefault(document => document.IsActive);
                foreach (LayoutDocument document in openDocuments)
                {
                    document.Parent?.RemoveChild(document);
                    var previous = (ILayoutPreviousContainer)document;
                    previous.PreviousContainer = null;
                    previous.PreviousContainerId = null;
                    docPane.Children.Add(document);
                    if (DocumentTabPinManager.IsPinned(document)) DocumentTabPinManager.MoveToFixedBoundary(document);
                }

                var activeTransient = _dockingManager.Layout.ActiveContent as LayoutAnchorable;
                foreach (var (panel, position) in _transientPanels.Values)
                    MoveTransientPanel(defaultLayout, panel, position);

                _dockingManager.Layout = defaultLayout;

                // 更新 WorkspaceManager 的引用
                WorkspaceManager.layoutRoot = defaultLayout;
                WorkspaceManager.LayoutDocumentPane = docPane;

                // 清除旧的视图文档缓存并重新创建所有视图标签页
                DockViewManagerHost.ClearViewDocuments();
                UI.Views.DockViewManager.GetInstance().ShowAllViews();

                if (activeDocument != null)
                {
                    activeDocument.IsSelected = true;
                    activeDocument.IsActive = true;
                }
                else if (activeTransient is { Root: var activeRoot } && activeRoot == defaultLayout)
                {
                    activeTransient.IsActive = true;
                }

                log.Info("主窗口布局已重置");
            }
            catch (Exception ex)
            {
                log.Warn("重置主窗口布局失败", ex);
            }
        }

        /// <summary>
        /// 按 ContentId 切换可停靠面板的可见性。
        /// 如果面板被隐藏/关闭，则显示；如果可见，则隐藏。
        /// </summary>
        public void TogglePanel(string contentId)
        {
            var anchorable = FindAnchorable(contentId);
            if (anchorable != null)
            {
                if (anchorable.IsHidden)
                {
                    MaterializeDeferredContent(anchorable);
                    anchorable.Show();
                }
                else
                    anchorable.Hide();
                return;
            }

            // 面板已关闭并从布局树中移除 — 从注册表重新添加
            if (TryGetRegisteredContent(contentId, out object? content))
            {
                var title = _panelInfoRegistry.TryGetValue(contentId, out var info) ? info.Title : contentId;
                var position = info?.Position ?? PanelPosition.Bottom;

                var newAnchorable = new LayoutAnchorable
                {
                    ContentId = contentId,
                    Title = title,
                    Content = content,
                    CanClose = true,
                    CanAutoHide = true,
                    CanFloat = true
                };

                AddAnchorableToPosition(_dockingManager.Layout, newAnchorable, position);
                newAnchorable.Show();
            }
        }

        /// <summary>
        /// 检查面板是否当前可见
        /// </summary>
        public bool IsPanelVisible(string contentId)
        {
            var anchorable = FindAnchorable(contentId);
            return anchorable != null && !anchorable.IsHidden;
        }

        /// <summary>
        /// 显示并激活指定面板。如果面板已隐藏或被关闭，则重新显示。
        /// </summary>
        public void ShowPanel(string contentId)
        {
            var anchorable = FindAnchorable(contentId);
            if (anchorable != null)
            {
                MaterializeDeferredContent(anchorable);
                if (anchorable.IsHidden)
                    anchorable.Show();
                anchorable.IsActive = true;
                return;
            }

            // Panel was closed and removed from layout tree — re-add from registry
            if (TryGetRegisteredContent(contentId, out object? content))
            {
                var title = _panelInfoRegistry.TryGetValue(contentId, out var info) ? info.Title : contentId;
                var position = info?.Position ?? PanelPosition.Bottom;

                var newAnchorable = new LayoutAnchorable
                {
                    ContentId = contentId,
                    Title = title,
                    Content = content,
                    CanClose = true,
                    CanAutoHide = true,
                    CanFloat = true
                };

                AddAnchorableToPosition(_dockingManager.Layout, newAnchorable, position);
                newAnchorable.Show();
                newAnchorable.IsActive = true;
            }
        }

        /// <summary>Opens a live tool session with a close button, outside the persistent panel registry.</summary>
        internal void ShowTransientPanel(string contentId, object content, string title, PanelPosition position, Action onClosed)
        {
            var layout = _dockingManager.Layout;
            if (_transientPanels.TryGetValue(contentId, out var existing))
            {
                if (_dockingManager.IsDetached(existing.Panel))
                {
                    _dockingManager.GetLayoutItemFromModel(existing.Panel)?.ActivateCommand.Execute(null);
                    return;
                }

                if (existing.Panel.Root != layout)
                    MoveTransientPanel(layout, existing.Panel, existing.Position);
                existing.Panel.IsActive = true;
                return;
            }

            var panel = new LayoutAnchorable
            {
                ContentId = contentId,
                Title = title,
                Content = content,
                CanClose = true,
                CanHide = false,
                CanAutoHide = false,
                CanFloat = true
            };
            panel.Closed += PanelClosed;
            AddAnchorableToPosition(layout, panel, position, dockedOnly: true);
            _transientPanels.Add(contentId, (panel, position));
            panel.IsActive = true;

            void PanelClosed(object? sender, EventArgs e)
            {
                panel.Closed -= PanelClosed;
                _transientPanels.Remove(contentId);
                panel.Content = null;
                onClosed();
            }
        }

        /// <summary>
        /// 获取所有已注册面板的 ID 列表
        /// </summary>
        public IReadOnlyList<string> GetRegisteredPanelIds()
        {
            return _panelInfoRegistry.Keys.ToList().AsReadOnly();
        }

        /// <summary>
        /// 获取所有已注册面板及其元数据，供视图菜单动态生成入口。
        /// </summary>
        public IReadOnlyList<RegisteredPanelInfo> GetRegisteredPanels()
        {
            return _panelInfoRegistry
                .Select(kvp => new RegisteredPanelInfo(kvp.Key, kvp.Value.Title, kvp.Value.Position, kvp.Value.IsDefaultVisible))
                .ToList()
                .AsReadOnly();
        }

        /// <summary>
        /// 获取面板元数据
        /// </summary>
        public PanelInfo? GetPanelInfo(string contentId)
        {
            return _panelInfoRegistry.TryGetValue(contentId, out var info) ? info : null;
        }

        private bool TryGetRegisteredContent(string contentId, out object? content)
        {
            if (!TryGetRegisteredLayoutContent(contentId, out content))
                return false;

            // Explicit show is synchronous, but AvalonDock must receive the same
            // host as layout restoration, never the host's already-parented child.
            if (content is DeferredDockContent deferredContent && deferredContent.Materialize() == null)
            {
                content = null;
                return false;
            }

            return true;
        }

        private static void MaterializeDeferredContent(LayoutAnchorable anchorable)
        {
            if (anchorable.Content is DeferredDockContent deferredContent)
                deferredContent.Materialize();
        }

        private bool TryGetRegisteredLayoutContent(string contentId, out object? content)
        {
            content = null;
            if (!_contentRegistry.TryGetValue(contentId, out DockContentRegistration? registration))
                return false;

            try
            {
                content = registration.GetForLayout(
                    elapsedMilliseconds => log.Info(
                        $"Deferred dock content '{contentId}' materialized in {elapsedMilliseconds} ms."),
                    ex => log.Warn($"Failed to create deferred dock content '{contentId}'.", ex));
                return true;
            }
            catch (Exception ex)
            {
                log.Warn($"Failed to restore dock content '{contentId}'.", ex);
                return false;
            }
        }

        /// <summary>
        /// 使用注册表中的本地化标题刷新所有面板和文档的标题。
        /// 在反序列化布局后调用，确保面板标题使用当前语言环境。
        /// </summary>
        private void RefreshTitlesFromRegistry()
        {
            foreach (var anchorable in _dockingManager.Layout.Descendents().OfType<LayoutAnchorable>())
            {
                if (anchorable.ContentId != null && _panelInfoRegistry.TryGetValue(anchorable.ContentId, out var info))
                    anchorable.Title = info.Title;
            }

            foreach (var hidden in _dockingManager.Layout.Hidden)
            {
                if (hidden.ContentId != null && _panelInfoRegistry.TryGetValue(hidden.ContentId, out var info))
                    hidden.Title = info.Title;
            }

            foreach (var doc in _dockingManager.Layout.Descendents().OfType<LayoutDocument>())
            {
                if (doc.ContentId != null && _documentRegistry.TryGetValue(doc.ContentId, out var docInfo))
                    doc.Title = docInfo.Title;
            }
        }

        private void MoveTransientPanel(LayoutRoot layout, LayoutAnchorable panel, PanelPosition position)
        {
            if (_dockingManager.IsDetached(panel))
                _dockingManager.ReattachAnchorable(panel);
            panel.Parent?.RemoveChild(panel);
            var previous = (ILayoutPreviousContainer)panel;
            previous.PreviousContainer = null;
            previous.PreviousContainerId = null;
            AddAnchorableToPosition(layout, panel, position, dockedOnly: true);
        }

        /// <summary>
        /// 根据注册的位置信息，将面板添加到布局树中正确的位置。
        /// 优先查找同位置的已有面板组，否则创建新的面板组。
        /// </summary>
        private void AddAnchorableToPosition(LayoutRoot layout, LayoutAnchorable anchorable, PanelPosition position, bool dockedOnly = false)
        {
            if (layout.RootPanel == null) return;

            // 查找同位置的已有面板，将新面板添加到同一个 Pane 中
            var samePosPane = FindPaneForPosition(layout, position, dockedOnly);
            if (samePosPane != null)
            {
                samePosPane.Children.Add(anchorable);
                return;
            }

            // 没有找到同位置的面板，创建新的 PaneGroup
            var pane = new LayoutAnchorablePane();
            pane.Children.Add(anchorable);
            var group = new LayoutAnchorablePaneGroup();

            switch (position)
            {
                case PanelPosition.Left:
                    group.DockWidth = new GridLength(DefaultSidePaneWidth);
                    layout.RootPanel.Children.Insert(0, group);
                    break;
                case PanelPosition.Right:
                    group.DockWidth = new GridLength(DefaultSidePaneWidth);
                    layout.RootPanel.Children.Add(group);
                    break;
                case PanelPosition.Bottom:
                default:
                    group.DockHeight = new GridLength(DefaultBottomPaneHeight);
                    // 底部面板插入到中央面板的 Vertical 容器中
                    var verticalPanel = layout.RootPanel.Descendents()
                        .OfType<LayoutPanel>()
                        .FirstOrDefault(p => p.Orientation == System.Windows.Controls.Orientation.Vertical);
                    if (verticalPanel != null)
                        verticalPanel.Children.Add(group);
                    else
                        layout.RootPanel.Children.Add(group);
                    break;
            }

            group.Children.Add(pane);
        }

        /// <summary>
        /// 根据位置信息查找已有的、包含同位置面板的 LayoutAnchorablePane。
        /// </summary>
        private LayoutAnchorablePane? FindPaneForPosition(LayoutRoot layout, PanelPosition position, bool dockedOnly)
        {
            ILayoutContainer container = dockedOnly ? layout.RootPanel : layout;
            foreach (var anchorable in container.Descendents().OfType<LayoutAnchorable>())
            {
                if (anchorable.ContentId is not string id)
                    continue;

                var pane = anchorable.Parent as LayoutAnchorablePane;
                if (_panelInfoRegistry.TryGetValue(id, out var info) && info.Position == position && (!dockedOnly || pane != null))
                    return pane;

                if (pane != null && !anchorable.IsFloating && _transientPanels.TryGetValue(id, out var transient) && transient.Position == position)
                {
                    return pane;
                }
            }
            return null;
        }

        /// <summary>
        /// 在布局树中按 ContentId 查找可停靠面板（包括隐藏的）
        /// </summary>
        private LayoutAnchorable? FindAnchorable(string contentId)

        {
            // 在可见布局树中搜索
            var found = _dockingManager.Layout.Descendents()
                .OfType<LayoutAnchorable>()
                .FirstOrDefault(a => a.ContentId == contentId);
            if (found != null) return found;

            // 在隐藏的可停靠面板中搜索
            foreach (var anchorable in _dockingManager.Layout.Hidden)
            {
                if (anchorable.ContentId == contentId)
                    return anchorable;
            }

            return null;
        }

        /// <summary>
        /// 确保布局树中存在 LayoutDocumentPane。
        /// 当加载的布局中所有动态文档被取消后，AvalonDock 可能移除空的 LayoutDocumentPane。
        /// 此方法会在布局树中找到合适的位置创建一个新的 LayoutDocumentPane。
        /// </summary>
        internal static LayoutDocumentPane GetOrCreateDocumentPane(LayoutRoot layout)
        {
            var existingPane = layout.RootPanel?.Descendents()
                .OfType<LayoutDocumentPane>().FirstOrDefault();
            if (existingPane != null)
                return existingPane;

            // 创建新的文档窗格
            var docPane = new LayoutDocumentPane();
            var docGroup = new LayoutDocumentPaneGroup();
            docGroup.Children.Add(docPane);

            // 添加到根面板的合适位置
            if (layout.RootPanel != null)
            {
                // 在 Vertical 子面板中查找合适位置（在面板之间）
                var verticalPanel = layout.RootPanel.Descendents()
                    .OfType<LayoutPanel>()
                    .FirstOrDefault(p => p.Orientation == System.Windows.Controls.Orientation.Vertical);

                if (verticalPanel != null)
                    verticalPanel.Children.Insert(0, docGroup);
                else
                    layout.RootPanel.Children.Insert(0, docGroup);
            }
            else
            {
                var rootPanel = new LayoutPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
                rootPanel.Children.Add(docGroup);
                layout.RootPanel = rootPanel;
            }

            if (ReferenceEquals(layout, WorkspaceManager.layoutRoot))
                WorkspaceManager.LayoutDocumentPane = docPane;
            return docPane;
        }
    }

    /// <summary>
    /// 面板默认停靠位置
    /// </summary>
    public enum PanelPosition
    {
        Bottom,
        Left,
        Right
    }

    /// <summary>
    /// 面板元数据
    /// </summary>
    public record PanelInfo(string Title, PanelPosition Position, bool IsDefaultVisible);

    /// <summary>
    /// 已注册面板的菜单展示信息
    /// </summary>
    public record RegisteredPanelInfo(string ContentId, string Title, PanelPosition Position, bool IsDefaultVisible);

    /// <summary>
    /// 文档元数据
    /// </summary>
    public record DocumentInfo(string Title, bool CanClose);

    internal sealed class DockContentRegistration
    {
        private readonly Lazy<object> _content;
        private readonly bool _isDeferred;
        private DeferredDockContent? _deferredContent;

        private DockContentRegistration(Func<object> contentFactory, bool isDeferred)
        {
            _content = new Lazy<object>(contentFactory);
            _isDeferred = isDeferred;
        }

        public bool IsValueCreated => _content.IsValueCreated;

        public object GetOrCreate() => _content.Value;

        public object GetForLayout(Action<long> materialized, Action<Exception> materializationFailed) =>
            _isDeferred
                // Keep the cached panel under one logical parent across layout
                // replacement and close/reopen; only its stable host is docked.
                ? _deferredContent ??= new DeferredDockContent(GetOrCreate, materialized, materializationFailed)
                : GetOrCreate();

        public static DockContentRegistration FromContent(object content)
        {
            ArgumentNullException.ThrowIfNull(content);
            return new DockContentRegistration(() => content, isDeferred: false);
        }

        public static DockContentRegistration FromFactory(string contentId, Func<object> contentFactory)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(contentId);
            ArgumentNullException.ThrowIfNull(contentFactory);
            return new DockContentRegistration(() =>
                contentFactory() ?? throw new InvalidOperationException($"Panel content factory returned null for '{contentId}'."),
                isDeferred: true);
        }
    }

    /// <summary>
    /// Keeps factory-backed layout content lightweight until the restored panel is
    /// actually visible. ApplicationIdle runs after WPF's render priority, so a
    /// visible heavyweight panel no longer delays the main window's first frame.
    /// </summary>
    internal sealed class DeferredDockContent : ContentControl, IDockPanelTitleActionProvider
    {
        private readonly Func<object> _contentFactory;
        private readonly Action<long> _materialized;
        private readonly Action<Exception> _materializationFailed;
        private readonly ObservableCollection<DockPanelTitleAction> _titleActions = [];
        private INotifyCollectionChanged? _sourceTitleActions;
        private bool _isScheduled;
        private bool _materializationAttempted;

        public IReadOnlyList<DockPanelTitleAction> TitleActions => _titleActions;

        public DeferredDockContent(
            Func<object> contentFactory,
            Action<long> materialized,
            Action<Exception> materializationFailed)
        {
            _contentFactory = contentFactory;
            _materialized = materialized;
            _materializationFailed = materializationFailed;
            Loaded += (_, _) => ScheduleMaterialization();
            IsVisibleChanged += (_, _) => ScheduleMaterialization();
        }

        internal object? Materialize()
        {
            if (_materializationAttempted)
                return Content;

            _materializationAttempted = true;
            Stopwatch stopwatch = Stopwatch.StartNew();
            try
            {
                Content = _contentFactory();
                SynchronizeTitleActions();
                stopwatch.Stop();
                _materialized(stopwatch.ElapsedMilliseconds);
            }
            catch (Exception ex)
            {
                stopwatch.Stop();
                _materializationFailed(ex);
            }

            return Content;
        }

        private void SynchronizeTitleActions()
        {
            if (_sourceTitleActions != null)
                _sourceTitleActions.CollectionChanged -= SourceTitleActions_CollectionChanged;

            _sourceTitleActions = null;
            _titleActions.Clear();
            if (Content is not IDockPanelTitleActionProvider provider)
                return;

            foreach (DockPanelTitleAction action in provider.TitleActions)
                _titleActions.Add(action);

            if (provider.TitleActions is INotifyCollectionChanged observable)
            {
                _sourceTitleActions = observable;
                _sourceTitleActions.CollectionChanged += SourceTitleActions_CollectionChanged;
            }
        }

        private void SourceTitleActions_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
            => SynchronizeTitleActions();

        private void ScheduleMaterialization()
        {
            if (_materializationAttempted || _isScheduled || !IsLoaded || !IsVisible)
                return;

            _isScheduled = true;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _isScheduled = false;
                if (IsLoaded && IsVisible)
                    Materialize();
            }), DispatcherPriority.ApplicationIdle);
        }
    }
}
