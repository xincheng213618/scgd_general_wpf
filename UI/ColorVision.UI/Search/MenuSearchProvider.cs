using ColorVision.UI.Menus;
using ColorVision.UI.HotKey;
using ColorVision.UI.Menus.Base.File;
using log4net;
using System.IO;
using System.Windows;

namespace ColorVision.UI.Search
{
    public class MenuSearchProvider: ISearchProvider
    {
        private static readonly ILog Log = LogManager.GetLogger(typeof(MenuSearchProvider));
        public MenuSearchProvider() { }

        public IEnumerable<ISearch> GetSearchItems()
        {
            MenuManager manager = MenuManager.GetInstance();
            return CreateItems(manager.GetAllMenuItemsFiltered(), manager.GetEffectiveOwnerGuid);
        }

        internal static IEnumerable<SearchMeta> CreateItems(IEnumerable<IMenuItem> items, Func<IMenuItem, string?> getOwner)
        {
            var parents = new Dictionary<MenuItemScopeKey, (string Title, string? Owner)>();
            var actions = new List<(SearchMeta Search, string Target, string? Owner)>();
            foreach (var item in items)
            {
                try
                {
                    if (!IsVisible(item)) continue;
                    string? owner = getOwner(item);
                    if (item.GuidId != null)
                        parents.TryAdd(new(item.TargetName, item.GuidId), (item.Header!, owner));
                    SearchMeta? search = CreateSearchItem(item, owner);
                    if (search != null) actions.Add((search, item.TargetName, owner));
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    Log.Warn($"Read search menu metadata failed: {item.GetType().FullName}", exception);
                }
            }

            // Discovery order is not hierarchical. Resolve the path only from visible
            // parents in this window, following scoped menu customizations and global roots.
            foreach (var (search, target, owner) in actions)
            {
                var path = new Stack<string>();
                var visited = new HashSet<string>(StringComparer.Ordinal);
                string? id = owner;
                string otherTarget = target == MenuItemConstants.GlobalTarget ? MenuItemConstants.MainWindowTarget : MenuItemConstants.GlobalTarget;
                while (!string.IsNullOrEmpty(id) && id != MenuItemConstants.Menu && visited.Add(id))
                {
                    if (!parents.TryGetValue(new(target, id), out var parent)
                        && !parents.TryGetValue(new(otherTarget, id), out parent)) break;
                    path.Push(SearchResultItem.CleanTitle(parent.Title));
                    id = parent.Owner;
                }
                if (path.Count > 0)
                {
                    search.Context = string.Join(" › ", path);
                    search.Aliases = [.. search.Aliases, search.Context];
                }
                yield return search;
            }
        }

        private static bool IsVisible(IMenuItem item) =>
            item.TargetName is MenuItemConstants.MainWindowTarget or MenuItemConstants.GlobalTarget
            && item.Visibility == Visibility.Visible && !string.IsNullOrWhiteSpace(item.Header);

        private static bool IsEmptyGroup(IMenuItem item)
        {
            // MenuItemBase supplies a command even for group headers whose Execute is empty.
            // Routed commands and custom RelayCommand getters are actions in their own right.
            if (item is not MenuItemBase) return false;
            Type type = item.GetType();
            return type.GetMethod(nameof(MenuItemBase.Execute), Type.EmptyTypes)?.DeclaringType == typeof(MenuItemBase)
                && type.GetProperty(nameof(MenuItemBase.Command))?.DeclaringType == typeof(MenuItemBase)
                && type.GetProperty(nameof(MenuItemBase.RelayCommand))?.DeclaringType == typeof(MenuItemBase)
                && type.GetInterfaceMap(typeof(IMenuItem)).TargetMethods.Any(method =>
                    method.DeclaringType == typeof(MenuItemBase) && method.Name == "get_Command");
        }

        internal static SearchMeta? CreateSearchItem(IMenuItem item, string? owner = null)
        {
            if (!IsVisible(item) || (owner ?? item.OwnerGuid) == MenuItemConstants.Menu || IsEmptyGroup(item)
                || item.Command is not { } command) return null;

            HotKeys presentation = new() { Name = item.Header! };
            string? actionId = null;
            if (item is IHotKey provider)
            {
                presentation = provider.HotKeys;
                actionId = !string.IsNullOrWhiteSpace(presentation.Id) ? presentation.Id
                    : item is IHotkeyProvider ? null : item.GetType().FullName ?? item.GetType().Name;
            }
            HotkeyPresentationInfo info = HotkeyPresentation.For(HotkeyPresentation.Enrich(presentation, item));
            string id = $"menu:{item.TargetName}:{item.GuidId ?? item.GetType().FullName}";
            string label = SearchResultItem.CleanTitle(item.Header!);
            var (title, description, aliases) = SearchMenuPresentation.For(id, label, info);
            if (item.OwnerGuid == "MenuRecentWorkspace" && item.GuidId is { } path && Path.IsPathFullyQualified(path))
            {
                // The menu header also contains a numeric access key, pin, kind and full path.
                // Use the original path to keep literal underscores intact.
                string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
                title = string.IsNullOrEmpty(name) ? path : name;
                description = path;
            }
            return new SearchMeta
            {
                Type = SearchType.Menu,
                GuidId = id,
                Header = title,
                Context = info.Category == HotkeyPresentation.GetText("OtherCategory") ? null : info.Category,
                Description = description,
                CategoryKey = "Commands",
                Aliases = [label, info.Name, info.Category, item.GuidId ?? string.Empty, .. aliases],
                ActionId = actionId,
                // MenuClose's menu/hotkey adapter follows the active window. Search
                // owns a separate window, so use the document host's explicit route.
                Command = item is MenuClose ? MenuClose.CloseDocumentCommand : command,
            };
        }
    }
}
