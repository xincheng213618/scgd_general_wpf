using System.Runtime.CompilerServices;
using System.Windows.Controls;

namespace ColorVision.UI.Views
{
    /// <summary>
    /// 视图管理器（单例）。
    /// 管理所有视图控件的注册和激活。
    /// 控件无需实现 IView，直接传入 UserControl 即可。
    /// AvalonDock 的文档创建由 ActiveViewHandler 回调完成（在主窗口初始化时设置）。
    /// </summary>
    public class DockViewManager
    {
        private static DockViewManager _instance;
        private static readonly object _locker = new();
        public static DockViewManager GetInstance() { lock (_locker) { return _instance ??= new DockViewManager(); } }

        /// <summary>
        /// 已注册的视图控件列表
        /// </summary>
        public List<Control> Views { get; } = new();

        /// <summary>
        /// 视图控件 → 标题的映射（由 AddViewConfig 设置）
        /// </summary>
        public Dictionary<Control, string> ViewTitles { get; } = new();

        private readonly List<DockViewRegistration> _registrations = new();
        private readonly Dictionary<Control, string> _viewIdentities = new();
        private readonly Dictionary<Control, bool> _legacyVisibility = new();
        private readonly ConditionalWeakTable<Control, DockViewRegistration> _viewOwners = new();

        public void SetViewIdentity(Control control, string persistenceKey)
        {
            ArgumentNullException.ThrowIfNull(control);
            ArgumentException.ThrowIfNullOrWhiteSpace(persistenceKey);
            _viewIdentities[control] = "DockView:" + persistenceKey;
        }

        public string? GetViewIdentity(Control control) => _viewIdentities.GetValueOrDefault(control);

        internal void SetViewOwner(Control control, DockViewRegistration registration) => _viewOwners.Add(control, registration);

        public bool IsViewVisible(Control control) => _viewOwners.TryGetValue(control, out DockViewRegistration? registration)
            ? registration.IsVisible && ReferenceEquals(registration.Current, control)
            : _legacyVisibility.GetValueOrDefault(control, true);

        internal void SetViewVisibility(Control control, bool isVisible)
        {
            bool previous = _legacyVisibility.GetValueOrDefault(control, true);
            _legacyVisibility[control] = isVisible;
            if (previous == isVisible || !Views.Contains(control)) return;
            if (isVisible) ViewAddedHandler?.Invoke(control);
            else
            {
                if (ReferenceEquals(LastActiveView, control)) LastActiveView = null;
                ViewRemovedHandler?.Invoke(control);
            }
        }

        /// <summary>Applies display-control visibility without activating another document.</summary>
        public void SetViewVisibility(string persistenceKey, bool isVisible)
        {
            foreach (var registration in _registrations.Where(item => item.PersistenceKey == persistenceKey).ToArray())
            {
                bool previous = registration.IsVisible;
                registration.IsVisible = isVisible;
                if (isVisible && !previous)
                {
                    Control control = registration.GetOrCreate();
                    SetViewTitle(control, registration.Title);
                    AddView(control);
                }
            }
            foreach (Control control in _legacyVisibility.Keys.Where(control => GetViewIdentity(control) == "DockView:" + persistenceKey).ToArray())
                SetViewVisibility(control, isVisible);
        }

        public bool TryGetViewForLayout(string contentId, out Control? control)
        {
            control = null;
            var registrations = _registrations.Where(item => !string.IsNullOrWhiteSpace(item.PersistenceKey)
                && "DockView:" + item.PersistenceKey == contentId).ToArray();
            if (registrations.Length > 1) return false;
            if (registrations.Length == 1 && !registrations[0].IsVisible) return false;
            var candidates = _viewIdentities.Where(item => item.Value == contentId).Select(item => item.Key).ToArray();
            if (candidates.Length > 1) return false;
            if (candidates.Length == 1)
            {
                if (!IsViewVisible(candidates[0])) return false;
                control = candidates[0];
                return true;
            }
            if (registrations.Length != 1) return false;
            control = registrations[0].GetOrCreate();
            SetViewTitle(control, registrations[0].Title);
            return true;
        }

        public void RegisterView(DockViewRegistration registration)
        {
            if (!registration.IsDisposed && !_registrations.Contains(registration)) _registrations.Add(registration);
        }

        internal void UnregisterView(DockViewRegistration registration) => _registrations.Remove(registration);

        public void OpenView(DockViewRegistration registration)
        {
            if (registration.IsDisposed) return;
            RegisterView(registration);
            if (!registration.IsVisible) return;
            Control control = registration.GetOrCreate();
            SetViewTitle(control, registration.Title);
            ActiveView(control);
        }

        public void CloseView(Control control)
        {
            _registrations.FirstOrDefault(item => ReferenceEquals(item.Current, control))?.Release();
        }

