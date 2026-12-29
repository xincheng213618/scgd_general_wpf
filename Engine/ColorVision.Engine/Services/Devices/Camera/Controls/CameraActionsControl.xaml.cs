using System.Windows;
using System.Windows.Controls;

namespace ColorVision.Engine.Services.Devices.Camera.Controls
{
    // Input and presentation only. The owning camera card coordinates operations.
    public partial class CameraActionsControl : UserControl
    {
        public CameraActionsControl() => InitializeComponent();

        internal void ApplyState(CameraPanelState state, bool canQueueLocalClose)
        {
            static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

            OpenButton.Visibility = Show(state.ShowOpen);
            OpenButton.Content = state.Mode == CameraPanelMode.Opening ? Properties.Resources.DeviceStatusOpening : Properties.Resources.CameraPanel_Connect;
            OpenButton.IsEnabled = state.Mode == CameraPanelMode.Closed && !state.Busy;
            CloseButton.Visibility = Show(state.ShowClose);
            CloseButton.Content = state.Mode == CameraPanelMode.Closing ? Properties.Resources.DeviceStatusClosing : Properties.Resources.CameraPanel_Disconnect;
            CloseButton.IsEnabled = !state.Busy || (canQueueLocalClose && state.ShowParameters);
            LocalVideoButton.Visibility = Show(state.ShowPreviewButton);
            LocalVideoButton.IsEnabled = state.CanPreview || (canQueueLocalClose && state.ShowPreviewButton);

            bool unavailable = state.Mode == CameraPanelMode.Unavailable;
            RefreshButton.Visibility = Show(unavailable && state.Status != DeviceStatusType.OffLine);
            RefreshButton.IsEnabled = !state.Busy;
            ButtonUnauthorized.Visibility = Show(unavailable && state.Status == DeviceStatusType.Unauthorized);
            ButtonInit.Visibility = Show(unavailable && state.Status == DeviceStatusType.UnInit);
            ButtonOffline.Visibility = Show(unavailable && state.Status == DeviceStatusType.OffLine);
            ButtonOffline.IsEnabled = !state.Busy;

            ToolTip = state.Busy ? state.StatusText : null;
            StatusText.Text = state.Mode switch
            {
                CameraPanelMode.NeedsClose => state.StatusText,
                CameraPanelMode.Unavailable when state.Status is not (DeviceStatusType.Unauthorized or DeviceStatusType.UnInit or DeviceStatusType.OffLine)
                    => Properties.Resources.UnknownStatus,
                _ => string.Empty
            };
            StatusText.Visibility = Show(StatusText.Text.Length > 0);
        }
    }
}
