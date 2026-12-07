using ColorVision.Rbac.CloudDrive;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace ColorVision.Rbac;

internal partial class AccountMenu : ContextMenu
{
    public AccountMenu()
    {
        InitializeComponent();
        CustomPopupPlacementCallback = PlaceMenu;
    }

    private Window? Owner =>
        (PlacementTarget == null ? null : Window.GetWindow(PlacementTarget)) ?? Application.Current.GetActiveWindow();

    private static CustomPopupPlacement[] PlaceMenu(Size popup, Size target, Point offset) =>
    [
        new(new Point(target.Width - popup.Width + offset.X, target.Height + offset.Y), PopupPrimaryAxis.Horizontal),
        new(new Point(target.Width - popup.Width + offset.X, -popup.Height - offset.Y), PopupPrimaryAxis.Horizontal)
    ];

    private void AccountMenu_Opened(object sender, RoutedEventArgs e)
    {
        var login = RbacManagerConfig.Instance.LoginResult;
        bool isLoggedIn = RbacManager.IsValidLoginResult(login);
        string username = isLoggedIn ? login.User.Username.Trim() : DisplayText.Get("未登录");
        ProfileName.Text = username;
        ProfileName.ToolTip = isLoggedIn ? username : null;
        ProfileAvatar.FontFamily = isLoggedIn ? FontFamily : new FontFamily("Segoe MDL2 Assets");
        ProfileAvatar.Text = isLoggedIn ? StringInfo.GetNextTextElement(username).ToUpper(CultureInfo.CurrentCulture) : "\uE77B";
        ProfileRole.Text = isLoggedIn && login.Roles?.Count > 0
            ? string.Join(" · ", login.Roles.Select(role => role.Name))
            : string.Empty;
        ProfileRole.Visibility = string.IsNullOrWhiteSpace(ProfileRole.Text) ? Visibility.Collapsed : Visibility.Visible;
        LoginItem.Visibility = isLoggedIn ? Visibility.Collapsed : Visibility.Visible;
        LogoutItem.Visibility = isLoggedIn ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OpenUserCenter_Click(object sender, RoutedEventArgs e) => MenuRbacManager.OpenUserCenter(Owner);

    private void OpenCloudDrive_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            CloudDriveWindow.ShowCloudDrive();
        }
        catch (Exception ex)
        {
            MessageBox.Show(Owner, ex.Message, DisplayText.Get("云盘"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OpenActivation_Click(object sender, RoutedEventArgs e) => new Activation.ActivationWindow { Owner = Owner }.ShowDialog();

    private void Login_Click(object sender, RoutedEventArgs e) => ShowLogin(Owner);

    private async void Logout_Click(object sender, RoutedEventArgs e)
    {
        if (Owner is { } owner && await RbacManager.GetInstance().LogoutAsync(owner) && owner.IsVisible)
            ShowLogin(owner);
    }

    private static void ShowLogin(Window? owner) =>
        new LoginWindow { Owner = owner, WindowStartupLocation = WindowStartupLocation.CenterOwner }.ShowDialog();
}
