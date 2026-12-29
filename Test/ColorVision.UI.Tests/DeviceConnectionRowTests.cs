using ColorVision.Engine;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Algorithm;
using ColorVision.Engine.Services.Devices.Calibration;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.Devices.CfwPort;
using ColorVision.Engine.Services.Devices.PG;
using ColorVision.Themes;
using ColorVision.Themes.Controls;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

public sealed class DeviceConnectionRowTests
{
    [Fact]
    public Task OnlyTheCameraOffersRegistrationForAnUnauthorizedService() => WithCards(async host =>
    {
        using var camera = new DeviceCamera(new() { Id = -3, Code = "row-camera", Value = "{}" });
        using var wheel = new DeviceCfwPort(new() { Id = -4, Code = "row-wheel", Value = "{}" });
        using var pg = new DevicePG(new() { Id = -5, Code = "row-pg", Value = "{}" });
        camera.CameraBackend.SetPreference(false);
        pg.PGBackend.SetPreference(false);
        wheel.CfwBackend.SetPreference(false);
        camera.DService.DeviceStatus = DeviceStatusType.Closed;
        pg.DService.DeviceStatus = wheel.DService.DeviceStatus = DeviceStatusType.Unauthorized;
        using var cameraCard = new DisplayCamera(camera);
        using var wheelCard = new DisplayCfwPort(wheel);
        using var pgCard = new DisplayPG(pg);
        host.Children.Add(cameraCard);
        host.Children.Add(wheelCard);
        host.Children.Add(pgCard);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

        Assert.True(wheelCard.ButtonOpen.IsVisible);
        Assert.True(cameraCard.Actions.OpenButton.IsVisible);
        Assert.True(pgCard.OpenButton.IsVisible);
        Assert.True(pgCard.OpenButton.IsEnabled);
        Assert.Equal(DeviceStatusType.Unauthorized, pg.DService.DeviceStatus);
        Assert.False(pgCard.PGFrameText.IsVisible);

        camera.DService.DeviceStatus = DeviceStatusType.Unauthorized;
        pg.PGBackend.SetPreference(true);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.True(cameraCard.Actions.ButtonUnauthorized.IsVisible);
        Assert.False(cameraCard.Actions.OpenButton.IsVisible);
        Assert.Equal(DeviceStatusType.Closed, pg.DService.DeviceStatus);
        Assert.True(pgCard.OpenButton.IsVisible);
        Assert.False(pgCard.PGFrameText.IsVisible);

        camera.CameraBackend.SetPreference(true);
        pg.PGBackend.SetLocalStatus(DeviceStatusType.Opened);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.True(cameraCard.Actions.OpenButton.IsVisible);
        Assert.False(cameraCard.Actions.ButtonUnauthorized.IsVisible);
        Assert.True(pgCard.CloseButton.IsVisible);
        Assert.True(pgCard.PGFrameText.IsVisible);
        pg.PGBackend.SetLocalStatus(DeviceStatusType.Closed);
    });

