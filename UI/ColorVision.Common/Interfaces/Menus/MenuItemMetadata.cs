using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace ColorVision.UI.Menus
{
    public class MenuItemMetadata : IMenuItem
    {
        public string TargetName { get; set; } = MenuItemConstants.MainWindowTarget;

        public string? OwnerGuid { get; set; } = MenuItemConstants.Menu;

        // Providers can omit this for a fixed list. The menu host then derives an ID from the provider and position.
        public string? GuidId { get; set; }

        public int Order { get; set; } = 1;

        public string? Header { get; set; }

        public string? InputGestureText { get; set; }

        public object? Icon { get; set; }

        public ICommand? Command { get; set; }

        /// <summary>Optional popup for a right-hand toolbar button. Hosts without popup support can use Command.</summary>
        public ContextMenu? ContextMenu { get; set; }

        public Visibility Visibility { get; set; }
        public bool? IsChecked { get; set; }

    }

}
