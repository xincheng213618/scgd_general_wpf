using ColorVision.UI.Search;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace ColorVision.UI.Menus
{
    public sealed record MenuAction(Type SourceType, string Title, string? InputGestureText, ICommand Command,
        object? CommandParameter, IInputElement? CommandTarget);

    public partial class MenuManager
    {
        // The declaration can come from a provider or an attribute. The runtime type of Tag
        // cannot identify either. A refreshed or detached control must not be kept alive here.
        private readonly ConditionalWeakTable<MenuItem, MenuContribution> _renderedItems = new();

        /// <summary>Read the assembled window menu on its dispatcher, without constructing any new plugin.</summary>
        public IReadOnlyList<MenuAction> GetVisibleActions(Assembly source, string targetName, Window? owner = null)
        {
            var registration = _menuRegistrations.FirstOrDefault(entry => entry.TargetName == targetName
                && entry.Menu.Dispatcher.CheckAccess() && entry.Menu.Visibility == Visibility.Visible
                && (owner == null || Window.GetWindow(entry.Menu) == owner));
            if (registration == null) return Array.Empty<MenuAction>();

            var actions = new List<MenuAction>();
            Collect(registration.Menu.Items);
            return actions;

            void Collect(ItemCollection items)
            {
                foreach (var control in items.OfType<MenuItem>())
                {
                    if (control.Visibility != Visibility.Visible) continue;
                    if (control.HasItems)
                    {
                        if (control.IsEnabled) Collect(control.Items);
                        continue;
                    }

                    if (!_renderedItems.TryGetValue(control, out var entry) || entry.SourceType.Assembly != source
                        || control.Command is not { } command) continue;

                    try
                    {
                        if (IsEmptyGroup(entry.Item)) continue;
                        string title = control.Header is MenuHeader header ? header.Text
                            : SearchResultItem.CleanTitle(control.Header?.ToString() ?? string.Empty);
                        if (string.IsNullOrWhiteSpace(title)) continue;
                        var commandTarget = control.CommandTarget ?? (command is RoutedCommand ? Window.GetWindow(control) : null);
                        actions.Add(new MenuAction(entry.SourceType, title, control.InputGestureText, command, control.CommandParameter, commandTarget));
                    }
                    catch (Exception ex)
                    {
                        log.Warn($"Read assembled action from {entry.SourceType.FullName} failed.", ex);
                    }
                }
            }
        }

        internal static bool IsEmptyGroup(IMenuItem item)
        {
            // MenuItemBase supplies a command even for group headers whose Execute is empty.
            // Routed commands and custom RelayCommand getters are actions in their own right.
            if (item is LazyMenuItemAdapter lazy) return !lazy.HasAction;
            if (item is not MenuItemBase) return false;
            Type type = item.GetType();
            return type.GetMethod(nameof(MenuItemBase.Execute), Type.EmptyTypes)?.DeclaringType == typeof(MenuItemBase)
                && type.GetProperty(nameof(MenuItemBase.Command))?.DeclaringType == typeof(MenuItemBase)
                && type.GetProperty(nameof(MenuItemBase.RelayCommand))?.DeclaringType == typeof(MenuItemBase)
                && type.GetInterfaceMap(typeof(IMenuItem)).TargetMethods.Any(method =>
                    method.DeclaringType == typeof(MenuItemBase) && method.Name == "get_Command");
        }
    }
}
