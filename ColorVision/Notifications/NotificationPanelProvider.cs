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
        var center = new NotificationCenter(PhyCameraManager.GetInstance().PhyCameras);
        Application.Current.Exit += (_, _) => center.Dispose();
        return center;
    });

    public int Order => 220;

    public void RegisterPanels()
    {
        WorkspaceManager.LayoutManager?.RegisterPanel(
            PanelId, () => new NotificationPanel { DataContext = Center.Value }, NotificationText.Title, PanelPosition.Right, isDefaultVisible: false);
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
