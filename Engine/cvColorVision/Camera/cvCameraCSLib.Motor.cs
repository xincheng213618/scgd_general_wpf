using System;
using System.Runtime.InteropServices;

namespace cvColorVision;

public partial class cvCameraCSLib
{
    [DllImport(LIBRARY_CVCAMERA, CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Ansi)]
    public static extern int CM_InitComEx(ref IntPtr handle, FOCUS_COMMUN controller, string port, uint baudRate);

    [DllImport(LIBRARY_CVCAMERA, CallingConvention = CallingConvention.StdCall)]
    public static extern int CM_ClearAlarm(IntPtr handle);

    [DllImport(LIBRARY_CVCAMERA, CallingConvention = CallingConvention.StdCall)]
    public static extern int CM_ShutDown(IntPtr handle);

    [DllImport(LIBRARY_CVCAMERA, CallingConvention = CallingConvention.StdCall)]
    public static extern int CM_EnablePower(IntPtr handle, [MarshalAs(UnmanagedType.Bool)] bool enabled);

    [DllImport(LIBRARY_CVCAMERA, CallingConvention = CallingConvention.StdCall)]
    public static extern int CM_SetRunSpeed(IntPtr handle, int speed, int acceleration, int deceleration);

    [DllImport(LIBRARY_CVCAMERA, CallingConvention = CallingConvention.StdCall)]
    public static extern int CM_SetGoHomeSpeed(IntPtr handle, int acceleration, int highSpeed, int lowSpeed);

    [DllImport(LIBRARY_CVCAMERA, CallingConvention = CallingConvention.StdCall)]
    public static extern int CM_GetVidMotorSpeedParameters(IntPtr handle, out int runSpeed, out int runAcceleration, out int deceleration,
        out int homeAcceleration, out int homeHighSpeed, out int homeLowSpeed, uint timeout);

    [DllImport(LIBRARY_CVCAMERA, CallingConvention = CallingConvention.StdCall)]
    public static extern int CM_PrepareVidMotorForExplicitSpeedControl(IntPtr handle);

    [DllImport(LIBRARY_CVCAMERA, CallingConvention = CallingConvention.StdCall)]
    public static extern int CM_PrepareVidMotorForReconnect(IntPtr handle, int minimum, int maximum,
        [MarshalAs(UnmanagedType.Bool)] bool requireHalt);

    [DllImport(LIBRARY_CVCAMERA, CallingConvention = CallingConvention.StdCall)]
    public static extern int CM_SetMotorScope(IntPtr handle, int minPosition, int maxPosition);

    [DllImport(LIBRARY_CVCAMERA, CallingConvention = CallingConvention.StdCall)]
    public static extern int CM_MoveAbsPostion(IntPtr handle, int position, uint timeout);

    [DllImport(LIBRARY_CVCAMERA, EntryPoint = "vidMoveFocusPosition", ExactSpelling = true, CallingConvention = CallingConvention.StdCall)]
    public static extern int CM_MoveVidFocusPosition(IntPtr handle, int position, uint timeout);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate int VidMoveShouldStop();

    [DllImport(LIBRARY_CVCAMERA, EntryPoint = "vidPrepareFocusScan", ExactSpelling = true, CallingConvention = CallingConvention.StdCall)]
    public static extern int CM_PrepareVidFocusScan(IntPtr handle, uint timeout, VidMoveShouldStop shouldStop, out ulong scanId);

    [DllImport(LIBRARY_CVCAMERA, EntryPoint = "vidMoveFocusStep", ExactSpelling = true, CallingConvention = CallingConvention.StdCall)]
    public static extern int CM_MoveVidFocusStep(IntPtr handle, ulong scanId, int position, uint timeout);

    [DllImport(LIBRARY_CVCAMERA, EntryPoint = "vidReleaseFocusScan", ExactSpelling = true, CallingConvention = CallingConvention.StdCall)]
    public static extern void CM_ReleaseVidFocusScan(IntPtr handle, ulong scanId);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate void VidJogSpeedCallback(int velocity);

    [DllImport(LIBRARY_CVCAMERA, CallingConvention = CallingConvention.StdCall)]
    public static extern int CM_RunVidJog(IntPtr handle, int minimum, int maximum,
        [MarshalAs(UnmanagedType.Bool)] bool towardMaximum, int speed, uint timeout,
        VidMoveShouldStop shouldStop, VidJogSpeedCallback reportSpeed);

    [DllImport(LIBRARY_CVCAMERA, CallingConvention = CallingConvention.StdCall)]
    public static extern int CM_ReadVidActualVelocity(IntPtr handle, out int velocity, uint timeout);

    [DllImport(LIBRARY_CVCAMERA, CallingConvention = CallingConvention.StdCall)]
    public static extern int CM_GetPosition(IntPtr handle, out int position, uint timeout);

    [DllImport(LIBRARY_CVCAMERA, CallingConvention = CallingConvention.StdCall)]
    public static extern int CM_GoHomeEx(IntPtr handle, int way, uint timeout);

    [DllImport(LIBRARY_CVCAMERA, CallingConvention = CallingConvention.StdCall)]
    public static extern int CM_GoHomeDetailed(IntPtr handle, int way, uint timeout, out ushort statusWord, out int driveErrorCode);

    [DllImport(LIBRARY_CVCAMERA, CallingConvention = CallingConvention.StdCall)]
    public static extern int CM_MoveDiaphragm(IntPtr handle, float position, uint timeout);

    [DllImport(LIBRARY_CVCAMERA, CallingConvention = CallingConvention.StdCall)]
    public static extern int CM_EvaluateFocus(IntPtr cameraHandle, EvaFunc evaluation, out double value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate int AutoFocusFrameCallBack(IntPtr userData, int width, int height, int bpp, int channels, IntPtr pixels);

    [DllImport(LIBRARY_CVCAMERA, CallingConvention = CallingConvention.StdCall)]
    public static extern int CM_AutoFocusCallBackEx(IntPtr cameraHandle, AutoFocusFrameCallBack? callback, IntPtr userData);
}
