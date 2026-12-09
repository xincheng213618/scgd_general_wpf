using ColorVision.Engine.Properties;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Themes.Controls;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Windows;

namespace ColorVision.Engine.Services.Devices.Camera;

internal static class VidMotorSpeedPrompt
{
    internal static bool Confirm(Window owner, string port, VidMotorSpeedParameters current, VidMotorSpeedParameters requested, out TimeSpan elapsed)
    {
        string title = EngineLocalization.Get(nameof(Resources.MotorConfig));
        string message = BuildMessage(port, current, requested);
        long started = Stopwatch.GetTimestamp();
        bool approved = MessageBox1.Show(owner, message, title, MessageBoxButton.YesNo,
            MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
        elapsed = Stopwatch.GetElapsedTime(started);
        return approved;
    }

    private static string BuildMessage(string port, VidMotorSpeedParameters current, VidMotorSpeedParameters requested)
    {
        List<string> lines = new()
        {
            string.Format(CultureInfo.CurrentCulture, EngineLocalization.Get("CameraMotor_ConfirmVidSpeedWrite"), port),
            string.Empty
        };
        AddDifference(nameof(Resources.MotorSteadySpeed), current.RunSpeed, requested.RunSpeed);
        AddDifference(nameof(Resources.MotorAcceleration), current.RunAcceleration, requested.RunAcceleration);
        AddDifference(nameof(Resources.MotorDeceleration), current.Deceleration, requested.Deceleration);
        AddDifference(nameof(Resources.HomingAcceleration), current.HomeAcceleration, requested.HomeAcceleration);
        AddDifference(nameof(Resources.HighSpeedHoming), current.HomeHighSpeed, requested.HomeHighSpeed);
        AddDifference(nameof(Resources.LowSpeedHoming), current.HomeLowSpeed, requested.HomeLowSpeed);
        return string.Join(Environment.NewLine, lines);

        void AddDifference(string label, int currentValue, int requestedValue)
        {
            if (currentValue != requestedValue)
                lines.Add(string.Create(CultureInfo.CurrentCulture, $"{EngineLocalization.Get(label)}  {currentValue} → {requestedValue}"));
        }
    }
}
