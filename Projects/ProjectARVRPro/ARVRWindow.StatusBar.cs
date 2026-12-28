using ColorVision.Common.MVVM;
using ColorVision.Common.Utilities;
using ColorVision.Engine.Services.PhyCameras;
using ColorVision.SocketProtocol;
using ColorVision.UI;
using ColorVision.UI.Authorizations;
using ColorVision.UI.Menus;
using log4net;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace ProjectARVRPro;

public partial class ARVRWindow
{
    // Reserve space for four icons and a readable width × height before showing image details.
    private const double ImageStatusMinWidth = 220;
    private StatusBarMeta[] _imageStatusItems = [];

    private void ProjectStatusBar_Loaded(object sender, RoutedEventArgs e)
    {
        // The docking manager tracks the main window's document. This host follows its own ImageView.
        var shortcuts = new ArvrStatusBarProvider(ViewResultManager.Config);
        ProjectStatusBar.LoadItems(shortcuts.GetStatusBarIconMetadata());
        ProjectStatusBar.SizeChanged += ProjectStatusBar_SizeChanged;
        ImageView.StatusBarItemsChanged += RefreshImageStatus;
        RefreshImageStatus(ImageView, EventArgs.Empty);
    }

    private void ProjectStatusBar_Unloaded(object sender, RoutedEventArgs e)
    {
        ImageView.StatusBarItemsChanged -= RefreshImageStatus;
        ProjectStatusBar.SizeChanged -= ProjectStatusBar_SizeChanged;
        _imageStatusItems = [];
        ProjectStatusBar.LoadItems([]);
    }

    private void ProjectStatusBar_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if ((e.PreviousSize.Width >= ImageStatusMinWidth) != (e.NewSize.Width >= ImageStatusMinWidth))
            RefreshImageStatus(sender, e);
    }

    private void RefreshImageStatus(object? sender, EventArgs e)
    {
        foreach (var item in _imageStatusItems)
            ProjectStatusBar.RemoveStatusBarItem(item.Id);
        _imageStatusItems = ProjectStatusBar.ActualWidth >= ImageStatusMinWidth ? ImageView.GetActiveStatusBarItems().ToArray() : [];
        foreach (var item in _imageStatusItems)
            ProjectStatusBar.AddStatusBarItem(item);
    }
}

internal sealed class ArvrStatusBarProvider(ViewResultManagerConfig config) : IStatusBarProvider
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(ArvrStatusBarProvider));

    public IEnumerable<StatusBarMeta> GetStatusBarIconMetadata()
    {
        string camera = ColorVision.Engine.Properties.Resources.PhysicalCameraManager;
        yield return new StatusBarMeta
        {
            Id = "PhysicalCamera", Name = camera, Description = camera, Order = 10,
            IconContent = Icon("\uE722"),
            Command = new RelayCommand(_ => OpenCameraManager(camera))
        };

        yield return SocketShortcut();
        yield return GetHostFileManagement() ?? Folder("ResultDirectory", DisplayText.Get("打开结果输出目录"), "\uE8B7", 30, () => config.CsvSavePath);
        yield return Folder("ImageDirectory", DisplayText.Get("打开图像保存目录"), "\uE91B", 1000, () => config.EffectiveImageSavePath);
    }

    private static StatusBarMeta SocketShortcut()
    {
        string name = ColorVision.SocketProtocol.Properties.Resources.SocketManagementWindow;
        var icon = Icon("\uE968", "ArvrSocketStatus");
        var item = new StatusBarMeta
        {
            Id = "SocketServer", Name = name, Description = name, Order = 20,
            IconContent = icon, Command = new MenuProjectManager().RelayCommand
        };
        try
        {
            var manager = SocketManager.GetInstance();
            item.Source = manager;
            var tip = new TextBlock();
            tip.SetBinding(TextBlock.TextProperty, new MultiBinding
            {
                StringFormat = name + "\n{0}  ·  {1}",
                Bindings =
                {
                    new Binding(nameof(SocketManager.ServerStateText)) { Source = manager },
                    new Binding(nameof(SocketManager.ListenAddress)) { Source = manager }
                }
            });
            icon.ToolTip = tip;
        }
        catch (Exception ex)
        {
            Log.Warn("Cannot initialize Socket status.", ex);
            item.Command = new RelayCommand(_ => MessageBox.Show(Application.Current.GetActiveWindow(), ex.Message, name));
        }
        return item;
    }

    private static StatusBarMeta? GetHostFileManagement()
    {
        // File management ships in the host executable. Do not instantiate event-subscribing providers per window.
        var host = Application.Current?.GetType().Assembly;
        foreach (var type in AssemblyHandler.Instance.GetImplementationTypes(typeof(IStatusBarProvider)))
        {
            if (type.Assembly != host || typeof(IStatusBarProviderUpdatable).IsAssignableFrom(type) ||
                type.GetConstructor(Type.EmptyTypes) == null) continue;
            try
            {
                var provider = (IStatusBarProvider)Activator.CreateInstance(type)!;
                var item = provider.GetStatusBarIconMetadata().FirstOrDefault(item =>
                    item.TargetName == MenuItemConstants.MainWindowTarget && item.Id == "FileManagement");
                if (item != null) return item;
            }
            catch (Exception ex)
            {
                Log.Warn($"Cannot read status items from {type.FullName}.", ex);
            }
        }
        return null;
    }

    private static void OpenCameraManager(string title)
    {
        var owner = Application.Current.GetActiveWindow();
        if (!AccessControl.Evaluate("physical-camera.manage", PermissionMode.Administrator).Allowed)
        {
            MessageBox.Show(owner, DisplayText.Get("当前用户没有物理相机管理权限。"), title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        new PhyCameraManagerWindow { Owner = owner, WindowStartupLocation = WindowStartupLocation.CenterOwner }.ShowDialog();
    }

    private static StatusBarMeta Folder(string id, string title, string glyph, int order, Func<string> getPath) => new()
    {
        Id = id, Name = title, Description = title, Order = order, IconContent = Icon(glyph),
        Command = new RelayCommand(_ =>
        {
            string path = getPath();
            if (Directory.Exists(path))
                PlatformHelper.OpenFolder(path);
            else
                MessageBox.Show(Application.Current.GetActiveWindow(), DisplayText.Format($"目录不存在或无法访问。{Environment.NewLine}{path}"),
                    title, MessageBoxButton.OK, MessageBoxImage.Information);
        })
    };

    private static TextBlock Icon(string glyph, string? style = null)
    {
        var icon = new TextBlock
        {
            Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 15, VerticalAlignment = VerticalAlignment.Center
        };
        if (style == null) icon.Foreground = Brushes.SteelBlue;
        else icon.SetResourceReference(FrameworkElement.StyleProperty, style);
        return icon;
    }
}
