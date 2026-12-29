using ColorVision.Engine.Properties;
using ColorVision.Engine.Services.Devices.Camera.Local;
using System;

namespace ColorVision.Engine.Services.Devices.Camera.Controls
{
    internal enum CameraPanelMode
    {
        Unavailable,
        Closed,
        Opening,
        Capture,
        Preview,
        Closing,
        NeedsClose
    }

    internal readonly record struct CameraPanelState(CameraPanelMode Mode, DeviceStatusType Status, bool LocalOwned, bool Busy)
    {
        internal bool ShowOpen => Mode is CameraPanelMode.Closed or CameraPanelMode.Opening;
        internal bool ShowClose => Mode is CameraPanelMode.Capture or CameraPanelMode.Preview or CameraPanelMode.Closing or CameraPanelMode.NeedsClose;
        internal bool ShowParameters => Mode is CameraPanelMode.Capture or CameraPanelMode.Preview;
        internal bool ShowPreviewButton => Mode == CameraPanelMode.Closed || (LocalOwned && ShowParameters);
        internal bool CanPreview => ShowPreviewButton && !Busy;
        internal bool CanCapture => Mode == CameraPanelMode.Capture && !Busy;

        internal string StatusText => Mode switch
        {
            CameraPanelMode.Opening => Resources.DeviceStatusOpening,
            CameraPanelMode.Closing => Resources.DeviceStatusClosing,
            _ when Busy => Resources.CameraPanel_Working,
            CameraPanelMode.Preview => Resources.CameraPanel_Previewing,
            CameraPanelMode.Capture => Resources.CameraPanel_Ready,
            CameraPanelMode.Closed => Resources.CameraPanel_Disconnected,
            _ => Status switch
            {
                DeviceStatusType.OffLine => Resources.DeviceOffline,
                DeviceStatusType.Unauthorized => Resources.DeviceStatusUnauthorized,
                DeviceStatusType.UnInit => Resources.DeviceStatusUnInit,
                _ => Resources.DeviceStatusUnknown
            }
        };

        // Only a new, successful manual camera open can need a separate motor warning.
        // Linked motor failures already reach the caller as camera open failures.
        internal static string? GetMotorOpenWarning(LocalCameraSession session, int previousVersion)
        {
            if (session.ConnectionVersion == previousVersion) return null;
            var motor = session.MotorStatus;
            if (motor.State is not (LocalMotorState.Failed or LocalMotorState.Unavailable or LocalMotorState.ReadFailed)) return null;
            string state = EngineLocalization.Get("CameraPanel_Motor" + motor.State);
            if (!string.IsNullOrWhiteSpace(motor.Port)) state += $" · {motor.Port}";
            return string.IsNullOrWhiteSpace(motor.Detail) ? state : state + Environment.NewLine + motor.Detail;
        }

        internal static CameraPanelState Create(CameraBackendState backend, bool previewing, bool operating, string? command)
        {
            lock (CameraBackendState.OwnershipSync)
            {
                DeviceStatusType status = backend.Status;
                bool busy = operating || backend.IsCommandRunning || status is DeviceStatusType.Opening or DeviceStatusType.Closing or DeviceStatusType.Busy;
                CameraPanelMode mode = command switch
                {
                    "Open" => CameraPanelMode.Opening,
                    "Close" => CameraPanelMode.Closing,
                    _ when backend.VideoOwned => previewing ? CameraPanelMode.Preview : CameraPanelMode.NeedsClose,
                    _ when status == DeviceStatusType.Opening => CameraPanelMode.Opening,
                    _ when status == DeviceStatusType.Closing => CameraPanelMode.Closing,
                    _ when status is DeviceStatusType.Opened or DeviceStatusType.LiveOpened or DeviceStatusType.Free or DeviceStatusType.Busy
                        => previewing ? CameraPanelMode.Preview : CameraPanelMode.Capture,
                    // A lost heartbeat or incomplete local release leaves a handle to close, but no usable capture session.
                    _ when backend.LocalOwned || backend.ServiceMayOwnCamera => CameraPanelMode.NeedsClose,
                    _ when backend.OpensLocally || status == DeviceStatusType.Closed => CameraPanelMode.Closed,
                    _ => CameraPanelMode.Unavailable
                };
                return new(mode, status, backend.LocalOwned, busy);
            }
        }
    }
}
