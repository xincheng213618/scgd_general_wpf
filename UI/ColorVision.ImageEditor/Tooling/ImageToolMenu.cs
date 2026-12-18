using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace ColorVision.ImageEditor.Tooling;

internal static class ImageToolMenu
{
    internal static void Attach(FrameworkElement owner, Func<object[]> createItems)
    {
        var menu = new ContextMenu();
        owner.ContextMenu = menu;
        // Populate before placement on mouse/keyboard open. Programmatic IsOpen skips that event.
        owner.ContextMenuOpening += Populate;
        menu.Opened += Populate;

        void Populate(object sender, RoutedEventArgs e)
        {
            owner.ContextMenuOpening -= Populate;
            menu.Opened -= Populate;
            foreach (object item in createItems()) menu.Items.Add(item);
        }
    }

    internal static MenuItem CreateToggle(string header, object state, string property)
    {
        var item = new MenuItem { Header = header, IsCheckable = true };
        item.SetBinding(MenuItem.IsCheckedProperty, new Binding(property) { Source = state, Mode = BindingMode.TwoWay });
        return item;
    }

    internal static MenuItem CreateModeMenu<T>(string header, Func<T> current, Action<T> select, Func<T, string> label)
        where T : struct, Enum
    {
        var menu = new MenuItem { Header = header };
        void UpdateCheckedMode()
        {
            T selected = current();
            foreach (MenuItem option in menu.Items)
                option.IsChecked = EqualityComparer<T>.Default.Equals((T)option.Tag, selected);
        }

        foreach (T mode in Enum.GetValues<T>())
        {
            var option = new MenuItem { Header = label(mode), IsCheckable = true, Tag = mode };
            option.Click += (_, _) =>
            {
                select(mode);
                UpdateCheckedMode();
            };
            menu.Items.Add(option);
        }
        menu.SubmenuOpened += (_, _) => UpdateCheckedMode();
        return menu;
    }
}
