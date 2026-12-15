#pragma warning disable CA1720,CA1822,CA1854,CS8619
using ColorVision.UI.HotKey;
using log4net;
using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace ColorVision.UI.Menus
{
    /// <summary>
    /// Identifies a menu contribution without conflating equal GuidIds that belong to different windows.
    /// </summary>
    public readonly record struct MenuItemScopeKey(string TargetName, string GuidId);

    public partial class MenuManager : IMenuService
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(MenuManager));
        private static MenuManager _instance;
        private static readonly object _locker = new();
        public static readonly DependencyProperty HideKeyboardCuesProperty = DependencyProperty.RegisterAttached(
            "HideKeyboardCues", typeof(bool), typeof(MenuManager), new PropertyMetadata(false));
        public static MenuManager GetInstance() { lock (_locker) { return _instance ??= new MenuManager(); } }

        public static bool GetHideKeyboardCues(DependencyObject target) => (bool)target.GetValue(HideKeyboardCuesProperty);

        public static void SetHideKeyboardCues(DependencyObject target, bool value) => target.SetValue(HideKeyboardCuesProperty, value);

        public HashSet<string> FilteredGuids { get; } = new();
        public Dictionary<string, int> OrderOverrides { get; } = new();
        public Dictionary<string, string> OwnerGuidOverrides { get; } = new();
        public HashSet<MenuItemScopeKey> ScopedFilteredItems { get; } = new();
        public Dictionary<MenuItemScopeKey, int> ScopedOrderOverrides { get; } = new();
        public Dictionary<MenuItemScopeKey, string> ScopedOwnerGuidOverrides { get; } = new();

        private readonly List<MenuRegistration> _menuRegistrations = new();
        private readonly Dictionary<Menu, List<MenuItem>> _menuBackups = new();

        /// <param name="AttributeTypes">Types decorated with <see cref="MenuItemAttribute"/> that do NOT
        /// already implement <see cref="IMenuItem"/> or <see cref="IMenuItemProvider"/>.
        /// These are handled via the lazy-loading path.</param>
        private sealed record MenuTypeSnapshot(Type[] ItemTypes, Type[] ProviderTypes, Type[] AttributeTypes);

        private volatile MenuTypeSnapshot? _typeSnapshot;
        private int _typeSnapshotGeneration;
        private readonly object _typeCacheLock = new();
        private readonly object _typeSnapshotPublicationLock = new();

        private readonly IAssemblyService _assemblies;
        public long Revision { get; private set; }

        private MenuManager() : this(AssemblyHandler.GetInstance()) => MenuService.SetInstance(this);

        internal MenuManager(IAssemblyService assemblies)
        {
            _assemblies = assemblies;
            _assemblies.AssembliesChanged += (_, _) =>
            {
                lock (_typeSnapshotPublicationLock)
                {
                    _typeSnapshotGeneration++;
                    _typeSnapshot = null;
                }
            };
        }

        public int GetEffectiveOrder(IMenuItem mi)
        {
            if (mi.GuidId == null)
                return mi.Order;

            var key = CreateScopeKey(mi);
            if (ScopedOrderOverrides.TryGetValue(key, out int scopedOrder))
                return scopedOrder;

            return OrderOverrides.TryGetValue(mi.GuidId, out int order) ? order : mi.Order;
        }

        public string? GetEffectiveOwnerGuid(IMenuItem mi)
        {
            if (mi.GuidId == null)
                return mi.OwnerGuid;

            var key = CreateScopeKey(mi);
            if (ScopedOwnerGuidOverrides.TryGetValue(key, out string? scopedOwnerGuid))
                return scopedOwnerGuid;

            return OwnerGuidOverrides.TryGetValue(mi.GuidId, out string? ownerGuid) ? ownerGuid : mi.OwnerGuid;
        }

        public void AddFilteredGuid(string guid) => FilteredGuids.Add(guid);
        public void AddFilteredGuids(IEnumerable<string> guids)
        {
            if (guids == null) return;
            foreach (var guid in guids) FilteredGuids.Add(guid);
        }
        public void AddFilteredGuids(params string[] guids)
        {
            if (guids == null) return;
            foreach (var guid in guids) FilteredGuids.Add(guid);
        }

        /// <summary>
        /// 核心加载方法：为指定的窗口(TargetName)和具体的 Menu 控件加载菜单
        /// </summary>
        public void LoadMenuForWindow(string targetName, Menu targetMenuControl)
        {
            LoadMenuForWindow(targetName, targetMenuControl, null);
        }

        /// <summary>
        /// 核心加载方法：为指定的窗口(TargetName)和具体的 Menu 控件加载菜单，
        /// 并允许调用方按声明类型进一步过滤菜单来源。
        /// </summary>
        public void LoadMenuForWindow(string targetName, Menu targetMenuControl, Func<Type, bool>? typeFilter)
        {
            Stopwatch totalStopwatch = Stopwatch.StartNew();
            Stopwatch phaseStopwatch = Stopwatch.StartNew();
            EnsureTypeCaches();
            long typeDiscoveryMilliseconds = phaseStopwatch.ElapsedMilliseconds;

            RegisterMenu(targetName, targetMenuControl, typeFilter);
            if (!_menuBackups.ContainsKey(targetMenuControl))
            {
                var backups = targetMenuControl.Items.OfType<MenuItem>().ToList();
                _menuBackups[targetMenuControl] = backups;
                foreach (var item in backups)
                {
                    targetMenuControl.Items.Remove(item);
                }
            }

            log.Info($"LoadMenuForWindow for target: {targetName}");
            targetMenuControl.Items.Clear();

            phaseStopwatch.Restart();
            var windowSpecificItems = GetWindowSpecificItems(targetName, typeFilter);
            long itemDiscoveryMilliseconds = phaseStopwatch.ElapsedMilliseconds;
            var byOwner = windowSpecificItems.ToLookup(entry => entry.OwnerGuid, StringComparer.Ordinal);
            var rootMenuItems = byOwner[MenuItemConstants.Menu].OrderBy(entry => entry.Order).ToList();

            phaseStopwatch.Restart();
            bool hideSelectedKeyboardCues = GetHideKeyboardCues(targetMenuControl);
            foreach (var mi in rootMenuItems)
            {
                bool hideKeyboardCues = hideSelectedKeyboardCues
                    && mi.GuidId is MenuItemConstants.Help or MenuItemConstants.View or MenuItemConstants.Tool;
                var menuItem = CreateMenuItem(mi, hideKeyboardCues);
                if (menuItem == null)
                    continue;

                targetMenuControl.Items.Add(menuItem);
                if (mi.GuidId != null)
                {
                    AddChildMenuItems(menuItem, mi.GuidId, byOwner);
                }
            }

            foreach (var item in _menuBackups[targetMenuControl])
            {
                if (!targetMenuControl.Items.OfType<MenuItem>().Any(m => m.Header?.ToString() == item.Header?.ToString()))
                {
                    targetMenuControl.Items.Add(item);
                }
            }

            Revision++;
            totalStopwatch.Stop();
            log.Info($"LoadMenuForWindow completed for target: {targetName}. " +
                $"Items={windowSpecificItems.Count}, Roots={rootMenuItems.Count}, " +
                $"TypeDiscovery={typeDiscoveryMilliseconds}ms, ItemDiscovery={itemDiscoveryMilliseconds}ms, " +
                $"TreeBuild={phaseStopwatch.ElapsedMilliseconds}ms, Total={totalStopwatch.ElapsedMilliseconds}ms.");
        }

        public void UnregisterMenu(Menu menu)
        {
            foreach (var registration in _menuRegistrations.Where(r => ReferenceEquals(r.Menu, menu)).ToList())
            {
                registration.Detach();
                _menuRegistrations.Remove(registration);
            }

            if (_menuBackups.Remove(menu)) Revision++;
        }

        private void RegisterMenu(string targetName, Menu targetMenuControl, Func<Type, bool>? typeFilter)
        {
            var registration = _menuRegistrations.FirstOrDefault(r => ReferenceEquals(r.Menu, targetMenuControl));
            if (registration != null)
            {
                registration.Update(targetName, typeFilter);
                return;
            }

            _menuRegistrations.Add(new MenuRegistration(this, targetName, targetMenuControl, typeFilter));
        }

        private void AddChildMenuItems(MenuItem parent, string ownerGuid, ILookup<string?, MenuContribution> byOwner, HashSet<string>? visited = null)
        {
            visited ??= new HashSet<string>(StringComparer.Ordinal);
            if (!visited.Add(ownerGuid)) return;

            bool hideKeyboardCues = GetHideKeyboardCues(parent);
            var children = byOwner[ownerGuid].OrderBy(entry => entry.Order);

            int? previousOrder = null;
            foreach (var mi in children)
            {
                if (mi.GuidId != null && visited.Contains(mi.GuidId))
                    continue;

                var menuItem = CreateMenuItem(mi, hideKeyboardCues);
                if (menuItem == null)
                    continue;

                // 自动添加分隔符
                int order = mi.Order;
                if (previousOrder is int precedingOrder
                    && order - precedingOrder > 4
                    && menuItem.Visibility == Visibility.Visible)
                {
                    parent.Items.Add(new Separator());
                }

                parent.Items.Add(menuItem);
                previousOrder = order;

                if (mi.GuidId != null)
                    AddChildMenuItems(menuItem, mi.GuidId, byOwner, visited);
            }

            visited.Remove(ownerGuid);
        }

        /// <summary>
        /// 刷新指定 Guid 下的子菜单 (实现 IMenuService)
        /// 现在会遍历所有已注册窗口，刷新它们包含该 Guid 的菜单节点
        /// </summary>
        public void RefreshMenuItemsByGuid(string ownerGuid)
        {
            foreach (var registration in _menuRegistrations.ToList())
            {
                var targetName = registration.TargetName;
                var targetMenuControl = registration.Menu;
                var typeFilter = registration.TypeFilter;

                var parentMenuItem = FindMenuItemByGuid(ownerGuid, targetMenuControl.Items);
                if (parentMenuItem == null) continue;

                var windowSpecificItems = GetWindowSpecificItems(targetName, typeFilter);
                var byOwner = windowSpecificItems.ToLookup(entry => entry.OwnerGuid, StringComparer.Ordinal);
                parentMenuItem.Items.Clear();
                AddChildMenuItems(parentMenuItem, ownerGuid, byOwner);
                Revision++;
            }
        }

        private MenuItem? FindMenuItemByGuid(string guid, ItemCollection items)
        {
            foreach (var obj in items)
            {
                if (obj is not MenuItem menu) continue;
                try
                {
                    // Pre-existing host controls may carry an IMenuItem tag without a discovered contribution.
                    string? id = _renderedItems.TryGetValue(menu, out var entry) ? entry.GuidId : (menu.Tag as IMenuItem)?.GuidId;
                    if (id == guid) return menu;
                }
                catch (Exception ex)
                {
                    log.Warn("Read existing menu identity failed.", ex);
                }
                var found = FindMenuItemByGuid(guid, menu.Items);
                if (found != null) return found;
            }
            return null;
        }

        private MenuItem? CreateMenuItem(MenuContribution entry, bool hideKeyboardCues)
        {
            IMenuItem mi = entry.Item;
            try
            {
                var menuItem = new MenuItem
                {
                    Header = hideKeyboardCues ? MenuHeader.WithHiddenAccessKey(mi.Header) : mi.Header,
                    Icon = mi.Icon,
                    InputGestureText = hideKeyboardCues ? string.Empty : mi.InputGestureText,
                    Command = entry.Command,
                    Tag = mi,
                    IsCheckable = mi.IsChecked.HasValue,
                    IsChecked = mi.IsChecked ?? false,
                    Visibility = mi.Visibility,
                };
                if (hideKeyboardCues)
                {
                    SetHideKeyboardCues(menuItem, true);
                    if (menuItem.Header is MenuHeader header)
                        AutomationProperties.SetName(menuItem, header.Text);
                }
                else if (mi is IHotKey)
                    HotkeyMenuGestureBinding.Attach(menuItem, mi, HotkeyService.GetInstance().HotKeys);
#if DEBUG
                menuItem.ToolTip = $"Class: {mi.GetType().Name}\nAssembly: {mi.GetType().Assembly.GetName().Name}";
#endif
                _renderedItems.Add(menuItem, entry);
                return menuItem;
            }
            catch (Exception ex)
            {
                log.Warn($"Skipped menu item from {entry.SourceType.FullName} ({entry.SourceType.Assembly.GetName().Name}).", ex);
                return null;
            }
        }

        /// <summary>
        /// 重新构建所有已注册窗口的菜单
        /// </summary>
        public void RebuildAllMenus()
        {
            foreach (var registration in _menuRegistrations.ToList())
            {
                LoadMenuForWindow(registration.TargetName, registration.Menu, registration.TypeFilter);
            }
        }
    }
}
