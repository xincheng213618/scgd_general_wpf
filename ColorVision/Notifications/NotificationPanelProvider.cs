using ColorVision.Common.MVVM;
using ColorVision.Engine.Services.PhyCameras;
using ColorVision.Solution.Workspace;
using ColorVision.UI;
using ColorVision.UI.Menus;
using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;

namespace ColorVision.Notifications;

public sealed class NotificationPanelProvider : IDockPanelProvider, IStatusBarProvider
{
    private const string PanelId = "NotificationPanel";
    // Dock and status providers are discovered separately. Keep state across host rebuilds.
    private static readonly Lazy<NotificationCenter> Center = new(() =>
    {
        var center = new NotificationCenter(PhyCameraManager.GetInstance().PhyCameras, ConfigHandler.GetInstance());
        center.PropertyChanged += (_, e) =>
        {
            // Reading the last unread message must not close a panel that still has items.
            if (e.PropertyName == nameof(NotificationCenter.Items) && center.Items.Count == 0
                && WorkspaceManager.LayoutManager is { } layout && layout.IsPanelVisible(PanelId))
                layout.TogglePanel(PanelId);
        };
        Application.Current.Exit += (_, _) => center.Dispose();
        return center;
    });

    public int Order => 220;

    public void RegisterPanels()
    {
        if (WorkspaceManager.LayoutManager is not { } layout) return;
        var center = Center.Value;

        // Register after layout restore so a saved open, floating or auto-hidden panel is ignored.
        // This runs once at startup, independently of later bell rebuilds and reminder refreshes.
        WorkspaceManager.DealyLoad.Add(() =>
        {
            layout.RegisterPanel(PanelId, () => new NotificationPanel { DataContext = center },
                NotificationText.Title, PanelPosition.Right, isDefaultVisible: false);
            if (center.UnreadCount > 0)
                layout.ShowPanel(PanelId);
        });
    }

    public IEnumerable<StatusBarMeta> GetStatusBarIconMetadata()
    {
        yield return new StatusBarMeta
        {
            Id = PanelId,
            Name = NotificationText.Title,
            Alignment = StatusBarAlignment.Right,
            Order = int.MaxValue,
            TargetName = MenuItemConstants.MainWindowTarget,
            ContentFactory = CreateBellButton,
        };
    }

    private static Button CreateBellButton()
    {
        return new NotificationBell
        {
            DataContext = Center.Value,
            Command = new RelayCommand(_ =>
            {
                Center.Value.Refresh();
                WorkspaceManager.LayoutManager?.ShowPanel(PanelId);
            }),
        };
    }
}
