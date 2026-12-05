using AvalonDock.Layout;
using ColorVision.UI.Views;
using log4net;
using System.Runtime.CompilerServices;
using System.Windows.Controls;

namespace ColorVision.Solution.Workspace
{
    /// <summary>
    /// AvalonDock 文档宿主。
    /// 为 DockViewManager 单例提供 AvalonDock LayoutDocument 的创建/切换回调。
    /// 在 MainWindow 初始化时调用 Initialize() 注册回调。
    /// </summary>
    public static class DockViewManagerHost
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(DockViewManagerHost));

        /// <summary>
        /// 动态获取当前文档窗格。
        /// LoadLayout 可能替换整个布局树，因此不能缓存旧的引用。
        /// </summary>
        private static LayoutDocumentPane DocumentPane => WorkspaceManager.LayoutDocumentPane;

        /// <summary>
        /// 控件 → LayoutDocument 的映射
        /// </summary>
        private static readonly Dictionary<Control, LayoutDocument> _viewDocuments = new();
        private static readonly ConditionalWeakTable<LayoutDocument, EventHandler> _boundDocuments = new();

        private static int _viewCounter;

        /// <summary>
        /// 初始化 DockViewManager 回调。在 MainWindow 初始化时调用。
        /// </summary>
        public static void Initialize()
        {
            var manager = DockViewManager.GetInstance();

            manager.ActiveViewHandler = control =>
            {
                var doc = EnsureDocument(control);
                ShowDocument(doc);
            };

            manager.SelectViewHandler = control =>
            {
                var doc = EnsureDocument(control);
                SelectDocument(doc);
            };

            manager.ViewAddedHandler = control => EnsureDocument(control);
            manager.ViewRemovedHandler = RemoveDocument;
            manager.ViewTitleChangedHandler = (control, title) =>
            {
                if (_viewDocuments.TryGetValue(control, out var document))
                {
                    document.Title = title;
                    document.ContentId = manager.GetViewIdentity(control) ?? document.ContentId;
                }
            };

            manager.ShowAllViewsHandler = () =>
            {
                foreach (var control in manager.Views.Where(manager.IsViewVisible))
                {
                    EnsureDocument(control);
                }
            };
        }

        /// <summary>
        /// 清除所有缓存的视图文档映射。
        /// 在布局重置或重新加载后调用，确保旧的 LayoutDocument 引用不会阻止重建。
        /// </summary>
        public static void ClearViewDocuments()
        {
            foreach (var document in _viewDocuments.Values)
                if (!ReferenceEquals(document.Root, DocumentPane.Root)) document.Content = null;
            _viewDocuments.Clear();
            _viewCounter = 0;
        }

        /// <summary>
        /// 确保视图控件有对应的 LayoutDocument。如果没有则创建。
        /// </summary>
        private static LayoutDocument EnsureDocument(Control control)
        {
            if (_viewDocuments.TryGetValue(control, out var existing) && ReferenceEquals(existing.Root, DocumentPane.Root))
            {
                // 已创建，确保可见
                return existing;
            }

            string? identity = DockViewManager.GetInstance().GetViewIdentity(control);
            var restored = identity == null ? null : (DocumentPane.Root as LayoutRoot)?.Descendents().OfType<LayoutDocument>()
                .FirstOrDefault(document => document.ContentId == identity && ReferenceEquals(document.Content, control));
            if (restored != null)
            {
                if (DockViewManager.GetInstance().ViewTitles.TryGetValue(control, out string? title)) restored.Title = title;
                BindDocument(control, restored);
                return restored;
            }

            return CreateDocumentForView(control);
        }

        /// <summary>
        /// 为视图控件创建 LayoutDocument 并添加到文档窗格。
        /// </summary>
        private static LayoutDocument CreateDocumentForView(Control control)
        {
            DetachFromParent(control);

            _viewCounter++;
            string title = $"View {_viewCounter}";
            var manager = DockViewManager.GetInstance();
            if (manager.ViewTitles.TryGetValue(control, out var registeredTitle) && !string.IsNullOrEmpty(registeredTitle))
                title = registeredTitle;

            string contentId = manager.GetViewIdentity(control) ?? $"DockView_{_viewCounter}";

            var doc = new LayoutDocument
            {
                Title = title,
                ContentId = contentId,
                Content = control,
                CanClose = true,
                CanFloat = true
            };

            BindDocument(control, doc);
            DocumentPane.Children.Add(doc);

            log.Debug($"DockViewManagerHost: 创建视图文档 '{title}' (ContentId={contentId})");
            return doc;
        }

        private static void BindDocument(Control control, LayoutDocument doc)
        {
            _viewDocuments[control] = doc;
            if (_boundDocuments.TryGetValue(doc, out _)) return;
            // Closing can be cancelled. Retire only the current document, never an old layout's model.
            void OnClosed(object? sender, EventArgs e)
            {
                doc.Closed -= OnClosed;
                _boundDocuments.Remove(doc);
                if (!_viewDocuments.TryGetValue(control, out var current) || !ReferenceEquals(current, doc))
                {
                    doc.Content = null;
                    return;
                }
                _viewDocuments.Remove(control);
                try
                {
                    DockViewManager.GetInstance().CloseView(control);
                }
                finally
                {
                    doc.Content = null;
                }
            }
            _boundDocuments.Add(doc, OnClosed);
            doc.Closed += OnClosed;
        }

        internal static bool TryRestoreView(string contentId, out Control? control)
        {
            if (!DockViewManager.GetInstance().TryGetViewForLayout(contentId, out control)) return false;
            if (_viewDocuments.Remove(control!, out var previous)) previous.Content = null;
            DetachFromParent(control!);
            return true;
        }

        /// <summary>
        /// 移除视图对应的文档并断开文档对控件的引用。
        /// </summary>
        private static void RemoveDocument(Control control)
        {
            if (!_viewDocuments.Remove(control, out LayoutDocument? document))
                return;

            try
            {
                if (document.Parent != null)
                    document.Close();

                // Device visibility and retirement are authoritative even if the tab's close was cancelled.
                if (document.Parent is { } parent)
                {
                    var root = document.Root;
                    parent.RemoveChild(document);
                    root?.CollectGarbage();
                }
            }
            finally
            {
                if (_boundDocuments.TryGetValue(document, out var onClosed))
                {
                    document.Closed -= onClosed;
                    _boundDocuments.Remove(document);
                }
                document.Content = null;
            }
        }

        /// <summary>
        /// 显示 LayoutDocument（如果已关闭，重新添加到窗格）
        /// </summary>
        private static void ShowDocument(LayoutDocument doc)
        {
            if (doc.Parent == null)
                DocumentPane.Children.Add(doc);
            doc.IsActive = true;
        }

        /// <summary>
        /// 仅切换可见标签页，不激活（不抢焦点）
        /// </summary>
        private static void SelectDocument(LayoutDocument doc)
        {
            if (doc.Parent == null)
                DocumentPane.Children.Add(doc);
            if (doc.Parent is LayoutDocumentPane pane)
                pane.SelectedContentIndex = pane.IndexOf(doc);
        }

        /// <summary>
        /// 从父容器中安全移除控件
        /// </summary>
        private static void DetachFromParent(Control control)
        {
            if (control.Parent is System.Windows.Controls.Panel panel)
                panel.Children.Remove(control);
        }
    }
}