    [Fact]
    public Task UnauthorizedPgExplainsFailureOnOpenAndStaysOnTheOpenPage() => WithCards(async host =>
    {
        using var pg = new DevicePG(new() { Id = -9, Code = "row-denied", Name = "Test PG", Value = "{}" });
        pg.PGBackend.SetPreference(false);
        pg.DService.DeviceStatus = DeviceStatusType.Unauthorized;
        using var card = new DisplayPG(pg);
        host.Children.Add(card);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var owner = Window.GetWindow(card);
        Assert.Empty(owner.OwnedWindows.Cast<Window>());
        string? message = null;
        var readDialog = owner.Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            var dialog = owner.OwnedWindows.OfType<MessageBoxWindow>().FirstOrDefault();
            if (dialog == null) return;
            try
            {
                dialog.Opacity = 0;
                message = (dialog.FindName("messageBoxText") as TextBox)?.Text;
            }
            finally { dialog.Close(); }
        }));
        card.OpenButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, card.OpenButton));
        await readDialog;
        Assert.Equal(pg.LicenseFailureText, message);
        Assert.True(card.OpenButton.IsVisible && card.OpenButton.IsEnabled);
        Assert.False(card.CloseButton.IsVisible);
        Assert.Equal(DeviceStatusType.Unauthorized, pg.DService.DeviceStatus);
    });

    [Fact]
    public Task CalculationCardsKeepTheirInputsAndActionsAcrossServiceStates() => WithCards(async host =>
    {
        using var calibration = new DeviceCalibration(new() { Id = -7, Code = "row-calibration", Value = "{}" });
        using var algorithm = new DeviceAlgorithm(new() { Id = -8, Code = "row-algorithm", Value = "{}" });
        calibration.DisplayConfig.UseLocalCalibration = false;
        using var calibrationCard = new DisplayCalibration(calibration);
        using var algorithmCard = new DisplayAlgorithm(algorithm);
        host.Children.Add(calibrationCard);
        host.Children.Add(algorithmCard);
        var calculate = Assert.IsType<Button>(algorithmCard.CalculateAction.Content);
        var selected = algorithmCard.CB_Algorithms.SelectedItem;
        foreach (var status in new[] { DeviceStatusType.Unknown, DeviceStatusType.UnInit, DeviceStatusType.Unauthorized,
                     DeviceStatusType.OffLine, DeviceStatusType.Closed, DeviceStatusType.Opened })
        {
            calibration.DService.DeviceStatus = algorithm.DService.DeviceStatus = status;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.True(calibrationCard.ImageFile.IsVisible);
            Assert.True(calibrationCard.ComboxCalibrationTemplate.IsVisible);
            Assert.True(calibrationCard.CalibrationButton.IsVisible);
            Assert.True(algorithmCard.CB_Algorithms.IsVisible);
            Assert.Same(selected, algorithmCard.CB_Algorithms.SelectedItem);
            Assert.True(algorithmCard.PanelParameters.IsVisible);
            Assert.True(calculate.IsVisible);
        }
    });

    [Fact]
    public Task LostServiceRetainsCloseUntilReleasedAndCannotMaskLocalPreview() => WithCards(async host =>
    {
        using var camera = new DeviceCamera(new() { Id = -6, Code = "row-status", Value = "{}" });
        camera.CameraBackend.SetPreference(false);
        using var card = new DisplayCamera(camera);
        host.Children.Add(card);

        async Task Service(DeviceStatusType status)
        {
            camera.DService.DeviceStatus = status;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        }

        await Service(DeviceStatusType.OffLine);
        Assert.True(card.Actions.ButtonOffline.IsVisible);
        Assert.False(card.Actions.CloseButton.IsVisible);
        await Service(DeviceStatusType.Opening);
        Assert.False(card.Capture.IsVisible);
        Assert.True(card.Actions.OpenButton.IsVisible);
        Assert.False(card.Actions.OpenButton.IsEnabled);
        await Service(DeviceStatusType.Opened);
        Assert.True(card.Capture.TakePhotoButton.IsVisible);
        Assert.True(card.Capture.TakePhotoButton.IsEnabled);
        Assert.False(card.Actions.LocalVideoButton.IsVisible);
        await Service(DeviceStatusType.Busy);
        Assert.True(card.Capture.TakePhotoButton.IsVisible);
        Assert.False(card.Capture.TakePhotoButton.IsEnabled);

        camera.CameraBackend.SetPreference(true);
        await Service(DeviceStatusType.OffLine);
        Assert.True(card.Actions.CloseButton.IsVisible);
        Assert.True(card.Actions.CloseButton.IsEnabled);
        Assert.True(card.Actions.StatusText.IsVisible);
        Assert.False(card.Capture.IsVisible);
        Assert.False(card.Actions.OpenButton.IsVisible);
        Assert.False(card.Actions.LocalVideoButton.IsVisible);

        await Service(DeviceStatusType.Closed);
        Assert.True(card.Actions.OpenButton.IsVisible);
        Assert.True(card.Actions.LocalVideoButton.IsVisible);
        camera.CameraBackend.SetLocalStatus(DeviceStatusType.Opened);
        camera.DisplayConfig.IsLocalVideoOpen = true;
        await Service(DeviceStatusType.OffLine);
        Assert.True(card.Preview.IsVisible);
        Assert.True(card.Capture.SingleExposure.IsVisible);
        Assert.False(card.Capture.AveragePanel.IsVisible);
        Assert.False(card.Capture.TakePhotoButton.IsVisible);
        Assert.False(card.Actions.ButtonOffline.IsVisible);

        camera.DisplayConfig.IsLocalVideoOpen = false;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.False(card.Preview.IsVisible);
        Assert.True(card.Capture.AveragePanel.IsVisible);
        Assert.True(card.Capture.TakePhotoButton.IsVisible);
        camera.CameraBackend.SetLocalStatus(DeviceStatusType.Closed);
    });

    private static Task WithCards(Func<StackPanel, Task> check) => WpfTestHost.Invoke(async () =>
    {
        var previous = ConfigService.Instance;
        var resources = Application.Current.Resources.MergedDictionaries;
        var theme = ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase)
            .Select(uri => new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) }).ToArray();
        var host = new StackPanel { Width = 300 };
        var window = new Window { ShowActivated = false, ShowInTaskbar = false, Opacity = 0, Width = 360, Height = 600, Content = host };
        try
        {
            TestEnvironment.SetConfig(new ConfigHandler { IsAutoSave = false });
            foreach (var dictionary in theme) resources.Add(dictionary);
            window.Show();
            await check(host);
        }
        finally
        {
            window.Close();
            foreach (var dictionary in theme) resources.Remove(dictionary);
            TestEnvironment.SetConfig(previous);
        }
    });
}