        /// <summary>
        /// 上一次激活的视图控件
        /// </summary>
        public Control? LastActiveView { get; set; }

        /// <summary>
        /// 激活视图的回调（由主窗口初始化时设置，实现 AvalonDock 文档创建/切换）
        /// </summary>
        public Action<Control>? ActiveViewHandler { get; set; }

        /// <summary>
        /// 仅切换可见标签页但不激活（不抢焦点）的回调
        /// </summary>
        public Action<Control>? SelectViewHandler { get; set; }

        /// <summary>
        /// 新视图注册后的回调。用于宿主在延迟创建视图时补建文档标签页。
        /// </summary>
        public Action<Control>? ViewAddedHandler { get; set; }

        /// <summary>
        /// 视图移除后的回调。用于宿主同步移除已创建的文档标签页。
        /// </summary>
        public Action<Control>? ViewRemovedHandler { get; set; }

        /// <summary>
        /// 视图标题注册或更新后的回调。
        /// </summary>
        public Action<Control, string>? ViewTitleChangedHandler { get; set; }

        /// <summary>
        /// 将所有已注册视图创建为文档标签页的回调
        /// </summary>
        public Action? ShowAllViewsHandler { get; set; }

        private DockViewManager()
        {
        }

        /// <summary>
        /// 注册视图控件
        /// </summary>
        public int AddView(Control control)
        {
            if (control == null || (!IsViewVisible(control) && !_legacyVisibility.ContainsKey(control))) return -1;
            if (Views.Contains(control)) return Views.IndexOf(control);
            Views.Add(control);
            if (IsViewVisible(control)) ViewAddedHandler?.Invoke(control);
            return Views.IndexOf(control);
        }

        /// <summary>
        /// 注册视图控件到指定位置
        /// </summary>
        public int AddView(int index, Control control)
        {
            if (control == null || (!IsViewVisible(control) && !_legacyVisibility.ContainsKey(control))) return -1;
            if (Views.Contains(control)) return Views.IndexOf(control);
            Views.Insert(Math.Clamp(index, 0, Views.Count), control);
            if (IsViewVisible(control)) ViewAddedHandler?.Invoke(control);
            return Views.IndexOf(control);
        }

        /// <summary>
        /// 设置视图标题，并同步已创建的文档标签页。
        /// </summary>
        public void SetViewTitle(Control control, string title)
        {
            if (control == null || string.IsNullOrEmpty(title))
                return;

            ViewTitles[control] = title;
            ViewTitleChangedHandler?.Invoke(control, title);
        }

        /// <summary>
        /// 移除视图控件
        /// </summary>
        public void RemoveView(Control control)
        {
            if (control == null)
                return;

            Views.Remove(control);
            ViewTitles.Remove(control);
            _viewIdentities.Remove(control);
            _legacyVisibility.Remove(control);
            if (ReferenceEquals(LastActiveView, control))
                LastActiveView = null;
            ViewRemovedHandler?.Invoke(control);
        }

        /// <summary>
        /// 激活指定视图控件的标签页
        /// </summary>
        public void ActiveView(Control control)
        {
            if (!IsViewVisible(control)) return;
            if (!Views.Contains(control))
                AddView(control);
            ActiveViewHandler?.Invoke(control);
            LastActiveView = control;
        }

        /// <summary>
        /// 将所有已注册视图创建为文档标签页
        /// </summary>
        public void ShowAllViews()
        {
            foreach (var registration in _registrations.ToArray())
            {
                if (!registration.IsVisible) continue;
                Control control = registration.GetOrCreate();
                SetViewTitle(control, registration.Title);
                AddView(control);
            }
            ShowAllViewsHandler?.Invoke();
        }

        /// <summary>
        /// 当前活动视图控件变更时触发。参数为当前激活的控件，若无已注册视图处于活动状态则为 null。
        /// </summary>
        public event Action<Control?>? ActiveViewChanged;

        public void RaiseActiveViewChanged(Control? control)
        {
            if (control != null)
                LastActiveView = control;
            ActiveViewChanged?.Invoke(control);
        }

        /// <summary>
        /// 仅切换到指定视图的标签页，不激活（不抢焦点）
        /// </summary>
        public void SelectView(Control control)
        {
            if (!IsViewVisible(control)) return;
            if (!Views.Contains(control))
                AddView(control);
            SelectViewHandler?.Invoke(control);
            LastActiveView = control;
        }

        /// <summary>
        /// 激活上一次显示的视图
        /// </summary>
        public void ActivateLastView()
        {
            if (LastActiveView != null && IsViewVisible(LastActiveView))
                ActiveViewHandler?.Invoke(LastActiveView);
        }
    }
}
