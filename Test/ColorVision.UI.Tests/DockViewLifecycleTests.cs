using AvalonDock.Layout;
using DockingManager = AvalonDock.DockingManager;
using AvalonDock.Serializer.Xml;
using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Media;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Algorithm;
using ColorVision.Engine.Services.Devices.Calibration;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.Devices.Camera.Controls;
using ColorVision.Engine.Services.Devices.Camera.Diagnostics;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.Devices.Camera.Video;
using ColorVision.Engine.Services.Devices.Camera.Views;
using ColorVision.Engine.Services.Devices.SMU;
using ColorVision.Engine.Services.Devices.SMU.Views;
using ColorVision.Engine.Services.Devices.Spectrum;
using ColorVision.Engine.Services.Devices.Spectrum.Views;
using ColorVision.Engine.Services.PhyCameras;
using ColorVision.Engine.Services.PhyCameras.Configs;
using ColorVision.Engine.Services.POI;
using ColorVision.Engine.Services.Results;
using ColorVision.Engine.Templates.Jsons.FindCross;
using ColorVision.Engine.Templates.Jsons.FOV2;
using ColorVision.Engine.Templates.Jsons.Ghost2;
using ColorVision.Engine.Templates.Jsons.KB;
using ColorVision.Engine.Templates.Jsons.MTF2;
using ColorVision.Engine.Templates.Jsons.OLEDAOI.FPForQuardImg;
using ColorVision.Core;
using ColorVision.FileIO;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Abstractions;
using ColorVision.ImageEditor.Draw.Special;
using ColorVision.Solution.Workspace;
using ColorVision.Themes;
using ColorVision.UI;
using ColorVision.UI.Sorts;
using ColorVision.UI.Views;
using FlowEngineLib.Algorithm;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

public sealed class DockViewLifecycleTests
{

    [Fact]
    public void HidingAControlReleasesItsDocumentAndShowingItPreservesTheActivePage()
    {
        WpfTestHost.Invoke(() =>
        {
            using var scope = new Scope();
            var manager = DockViewManager.GetInstance();
            var displays = new DisPlayManager();
            var display = new TestDisplayControl($"visibility-{Guid.NewGuid():N}", "Device");
            displays.IDisPlayControls.Add(display);
            using var registration = new DockViewRegistration(() => new DisposableTestView(), display.DisPlayName);
            display.AddViewConfig(registration, display.DisPlayName);
            manager.OpenView(registration);
            var previous = Assert.IsType<DisposableTestView>(registration.Current);
            var previousDocument = Assert.Single(scope.Pane.Children);
            var other = new UserControl();
            try
            {
                manager.ActiveView(other);
                previousDocument.Closing += (_, e) => e.Cancel = true;
                previousDocument.Close();
                Assert.Same(previous, registration.Current);
                Assert.Contains(previousDocument, scope.Pane.Children);

                displays.SetControlVisible(display, false);
                Assert.False(registration.IsVisible);
                Assert.Null(registration.Current);
                Assert.True(previous.IsDisposed);
                Assert.Null(previousDocument.Content);
                Assert.DoesNotContain(previousDocument, scope.Pane.Children);
                Assert.DoesNotContain(previous, manager.Views);
                Assert.Same(other, manager.LastActiveView);

                manager.OpenView(registration);
                manager.ActiveView(previous);
                manager.SelectView(previous);
                manager.ShowAllViews();
                Assert.Null(registration.Current);
                Assert.False(manager.TryGetViewForLayout("DockView:" + display.PersistenceKey, out _));
                Assert.Same(other, Assert.Single(scope.Pane.Children).Content);

                displays.SetControlVisible(display, true);
                Assert.True(registration.IsVisible);
                Assert.IsType<DisposableTestView>(registration.Current);
                Assert.NotSame(previous, registration.Current);
                Assert.Contains(scope.Pane.Children, document => ReferenceEquals(document.Content, registration.Current));
                manager.ActiveView(previous);
                manager.SelectView(previous);
                Assert.DoesNotContain(previous, manager.Views);
                Assert.Same(other, manager.LastActiveView);
                Assert.True(scope.Pane.Children.Single(document => ReferenceEquals(document.Content, other)).IsActive);
            }
            finally
            {
                manager.RemoveView(other);
            }
        });
    }

    [Fact]
    public void HidingAnExternallyOwnedPageKeepsItsInstanceAndRestoresItWithoutTakingFocus()
    {
        WpfTestHost.Invoke(() =>
        {
            using var scope = new Scope();
            var manager = DockViewManager.GetInstance();
            var displays = new DisPlayManager();
            var display = new TestDisplayControl($"legacy-visibility-{Guid.NewGuid():N}", "Running flow");
            displays.IDisPlayControls.Add(display);
            var ownedView = new DisposableTestView();
            var other = new UserControl();
            try
            {
                display.AddViewConfig(ownedView, display.DisPlayName);
                var previousDocument = Assert.Single(scope.Pane.Children);
                var docking = new DockingManager { Layout = Assert.IsType<LayoutRoot>(scope.Pane.Root) };
                var layout = new DockLayoutManager(docking);
                using var saved = new StringWriter();
                new XmlLayoutSerializer(docking).Serialize(saved);

                displays.SetControlVisible(display, false);
                Assert.False(ownedView.IsDisposed);
                Assert.Null(previousDocument.Content);
                Assert.False(manager.IsViewVisible(ownedView));
                manager.ActiveView(ownedView);
                manager.SelectView(ownedView);
                manager.ShowAllViews();
                Assert.False(manager.TryGetViewForLayout("DockView:" + display.PersistenceKey, out _));
                Assert.Empty(scope.Pane.Children);

                layout.RestoreLayout(new StringReader(saved.ToString()));
                manager.ShowAllViews();
                Assert.Empty(docking.Layout.Descendents().OfType<LayoutDocument>());
                manager.ActiveView(other);
                displays.SetControlVisible(display, true);
                Assert.False(ownedView.IsDisposed);
                Assert.True(manager.IsViewVisible(ownedView));
                var documents = docking.Layout.Descendents().OfType<LayoutDocument>().ToArray();
                Assert.Contains(documents, document => ReferenceEquals(document.Content, ownedView));
                Assert.Same(other, manager.LastActiveView);
                Assert.True(documents.Single(document => ReferenceEquals(document.Content, other)).IsActive);
            }
            finally
            {
                manager.RemoveView(other);
                manager.RemoveView(ownedView);
                ownedView.Dispose();
            }
        });
    }

    [Fact]
    public void PersistedHiddenControlIsNotCreatedByOldLayoutOrStartupShowAll()
    {
        WpfTestHost.Invoke(() =>
        {
            using var scope = new Scope();
            var manager = DockViewManager.GetInstance();
            var docking = new DockingManager { Layout = Assert.IsType<LayoutRoot>(scope.Pane.Root) };
            var layout = new DockLayoutManager(docking);
            string key = $"hidden-startup-{Guid.NewGuid():N}";
            var oldDisplay = new TestDisplayControl(key, "Original device name");
            using var oldRegistration = new DockViewRegistration(() => new DisposableTestView(), oldDisplay.DisPlayName);
            oldDisplay.AddViewConfig(oldRegistration, oldDisplay.DisPlayName);
            manager.OpenView(oldRegistration);
            using var saved = new StringWriter();
            new XmlLayoutSerializer(docking).Serialize(saved);
            oldRegistration.Dispose();

            // This is the persisted presentation state loaded before device controls register on restart.
            DisPlayManagerConfig.Instance.HiddenControls.Add(key);
            var display = new TestDisplayControl(key, "Renamed device");
            int creations = 0;
            using var registration = new DockViewRegistration(() => { creations++; return new DisposableTestView(); }, display.DisPlayName);
            display.AddViewConfig(registration, display.DisPlayName);
            Assert.False(DisPlayManager.IsControlVisible(display));
            Assert.False(registration.IsVisible);
            Assert.Null(registration.Current);

            layout.RestoreLayout(new StringReader(saved.ToString()));
            manager.ShowAllViews();
            manager.OpenView(registration);
            Assert.Equal(0, creations);
            Assert.Null(registration.Current);
            Assert.Empty(docking.Layout.Descendents().OfType<LayoutDocument>());
        });
    }

    [Fact]
    public void AlgorithmCardFallsBackFromFindCrossWithoutUnregisteringServiceAlgorithms()
    {
        WpfTestHost.Invoke(() =>
        {
            using var scope = new Scope();
            using var device = new DeviceAlgorithm(Resource("algorithm"));
            device.DisplayConfig.LastSelectTemplate = "FindCross";
            var card = Assert.IsType<DisplayAlgorithm>(device.GetDisplayControl());
            var selector = Assert.IsType<ComboBox>(card.FindName("CB_Algorithms"));
            var registered = DisplayAlgorithmManager.GetInstance().AlgorithmMetas.Select(meta => meta.Type);
            var visible = selector.Items.Cast<DisplayAlgorithmMeta>().Select(meta => meta.Type);

            Assert.Equal(0, selector.SelectedIndex);
            Assert.Equal(Assert.IsType<DisplayAlgorithmMeta>(selector.SelectedItem).Name, device.DisplayConfig.LastSelectTemplate);
            Assert.Equal(
                new[] { typeof(AlgorithmFOV2), typeof(AlgorithmMTF2), typeof(AlgorithmGhost2), typeof(AlgorithmKB), typeof(AlgorithmFindCross) }.OrderBy(type => type.Name),
                registered.Except(visible).OrderBy(type => type.Name));
        });
    }

    [Fact]
    public void DeviceCardCommandsStayBoundWithoutAWindowAndFollowTheCurrentHost()
    {
        WpfTestHost.Invoke(() =>
        {
            using var scope = new Scope();
            using var camera = new DeviceCamera(Resource("command-window"));
            var card = Assert.IsType<DisplayCamera>(camera.GetDisplayControl());
            Pump();
            var buttons = Buttons(card).ToArray();
            var property = Assert.Single(buttons, button => button.Command == camera.PropertyCommand);
            var settings = Assert.Single(buttons, button => button.Command == camera.OpenPhyCameraMangerCommand);

            void AssertHost(Window? expected)
            {
                Pump();
                Assert.All(new[] { property, settings }, button =>
                {
                    Assert.Equal(BindingStatus.Active, button.GetBindingExpression(Button.CommandParameterProperty)?.Status);
                    Assert.Same(expected, DeviceService.ResolveCommandWindow(button.CommandParameter));
                });
            }

            AssertHost(null);
            var first = new Window();
            var second = new Window();
            try
            {
                first.Content = card;
                AssertHost(first);
                first.Content = null;
                AssertHost(null);
                second.Content = card;
                AssertHost(second);
                Assert.Same(first, DeviceService.ResolveCommandWindow(first));
                Assert.Null(DeviceService.ResolveCommandWindow(null));
            }
            finally
            {
                first.Close();
                second.Close();
            }
        });

        static IEnumerable<Button> Buttons(DependencyObject root)
        {
            foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            {
                if (child is Button button) yield return button;
                foreach (var nested in Buttons(child)) yield return nested;
            }
        }
    }

    [Fact]
    public void HiddenCameraDropsQueuedPreviewWithoutRecreatingTheViewAndCanResumeAfterShowing()
    {
        WpfTestHost.Invoke(() =>
        {
            using var scope = new Scope();
            using var camera = new DeviceCamera(Resource("hidden-preview"));
            var display = Assert.IsAssignableFrom<IDisPlayControl>(camera.GetDisplayControl());
            var displays = new DisPlayManager();
            displays.IDisPlayControls.Add(display);
            var manager = DockViewManager.GetInstance();
            manager.OpenView(camera.ViewRegistration);
            var previous = camera.View;
            object service = camera.DService;
            using var first = LocalFlowFrame.Allocate(new LocalFrameMetadata { Width = 2, Height = 1, SourceBpp = 8, Channels = 1 }, 2, 0);
            camera.PublishLocalPreview(first, null, forceDisplay: true);
            displays.SetControlVisible(display, false);
            camera.PublishLocalPreview(first, null, forceDisplay: true);
            Pump();
            Assert.Null(camera.ExistingView);
            Assert.Null(previous.ImageView.ViewBitmapSource);
            Assert.Same(service, camera.DService);

            displays.SetControlVisible(display, true);
            var current = camera.View;
            using var second = LocalFlowFrame.Allocate(new LocalFrameMetadata { Width = 4, Height = 1, SourceBpp = 8, Channels = 1 }, 4, 0);
            camera.PublishLocalPreview(second, null, forceDisplay: true);
            Pump();
            Assert.NotSame(previous, current);
            Assert.Equal(4, Assert.IsAssignableFrom<BitmapSource>(current.ImageView.ViewBitmapSource).PixelWidth);
        });
    }

    [Theory]
    [InlineData("spectrum")]
    [InlineData("smu")]
    public void HiddenChartDevicesDoNotConstructResultModelsOrRetainClosedPages(string kind)
    {
        Scope? scope = null;
        DeviceService? device = null;
        try
        {
            WpfTestHost.Invoke(() =>
            {
                scope = new Scope();
                SysResourceModel resource = Resource(kind);
                DisPlayManagerConfig.Instance.HiddenControls.Add(resource.Code!);
                device = kind == "spectrum" ? new DeviceSpectrum(resource) : new DeviceSMU(resource);
                Assert.False(ChartRegistration(device).IsVisible);
                int hiddenFactories = 0;
                PresentChartResult(device, () => hiddenFactories++);
                Assert.Equal(0, hiddenFactories);
                Assert.Null(ChartRegistration(device).Current);

                var display = Assert.IsAssignableFrom<IDisPlayControl>(device.GetDisplayControl());
                var displays = new DisPlayManager();
                displays.IDisPlayControls.Add(display);
                displays.SetControlVisible(display, true);
            });
            WeakReference[] references = WpfTestHost.Invoke(() => HideChartAndCapture(device!));
            Collect(references);
            Assert.All(references, reference => Assert.False(reference.IsAlive,
                "A hidden chart device must release its old page and plot while the device service remains alive."));
            WpfTestHost.Invoke(() =>
            {
                var display = Assert.IsAssignableFrom<IDisPlayControl>(device!.GetDisplayControl());
                var displays = new DisPlayManager();
                displays.IDisPlayControls.Add(display);
                displays.SetControlVisible(display, true);
                int factories = 0;
                PresentChartResult(device, () => factories++);
                Assert.Equal(1, factories);
                Assert.NotNull(ChartRegistration(device).Current);
                Assert.Equal(1, ChartResultCount(device));
            });
        }
        finally
        {
            WpfTestHost.Invoke(() => { device?.Dispose(); scope?.Dispose(); });
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] HideChartAndCapture(DeviceService device)
    {
        var display = Assert.IsAssignableFrom<IDisPlayControl>(device.GetDisplayControl());
        var displays = new DisPlayManager();
        displays.IDisPlayControls.Add(display);
        var registration = ChartRegistration(device);
        DockViewManager.GetInstance().OpenView(registration);
        int factories = 0;
        PresentChartResult(device, () => factories++);
        Assert.Equal(1, factories);
        var view = Assert.IsAssignableFrom<UserControl>(registration.Current);
        Assert.NotNull(view.Content);
        object plot = Assert.IsAssignableFrom<FrameworkElement>(view.FindName("wpfplot1"));
        var references = new[] { new WeakReference(view), new WeakReference(plot) };
        object? service = device.GetMQTTService();
        displays.SetControlVisible(display, false);
        PresentChartResult(device, () => factories++);
        Assert.Equal(1, factories);
        Assert.Null(registration.Current);
        Assert.DoesNotContain(view, DockViewManager.GetInstance().Views);
        Assert.Same(service, device.GetMQTTService());
        return references;
    }

    private static DockViewRegistration ChartRegistration(DeviceService device) => device switch
    {
        DeviceSpectrum spectrum => spectrum.ViewRegistration,
        DeviceSMU smu => smu.ViewRegistration,
        _ => throw new ArgumentException("Unsupported chart device.", nameof(device))
    };

    private static int ChartResultCount(DeviceService device) => device switch
    {
        DeviceSpectrum spectrum => spectrum.ExistingView!.ViewResults.Count,
        DeviceSMU smu => smu.ExistingView!.ViewResults.Count,
        _ => throw new ArgumentException("Unsupported chart device.", nameof(device))
    };

    private static void PresentChartResult(DeviceService device, Action created)
    {
        if (device is DeviceSpectrum spectrum)
            spectrum.PresentResult(() => { created(); return new ViewResultSpectrum(); });
        else if (device is DeviceSMU smu)
            smu.PresentResult(() => { created(); return new ViewResultSMU(MeasurementType.Voltage, 2, [1d, 2d], [0.1d, 0.2d]); });
        else
            throw new ArgumentException("Unsupported chart device.", nameof(device));
    }

    // Protect cold-start identity and nested pane placement without restoring result content or writing user layout files.
    [Fact]
    public void ColdStartRestoresNestedDevicePanesByIdentityWithFreshEmptyViews()
    {
        WpfTestHost.Invoke(() =>
        {
            using var scope = new Scope();
            var manager = DockViewManager.GetInstance();
            var root = Assert.IsType<LayoutRoot>(scope.Pane.Root);
            var docking = new DockingManager { Layout = root };
            var layout = new DockLayoutManager(docking);
            using var flow = new DockViewRegistration(() => new ListBox(), "Flow") { PersistenceKey = "test-layout-flow" };
            using var camera = new DockViewRegistration(() => new ListBox(), "Camera") { PersistenceKey = "test-layout-camera" };
            using var smu = new DockViewRegistration(() => new ListBox(), "SMU") { PersistenceKey = "test-layout-smu" };
            foreach (var registration in new[] { flow, camera, smu }) manager.OpenView(registration);
            ((ListBox)camera.Current!).Items.Add("DO-NOT-RESTORE-RESULTS");
            var cameraDocument = scope.Pane.Children.Single(document => document.Content == camera.Current);
            var smuDocument = scope.Pane.Children.Single(document => document.Content == smu.Current);
            scope.Pane.Children.Remove(cameraDocument);
            scope.Pane.Children.Remove(smuDocument);
            scope.Pane.DockWidth = new GridLength(3, GridUnitType.Star);
            var upper = new LayoutDocumentPane { DockHeight = new GridLength(3, GridUnitType.Star) };
            var lower = new LayoutDocumentPane { DockHeight = new GridLength(2, GridUnitType.Star) };
            upper.Children.Add(cameraDocument);
            lower.Children.Add(smuDocument);
            var right = new LayoutDocumentPaneGroup { Orientation = Orientation.Vertical, DockWidth = new GridLength(2, GridUnitType.Star) };
            right.Children.Add(upper); right.Children.Add(lower);
            root.RootPanel.Children.Add(right);
            using var saved = new StringWriter();
            new XmlLayoutSerializer(docking).Serialize(saved);
            string xml = saved.ToString();
            Assert.DoesNotContain("DO-NOT-RESTORE-RESULTS", xml);
            flow.Dispose(); camera.Dispose(); smu.Dispose();

            // Re-register in another order and with renamed labels, as after a restart or device reload.
            using var newSmu = new DockViewRegistration(() => new ListBox(), "Renamed SMU") { PersistenceKey = "test-layout-smu" };
            using var newCamera = new DockViewRegistration(() => new ListBox(), "Renamed Camera") { PersistenceKey = "test-layout-camera" };
            using var newFlow = new DockViewRegistration(() => new ListBox(), "Flow") { PersistenceKey = "test-layout-flow" };
            foreach (var registration in new[] { newSmu, newCamera, newFlow }) manager.RegisterView(registration);
            Assert.Null(newCamera.Current);
            layout.RestoreLayout(new StringReader(xml));
            manager.ShowAllViews();
            var restored = docking.Layout.Descendents().OfType<LayoutDocument>().ToArray();
            Assert.Equal(3, restored.Length);
            var restoredCamera = Assert.Single(restored, document => document.ContentId == "DockView:test-layout-camera");
            var restoredSmu = Assert.Single(restored, document => document.ContentId == "DockView:test-layout-smu");
            Assert.Same(newCamera.Current, restoredCamera.Content);
            Assert.Same(newSmu.Current, restoredSmu.Content);
            Assert.Equal("Renamed Camera", restoredCamera.Title);
            Assert.Empty(((ListBox)newCamera.Current!).Items);
            var cameraPane = Assert.IsType<LayoutDocumentPane>(restoredCamera.Parent);
            var smuPane = Assert.IsType<LayoutDocumentPane>(restoredSmu.Parent);
            var group = Assert.IsType<LayoutDocumentPaneGroup>(cameraPane.Parent);
            Assert.Same(group, smuPane.Parent);
            Assert.Equal(Orientation.Vertical, group.Orientation);
            Assert.Same(cameraPane, group.Children[0]);
            Assert.Same(smuPane, group.Children[1]);
            Assert.Equal(new GridLength(3, GridUnitType.Star), cameraPane.DockHeight);
            Assert.Equal(new GridLength(2, GridUnitType.Star), smuPane.DockHeight);
            Assert.Equal(new GridLength(2, GridUnitType.Star), group.DockWidth);
            manager.SelectView(newCamera.Current!);
            Assert.Same(cameraPane, restoredCamera.Parent);
            Assert.Equal(3, docking.Layout.Descendents().OfType<LayoutDocument>().Count());

            // Reloading the same layout must also reuse the current controls and retain document-close ownership.
            Control sameCamera = newCamera.Current!;
            layout.RestoreLayout(new StringReader(xml));
            manager.ShowAllViews();
            Assert.Same(sameCamera, newCamera.Current);
            restoredCamera.Close(); // The retired layout must not release the new model's control.
            Assert.Same(sameCamera, newCamera.Current);
            var currentCameraDocument = Assert.Single(docking.Layout.Descendents().OfType<LayoutDocument>(),
                document => document.ContentId == "DockView:test-layout-camera");
            currentCameraDocument.Close();
            Assert.Null(newCamera.Current);
        });
    }

    [Theory]
    [InlineData("camera")]
    [InlineData("algorithm")]
    [InlineData("calibration")]
    public void StartupChecksOnlyVisibleImageRegistrationsWithoutCreatingTheirPages(string kind) => WpfTestHost.Invoke(() =>
    {
        using var scope = new Scope();
        using DeviceService device = CreateDevice(kind);
        DockViewRegistration registration = Registration(device);
        Assert.False(DeviceImageRuntime.HasVisibleView([]));
        registration.IsVisible = false;
        Assert.False(DeviceImageRuntime.HasVisibleView([device]));
        registration.IsVisible = true;
        Assert.True(DeviceImageRuntime.HasVisibleView([device]));
        Assert.Null(registration.Current);
    });

    [Theory]
    [InlineData("camera")]
    [InlineData("algorithm")]
    [InlineData("calibration")]
    public void DirectDeviceViewAccessStillReleasesTheViewOnDocumentClose(string kind)
    {
        WpfTestHost.Invoke(() =>
        {
            using var scope = new Scope();
            using DeviceService device = CreateDevice(kind);
            ImageView image = Image(device);
            var registration = Registration(device);
            DockViewManager.GetInstance().ActiveView(registration.Current!);
            Assert.Single(scope.Pane.Children).Close();
            Assert.Null(registration.Current);
            Assert.Throws<ObjectDisposedException>(() => image.RegisterSettingsProvider(() => []));
        });
    }

    [Theory]
    [InlineData("camera")]
    [InlineData("algorithm")]
    [InlineData("calibration")]
    public void CancelledCloseAndTabSwitchKeepTheSameUsableImage(string kind)
    {
        WpfTestHost.Invoke(() =>
        {
            using var scope = new Scope();
            using DeviceService device = CreateDevice(kind);
            DockViewRegistration registration = Registration(device);
            var manager = DockViewManager.GetInstance();
            manager.OpenView(registration);
            Control control = registration.Current!;
            ImageView image = Image(device);
            image.SetImageSource(new WriteableBitmap(64, 32, 96, 96, PixelFormats.Gray8, null));
            var source = image.ViewBitmapSource;
            var document = Assert.Single(scope.Pane.Children);
            var other = new UserControl();
            manager.ActiveView(other);
            manager.SelectView(control);
            control.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
            Assert.Same(source, image.ViewBitmapSource);

            EventHandler<CancelEventArgs> cancel = (_, e) => e.Cancel = true;
            document.Closing += cancel;
            document.Close();
            manager.OpenView(registration);
            Assert.Same(control, registration.Current);
            Assert.Same(source, image.ViewBitmapSource);
            Assert.Contains(document, scope.Pane.Children);
            Assert.Equal(2, scope.Pane.Children.Count);
            document.Closing -= cancel;
            document.Close();
            Assert.Null(registration.Current);
            Assert.Null(document.Content);
            Assert.Null(image.ViewBitmapSource);
            Assert.Throws<ObjectDisposedException>(() => image.RegisterSettingsProvider(() => []));
            manager.OpenView(registration);
            Assert.NotSame(control, registration.Current);
            Image(device).SetImageSource(new WriteableBitmap(64, 32, 96, 96, PixelFormats.Gray8, null));
            Assert.NotNull(Image(device).ViewBitmapSource);
            manager.RemoveView(other);
        });
    }

    [Fact]
    public void QueuedPreviewUsesTheNewViewAfterCloseAndReopen()
    {
        WpfTestHost.Invoke(() =>
        {
            using var scope = new Scope();
            using var camera = new DeviceCamera(Resource("queued"));
            var manager = DockViewManager.GetInstance();
            manager.OpenView(camera.ViewRegistration);
            var previous = camera.View;
            using var first = LocalFlowFrame.Allocate(new LocalFrameMetadata { Width = 2, Height = 1, SourceBpp = 8, Channels = 1 }, 2, 0);
            camera.PublishLocalPreview(first, null, forceDisplay: true);
            Assert.Single(scope.Pane.Children).Close();
            manager.OpenView(camera.ViewRegistration);
            var current = camera.View;
            using var second = LocalFlowFrame.Allocate(new LocalFrameMetadata { Width = 4, Height = 1, SourceBpp = 8, Channels = 1 }, 4, 0);
            camera.PublishLocalPreview(second, null, forceDisplay: true);
            Pump();
            Assert.NotSame(previous, current);
            Assert.Null(previous.ImageView.ViewBitmapSource);
            Assert.Equal(4, Assert.IsAssignableFrom<BitmapSource>(current.ImageView.ViewBitmapSource).PixelWidth);
        });
    }

    [Fact]
    public void QueuedCameraFlowPreviewIsDiscardedAfterItsDatabaseRetires() => WpfTestHost.Invoke(() =>
    {
        using var scope = new Scope();
        using var camera = new DeviceCamera(Resource("fixed-preview-database"));
        DockViewManager.GetInstance().OpenView(camera.ViewRegistration);
        var view = camera.View;
        MySqlConnectedEndpoint? active = null;
        MySqlConnectedEndpoint first = new(endpoint => ReferenceEquals(active, endpoint), () => throw new InvalidOperationException());
        MySqlConnectedEndpoint second = new(endpoint => ReferenceEquals(active, endpoint), () => throw new InvalidOperationException());
        active = first;
        camera.ResultDatabaseEndpoint = first;
        using var frame = LocalFlowFrame.Allocate(new LocalFrameMetadata { Width = 2, Height = 1, SourceBpp = 8, Channels = 1 }, 2, 0);
        camera.PublishLocalPreview(frame, new MeasureResultImgModel { Id = 51, Result = "stale" }, forceDisplay: true, databaseEndpoint: first);
        active = second;
        camera.ResultDatabaseEndpoint = second;
        Pump();
        Assert.Empty(view.ViewResults);
        Assert.Null(view.ImageView.ViewBitmapSource);

        camera.PublishLocalPreview(frame, new MeasureResultImgModel { Id = 51, Result = "current" }, forceDisplay: true, databaseEndpoint: second);
        Pump();
        Assert.Equal("current", Assert.Single(view.ViewResults).ResultMsg);
        Assert.Equal(2, Assert.IsType<WriteableBitmap>(view.ImageView.ViewBitmapSource).PixelWidth);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void HardwareFocusRoiFitsOnEntryAndReturnWithoutResettingManualZoom(bool completed)
    {
        WpfTestHost.Invoke(() =>
        {
            using var scope = new Scope();
            using var camera = new DeviceCamera(Resource("focus-roi-viewport"));
            DockViewManager.GetInstance().OpenView(camera.ViewRegistration);
            var view = camera.View.ImageView;
            var window = new Window { Content = camera.View, Width = 800, Height = 600, ShowActivated = false, ShowInTaskbar = false, Opacity = 0 };
            using var full = LocalFlowFrame.Allocate(new LocalFrameMetadata { Width = 320, Height = 180, SourceBpp = 8, Channels = 1 }, 320 * 180, 0);
            var manual = new Matrix(2, 0, 0, 2, 17, 23);
            Guid session = Guid.NewGuid();
            IntPtr pixels = Marshal.AllocHGlobal(96 * 96);
            try
            {
                window.Show();
                window.UpdateLayout();
                camera.PublishLocalPreview(full, null, forceDisplay: true);
                Pump();
                Matrix fullFit = view.Zoombox1.ContentMatrix;
                view.Zoombox1.RestoreView(manual);

                // Both callbacks arrive before the dispatcher displays the latest preview.
                PublishRoi();
                PublishRoi();
                Pump();
                Assert.Equal(96, Assert.IsAssignableFrom<BitmapSource>(view.ViewBitmapSource).PixelWidth);
                Matrix roiFit = view.Zoombox1.ContentMatrix;
                Assert.NotEqual(manual, roiFit);
                Assert.NotEqual(fullFit, roiFit);
                view.UpdateZoomAndScale();
                Assert.Equal(roiFit, view.Zoombox1.ContentMatrix);

                view.Zoombox1.RestoreView(manual);
                PublishRoi();
                Pump();
                Assert.Equal(manual, view.Zoombox1.ContentMatrix);

                // After cancellation the next ordinary capture supplies the restored image.
                camera.PublishLocalPreview(full, null, forceDisplay: true, focusFrame: completed);
                Pump();
                Assert.Equal(320, Assert.IsAssignableFrom<BitmapSource>(view.ViewBitmapSource).PixelWidth);
                Assert.Equal(fullFit, view.Zoombox1.ContentMatrix);
                view.Zoombox1.RestoreView(manual);
                camera.PublishLocalPreview(full, null, forceDisplay: true, focusFrame: true);
                Pump();
                Assert.Equal(manual, view.Zoombox1.ContentMatrix);

                if (!completed)
                {
                    // Resumed video can display the full frame before the next still capture.
                    session = Guid.NewGuid();
                    PublishRoi();
                    Pump();
                    Assert.Equal(roiFit, view.Zoombox1.ContentMatrix);
                    view.OpenImage(new WriteableBitmap(320, 180, 96, 96, PixelFormats.Gray8, null));
                    Pump();
                    view.Zoombox1.RestoreView(manual);
                    camera.PublishLocalPreview(full, null, forceDisplay: true);
                    Pump();
                    Assert.Equal(manual, view.Zoombox1.ContentMatrix);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(pixels);
                window.Close();
            }

            void PublishRoi() => camera.PublishLocalFocusPreview(new(pixels, 96, 96, 8, 1), 10, 1, session);
        });
    }

    [Theory]
    [InlineData(8, 1, CVImageFlipMode.None)]
    [InlineData(8, 3, CVImageFlipMode.Y)]
    [InlineData(16, 1, CVImageFlipMode.X)]
    [InlineData(16, 3, CVImageFlipMode.XY)]
    public void AutofocusProgressKeepsPixelsAfterTheNativeCallbackBufferIsFreed(int bits, int channels, CVImageFlipMode flip)
    {
        WpfTestHost.Invoke(() =>
        {
            using var scope = new Scope();
            using var camera = new DeviceCamera(Resource("focus-preview"));
            DockViewManager.GetInstance().OpenView(camera.ViewRegistration);
            var view = camera.View.ImageView;
            camera.DisplayConfig.FlipMode = flip;

            const int width = 5, height = 3;
            int sampleBytes = bits / 8, pixelBytes = channels * sampleBytes, rowBytes = width * pixelBytes;
            byte[] raw = Enumerable.Range(1, rowBytes * height).Select(index => (byte)index).ToArray();
            byte[] expected = new byte[raw.Length];
            bool reverseRows = flip is CVImageFlipMode.X or CVImageFlipMode.XY;
            bool reverseColumns = flip is CVImageFlipMode.Y or CVImageFlipMode.XY;
            bool swapRedBlue = bits == 16 && channels == 3;
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    int sourceY = reverseRows ? height - 1 - y : y;
                    int sourceX = reverseColumns ? width - 1 - x : x;
                    int sourcePixel = sourceY * rowBytes + sourceX * pixelBytes;
                    int destinationPixel = y * rowBytes + x * pixelBytes;
                    for (int channel = 0; channel < channels; channel++)
                    {
                        int sourceChannel = swapRedBlue ? 2 - channel : channel;
                        raw.AsSpan(sourcePixel + sourceChannel * sampleBytes, sampleBytes)
                            .CopyTo(expected.AsSpan(destinationPixel + channel * sampleBytes, sampleBytes));
                    }
                }

            bool previousCache = LocalCameraRawBufferPool.IsCacheEnabled;
            LocalCameraRawBufferPool.IsCacheEnabled = true;
            try
            {
                // An intermediate pooled RAW frame would evict this slot and return a full-frame allocation.
                var pool = camera.LocalCameraSession.RawBufferPool;
                pool.Return(pool.Rent(1), 1);
                IntPtr borrowed = Marshal.AllocHGlobal(raw.Length);
                try
                {
                    Marshal.Copy(raw, 0, borrowed, raw.Length);
                    camera.PublishLocalFocusPreview(new(borrowed, width, height, bits, channels), exposure: 10f, gain: 3f);
                    Assert.Null(view.ViewBitmapSource);
                    byte[] unchanged = new byte[raw.Length];
                    Marshal.Copy(borrowed, unchanged, 0, unchanged.Length);
                    Assert.Equal(raw, unchanged);
                    Marshal.Copy(new byte[raw.Length], 0, borrowed, raw.Length);
                }
                finally { Marshal.FreeHGlobal(borrowed); }

                Pump();
                var displayed = Assert.IsType<WriteableBitmap>(view.ViewBitmapSource);
                Assert.False(displayed.IsFrozen);
                Assert.Equal((width, height), (displayed.PixelWidth, displayed.PixelHeight));
                Assert.Equal((bits, channels) switch
                {
                    (8, 1) => PixelFormats.Gray8, (8, 3) => PixelFormats.Bgr24,
                    (16, 1) => PixelFormats.Gray16, _ => PixelFormats.Rgb48
                }, displayed.Format);
                byte[] displayedPixels = new byte[raw.Length];
                displayed.CopyPixels(displayedPixels, rowBytes, 0);
                Assert.Equal(expected, displayedPixels);
                Assert.Equal(1, pool.IdleBytes);
                Assert.Equal(3f, view.Document.ParameterRecord!.Gain);
                Assert.Equal(Enumerable.Repeat(10f, channels), view.Document.ParameterRecord.Exposure);
            }
            finally { LocalCameraRawBufferPool.IsCacheEnabled = previousCache; }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LateCameraResultsKeepTheRunningVideoAndRemainInHistory(bool persistedOnly)
    {
        WpfTestHost.Invoke(() =>
        {
            using var scope = new Scope();
            using var camera = new DeviceCamera(Resource("video-with-delayed-result"));
            using var pipeline = new CameraRealtimeFramePipeline();
            DockViewManager.GetInstance().OpenView(camera.ViewRegistration);
            var view = camera.View;
            ViewCameraConfig.Instance.AutoRefreshView = true;
            var results = Assert.IsType<ListView>(view.FindName("listView1"));
            view.ShowResult(new MeasureResultImgModel { Id = 10 });
            Assert.Equal(10, Assert.IsType<ViewResultImage>(results.SelectedItem).Id);
            using var captured = LocalFlowFrame.Allocate(new LocalFrameMetadata { Width = 2, Height = 1, SourceBpp = 8, Channels = 1 }, 2, 0);

            pipeline.Start(view.ImageView, showOverlayRoi: false, showOverlayMetrics: false);
            camera.DisplayConfig.IsLocalVideoOpen = true;
            view.ImageView.SetImageSource(new WriteableBitmap(4, 1, 96, 96, PixelFormats.Gray8, null));
            var live = Assert.IsAssignableFrom<BitmapSource>(view.ImageView.ViewBitmapSource);
            Assert.Equal(4, live.PixelWidth);

            var result = new MeasureResultImgModel { Id = 11 };
            if (persistedOnly) view.ShowResult(result);
            else
            {
                camera.PublishLocalPreview(captured, result, forceDisplay: true);
                Pump();
            }
            Assert.Same(live, view.ImageView.ViewBitmapSource);
            Assert.Equal(10, Assert.IsType<ViewResultImage>(results.SelectedItem).Id);
            Assert.Equal(new[] { 10, 11 }, view.ViewResults.Select(item => item.Id).Order());

            camera.DisplayConfig.IsLocalVideoOpen = false;
            pipeline.Stop(resetRealtime: true);
            results.SelectedItem = view.ViewResults.Single(item => item.Id == 11);
            if (!persistedOnly) Assert.Equal(2, Assert.IsAssignableFrom<BitmapSource>(view.ImageView.ViewBitmapSource).PixelWidth);
        });
    }

    [Fact]
    public void RealtimePreviewDetachesAndReconnectsWithoutChangingVideoState()
    {
        WpfTestHost.Invoke(() =>
        {
            using var scope = new Scope();
            using var camera = new DeviceCamera(Resource("realtime"));
            var display = Assert.IsType<DisplayCamera>(camera.GetDisplayControl());
            camera.DisplayConfig.IsLocalVideoOpen = true;
            var pipeline = Assert.IsType<CameraRealtimeFramePipeline>(typeof(DisplayCamera)
                .GetField("_localRealtimePipeline", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(display));
            var manager = DockViewManager.GetInstance();
            manager.OpenView(camera.ViewRegistration);
            var previous = camera.View;
            CameraPreviewSession previousSession = Assert.IsType<CameraPreviewSession>(pipeline.CaptureSession());
            Assert.Same(previous.ImageView, previousSession.View);
            Assert.Single(scope.Pane.Children).Close();
            Assert.True(camera.DisplayConfig.IsLocalVideoOpen);
            Assert.Null(camera.ExistingView);
            Assert.Null(pipeline.CaptureSession());
            Assert.True(previousSession.IsRetired);
            manager.OpenView(camera.ViewRegistration);
            var current = camera.View;
            Assert.NotSame(previous, current);
            Assert.Same(current.ImageView, pipeline.CaptureSession()?.View);
        });
    }

    [Fact]
    public void AbsoluteMotorPositionsAreExplicitPerCameraAndDoNotReplaceRelativeMoves()
    {
        WpfTestHost.Invoke(() =>
        {
            using var scope = new Scope();
            string path = Assert.IsType<ConfigHandler>(ConfigService.Instance).ConfigFilePath;
            using var camera = new DeviceCamera(Resource("motor-positions"));
            camera.Config.MotorConfig.IsUseMotor = true;
            var display = Assert.IsType<DisplayCamera>(camera.GetDisplayControl());
            var capture = Assert.IsType<CameraCaptureControl>(display.FindName("Capture"));
            var box = capture.AbsolutePositionBox;
            void Save(string value)
            {
                box.Text = value;
                capture.SavePositionButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            try
            {
                camera.CameraBackend.SetLocalStatus(DeviceStatusType.Opened);
                Pump();
                Assert.Equal(Visibility.Collapsed, capture.AbsolutePositionPanel.Visibility);
                capture.TextPos.Text = "-100";
                capture.CheckBoxIsAbs.IsChecked = true;
                Assert.Equal(Visibility.Visible, capture.AbsolutePositionPanel.Visibility);
                Assert.Equal(Visibility.Collapsed, capture.TextPos.Visibility);
                Assert.True(box.IsEditable);
                box.ApplyTemplate();
                var editor = Assert.IsAssignableFrom<TextBox>(box.Template.FindName("PART_EditableTextBox", box));
                editor.Text = "250000";
                Assert.True(capture.SavePositionButton.IsEnabled);
                Assert.Empty(box.Items);
                Save("invalid");
                Save("2147483648");
                Assert.Empty(box.Items);
                Assert.False(capture.SavePositionButton.IsEnabled);
                Save("250000");
                Assert.False(capture.SavePositionButton.IsEnabled);
                editor.Text = "25";
                Assert.Equal("25", box.Text);
                Assert.True(capture.SavePositionButton.IsEnabled);
                box.SelectedItem = 250000;
                Assert.Equal("250000", editor.Text);
                Save("0");
                Save("0250000");
                Assert.Equal(new[] { 0, 250000 }, camera.DisplayConfig.SavedMotorPositions);
                box.SelectedItem = 0;
                Assert.Equal("0", box.Text);
                box.SelectedItem = 250000;
                Assert.Equal("250000", box.Text);

                var row = (DockPanel)box.ItemTemplate.LoadContent();
                row.DataContext = box.SelectedItem;
                var remove = Assert.Single(row.Children.OfType<Button>());
                remove.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal("250000", box.Text);
                Assert.True(capture.SavePositionButton.IsEnabled);
                Assert.Equal(0, Assert.Single(camera.DisplayConfig.SavedMotorPositions));
                capture.CheckBoxIsAbs.IsChecked = false;
                Assert.Equal("-100", capture.TextPos.Text);
                Assert.Equal(Visibility.Visible, capture.TextPos.Visibility);

                var reloaded = new ConfigHandler { ConfigFilePath = path };
                reloaded.LoadConfigs();
                var manager = reloaded.GetRequiredService<DisplayConfigManager>();
                Assert.Equal(0, Assert.Single(manager.GetDisplayConfig<DisplayCameraConfig>(camera.Config.Code).SavedMotorPositions));
                Assert.Empty(manager.GetDisplayConfig<DisplayCameraConfig>("other-camera").SavedMotorPositions);
            }
            finally { File.Delete(path); }
        });
    }

    [Fact]
    public void CurrentPositionSavesOneNumberToTheAbsoluteListWithoutChangingTheTargetOrMoving() => WpfTestHost.Invoke(() =>
    {
        using var scope = new Scope();
        string path = Assert.IsType<ConfigHandler>(ConfigService.Instance).ConfigFilePath;
        using var camera = new DeviceCamera(Resource("saved-motor-positions"));
        camera.Config.MotorConfig.IsUseMotor = true;
        var display = Assert.IsType<DisplayCamera>(camera.GetDisplayControl());
        var capture = display.Capture;
        var box = capture.AbsolutePositionBox;
        var save = capture.SaveCurrentPositionButton;
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        try
        {
            camera.CameraBackend.SetLocalStatus(DeviceStatusType.Opened);
            Pump();
            box.ApplyTemplate();
            capture.TextPos.Text = "-100";
            box.Text = "123";
            Assert.Same(capture.CurrentPositionBox.Parent, save.Parent);
            Assert.Equal("—", capture.CurrentPositionBox.Text);
            Assert.False(save.IsEnabled);
            Click(save);
            Assert.Empty(box.Items);

            camera.Config.MotorConfig.SetReadout(0, null);
            Pump();
            Assert.True(save.IsEnabled);
            Click(save);
            Click(save);
            Assert.False(save.IsEnabled);
            Assert.Equal(0, Assert.Single(camera.DisplayConfig.SavedMotorPositions));
            Assert.False(capture.CheckBoxIsAbs.IsChecked);
            Assert.Equal("123", box.Text);
            Assert.True(capture.TryGetMoveTarget(out int target));
            Assert.Equal(-100, target);

            capture.CheckBoxIsAbs.IsChecked = true;
            box.SelectedItem = 0;
            camera.Config.MotorConfig.SetReadout(139997, null);
            Pump();
            Assert.True(save.IsEnabled);
            Click(save);
            Assert.Equal(new[] { 139997, 0 }, box.Items.Cast<int>());
            Assert.Equal(0, box.SelectedItem);
            Assert.Equal("0", box.Text);
            box.SelectedItem = 139997;
            Assert.Equal("139997", box.Text);
            Assert.True(capture.TryGetMoveTarget(out target));
            Assert.Equal(139997, target);
            Assert.False(capture.SavePositionButton.IsEnabled);

            var row = (DockPanel)box.ItemTemplate.LoadContent();
            row.DataContext = box.SelectedItem;
            Click(Assert.Single(row.Children.OfType<Button>()));
            Assert.True(save.IsEnabled);
            Assert.True(capture.SavePositionButton.IsEnabled);
            Assert.Equal(0, Assert.Single(box.Items.Cast<int>()));
            Assert.Equal("139997", box.Text);
            camera.Config.MotorConfig.SetReadout(141000, null);
            Pump();
            Click(save);
            Assert.Equal("139997", box.Text);
            Assert.Equal(141000, camera.Config.MotorConfig.Position);
            Assert.False(camera.CameraBackend.IsCommandRunning);

            var reloaded = new ConfigHandler { ConfigFilePath = path };
            reloaded.LoadConfigs();
            var manager = reloaded.GetRequiredService<DisplayConfigManager>();
            var restored = manager.GetDisplayConfig<DisplayCameraConfig>(camera.Config.Code);
            Assert.Equal(new[] { 141000, 0 }, restored.SavedMotorPositions);
            Assert.Empty(manager.GetDisplayConfig<DisplayCameraConfig>("other-camera").SavedMotorPositions);
        }
        finally { File.Delete(path); }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OldMotorPositionNamesImportAsDistinctNumbersAndDeletedEntriesStayDeleted(bool namesFirst)
    {
        const string names = """ "MotorPositionTemplates":[{"Name":"Grid","Position":4000},{"Name":"White","Position":317},{"Name":"Other","Position":317},{"Name":"Missing"}] """;
        const string values = """ "SavedMotorPositions":[4000,-461] """;
        var json = "{" + (namesFirst ? names + "," + values : values + "," + names) + "}";
        var config = Newtonsoft.Json.JsonConvert.DeserializeObject<DisplayCameraConfig>(json)!;
        Assert.Equal(new[] { 4000, -461, 317 }, config.SavedMotorPositions);
        config.SavedMotorPositions.Remove(317);
        var saved = Newtonsoft.Json.Linq.JObject.FromObject(config);
        Assert.Null(saved["MotorPositionTemplates"]);
        Assert.Equal(new[] { 4000, -461 }, saved.ToObject<DisplayCameraConfig>()!.SavedMotorPositions);
    }

    private static LocalCameraMotorTests.FakeMotor AttachTestMotor(DeviceCamera camera)
    {
        var motor = new LocalCameraMotorTests.FakeMotor();
        var session = new LocalCameraSession(new LocalCameraSessionTests.FakeNative(), camera.CameraBackend, camera.Config, motorNative: motor);
        camera.LocalCameraSession.Dispose();
        typeof(DeviceCamera).GetField("<LocalCameraSession>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(camera, session);
        return motor;
    }

    [Fact]
    public void CameraShowsMotorConnectionIndependentlyOfCameraAndPowerState() => WpfTestHost.Invoke(() =>
    {
        using var scope = new Scope();
        using var camera = new DeviceCamera(Resource("motor-connection"));
        var motor = AttachTestMotor(camera);
        var config = camera.Config.MotorConfig;
        config.IsUseMotor = true;
        config.IsCameraLinkage = false;
        config.SzComName = "COM823";
        config.eFOCUSCOMMUN = cvColorVision.FOCUS_COMMUN.VID_SERIAL;
        camera.CameraBackend.SetPreference(true);
        var display = Assert.IsType<DisplayCamera>(camera.GetDisplayControl());
        var capture = display.Capture;
        Assert.Null(display.Actions.FindName("MotorStatusText"));
        void CheckStatus(LocalMotorState state, string position, bool canRead, bool canMove)
        {
            Pump();
            Assert.Equal(state, camera.LocalCameraSession.MotorStatus.State);
            Assert.Equal(position, capture.CurrentPositionBox.Text);
            Assert.Equal(canRead, capture.ReadPositionButton.IsEnabled);
            Assert.Equal(canMove, capture.MoveButton.IsEnabled);
        }
        string? Open()
        {
            var session = camera.LocalCameraSession;
            int previousVersion = session.ConnectionVersion;
            session.Open("camera", cvColorVision.TakeImageMode.Measure_Normal, 16);
            Assert.Null(CameraPanelState.GetMotorOpenWarning(session, session.ConnectionVersion));
            return CameraPanelState.GetMotorOpenWarning(session, previousVersion);
        }
        CheckStatus(LocalMotorState.Disconnected, "—", false, false);
        motor.ConfigurationError = true;
        string? warning = Open();
        Assert.Contains("COM823", warning);
        Assert.Contains("configuration failed", warning);
        Assert.True(camera.CameraBackend.LocalOwned);
        CheckStatus(LocalMotorState.Failed, "—", false, false);
        Assert.True(capture.TakePhotoButton.IsEnabled);
        Assert.Equal(0, motor.PositionReads);
        camera.LocalCameraSession.Close(true);
        motor.ConfigurationError = false;
        motor.PositionResponse = () => (0, 0);
        Assert.Contains(EngineLocalization.Get("CameraPanel_MotorReadFailed"), Open());
        CheckStatus(LocalMotorState.ReadFailed, "—", true, true);
        motor.PositionResponse = () => (0, cvColorVision.cvErrorDefine.CV_ERR_SUCCESS);
        camera.ExecuteLocalMotor(m => m.ReadPosition());
        CheckStatus(LocalMotorState.Connected, "0", true, true);
        camera.LocalCameraSession.SetMotorPowerEnabled(false);
        CheckStatus(LocalMotorState.Connected, "0", true, false);
        camera.LocalCameraSession.Close(true);
        CheckStatus(LocalMotorState.Disconnected, "—", false, false);
        motor.PositionResponse = () => (-461, cvColorVision.cvErrorDefine.CV_ERR_SUCCESS);
        Assert.Null(Open());
        CheckStatus(LocalMotorState.Connected, "-461", true, true);
        camera.DisplayConfig.SavedMotorPositions.Add(4000);
        camera.PublishLocalMotorPosition(221, null);
        // Allow no dispatcher turn between close and reopen. Both notifications will see an open camera.
        camera.LocalCameraSession.Close(true);
        motor.PositionResponse = () => (317, cvColorVision.cvErrorDefine.CV_ERR_SUCCESS);
        Assert.Null(Open());
        CheckStatus(LocalMotorState.Connected, "317", true, true);
        Assert.True(capture.SaveCurrentPositionButton.IsEnabled);
        Assert.Equal(4000, Assert.Single(camera.DisplayConfig.SavedMotorPositions));
        Assert.Equal(0, motor.Moves);
        Assert.Equal(0, motor.Homes);
        motor.MoveResult = 0;
        var failure = Assert.Throws<InvalidOperationException>(() => camera.ExecuteLocalMotor(m => m.Move(1000, absolute: true)));
        CheckStatus(LocalMotorState.Unconfirmed, "—", true, true);
        Assert.Equal(failure.Message, camera.LocalCameraSession.MotorStatus.Detail);
        motor.PositionResponse = () => (423, cvColorVision.cvErrorDefine.CV_ERR_SUCCESS);
        camera.ExecuteLocalMotor(m => m.ReadPosition());
        CheckStatus(LocalMotorState.Connected, "423", true, true);
        Assert.Equal(1, motor.Moves);
    });

    [Fact]
    public void MotorPositionSaveFailurePreservesTheSelectionAndNumericList() => WpfTestHost.Invoke(() =>
    {
        using var scope = new Scope();
        var handler = Assert.IsType<ConfigHandler>(ConfigService.Instance);
        string path = handler.ConfigFilePath;
        using var camera = new DeviceCamera(Resource("motor-positions-failed-save"));
        camera.Config.MotorConfig.IsUseMotor = true;
        var motor = AttachTestMotor(camera);
        var display = Assert.IsType<DisplayCamera>(camera.GetDisplayControl());
        var capture = Assert.IsType<CameraCaptureControl>(display.FindName("Capture"));
        const int saved = 11000;
        camera.DisplayConfig.SavedMotorPositions.Add(saved);
        camera.DisplayConfig.SavedMotorPositions.Add(3000);
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        try
        {
            camera.LocalCameraSession.Open("camera", cvColorVision.TakeImageMode.Measure_Normal, 16);
            Pump();
            var box = capture.AbsolutePositionBox;
            box.ApplyTemplate();
            capture.CheckBoxIsAbs.IsChecked = true;
            box.SelectedItem = saved;
            Click(capture.MoveButton);
            Assert.Contains("11000", capture.PositionError.Text);
            Assert.Contains("7800", capture.PositionError.Text);
            Assert.Equal(0, motor.Moves);
            Assert.False(camera.CameraBackend.IsCommandRunning);
            // A regular file in place of the directory makes all writes fail in the test sandbox.
            File.WriteAllText(path, "{}");
            handler.ConfigFilePath = Path.Combine(path, "unwritable.json");
            camera.Config.MotorConfig.SetReadout(4000, null);
            Pump();
            Click(capture.SaveCurrentPositionButton);
            Assert.Equal(Visibility.Visible, capture.PositionError.Visibility);
            Assert.DoesNotContain("11000", capture.PositionError.Text);
            Assert.Equal(new[] { saved, 3000 }, camera.DisplayConfig.SavedMotorPositions);
            Assert.Equal(saved, box.SelectedItem);
            var row = (DockPanel)box.ItemTemplate.LoadContent();
            row.DataContext = saved;
            Click(Assert.Single(row.Children.OfType<Button>()));
            Assert.Equal(new[] { saved, 3000 }, camera.DisplayConfig.SavedMotorPositions);
            Assert.Equal(saved, box.SelectedItem);
            Assert.Equal(saved.ToString(), box.Text);
            box.Text = "4000";
            Click(capture.SavePositionButton);
            Assert.Equal(new[] { saved, 3000 }, camera.DisplayConfig.SavedMotorPositions);
            Assert.Equal("4000", box.Text);
        }
        finally
        {
            handler.ConfigFilePath = path;
            File.Delete(path);
        }
    });

    [Fact]
    public void FocusAnalysisRunsBothStagesByDefaultAndSwitchesResultsWithoutMovingOrChangingSettings() => WpfTestHost.Invoke(() =>
    {
        using var scope = new Scope();
        using var camera = new DeviceCamera(Resource("focus-analysis-stages"));
        camera.Config.MotorConfig.IsUseMotor = true;
        camera.Config.MotorConfig.MaxPosition = 1000;
        var motor = AttachTestMotor(camera);
        motor.Position = 700;
        motor.OnPreview = frame => FocusAnalysisMotorTests.CaptureEdge(motor, frame!);
        camera.CameraBackend.SetPreference(true);
        camera.LocalCameraSession.Open("camera", cvColorVision.TakeImageMode.Measure_Normal, 8);
        camera.DisplayConfig.ExpTimeR = camera.DisplayConfig.ExpTime = 150;
        camera.DisplayConfig.Gain = 1;
        string original = new LocalAutoFocusParameters(cvColorVision.EvaFunc.Variance,
            100, 500, 100, 50, 0.5, 1, 0, 300000).ToJson();
        camera.DisplayConfig.LocalAutoFocusJson = original;
        var window = new FocusAnalysisWindow(camera);
        try
        {
            Assert.True(window.AutoFineBox.IsChecked);
            Assert.True(window.RunButton.IsEnabled, window.PlanText.Text);
            window.RunButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(window.Settings.IsEnabled);
            var timer = System.Diagnostics.Stopwatch.StartNew();
            while (!window.Settings.IsEnabled && timer.Elapsed < TimeSpan.FromSeconds(10)) Pump();
            Assert.True(window.CsvButton.IsEnabled, window.Status.Text);
            Assert.True(window.PngButton.IsEnabled);
            Assert.Equal(Visibility.Visible, window.Stages.Visibility);
            Assert.True(window.FineButton.IsChecked);
            Assert.Equal(4, window.Results.Items.Count);
            Assert.Contains("63", window.Status.Text);
            string fine = window.Summary.Text;
            Assert.Contains(nameof(cvColorVision.EvaFunc.Variance), fine);
            window.CoarseButton.IsChecked = true;
            Assert.Contains("15", window.Status.Text);
            Assert.Contains(EngineLocalization.Get("FocusAnalysis_Candidate"), window.Summary.Text);
            window.FineButton.IsChecked = true;
            Assert.Equal(fine, window.Summary.Text);
            Assert.Equal(79, motor.Moves);
            Assert.Equal(700, motor.Position);
            Assert.Equal(original, camera.DisplayConfig.LocalAutoFocusJson);
            Assert.Equal("100", window.StepBox.Text);
            Assert.False(camera.CameraBackend.IsCommandRunning);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void FocusAnalysisShowsTheConfiguredTravelAndActualGridAndRejectsStaleLimits() => WpfTestHost.Invoke(() =>
    {
        using var scope = new Scope();
        using var camera = new DeviceCamera(Resource("focus-analysis-limits"));
        var motor = camera.Config.MotorConfig;
        motor.IsUseMotor = true;
        motor.MaxPosition = 250000;
        AttachTestMotor(camera);
        camera.LocalCameraSession.Open("camera", cvColorVision.TakeImageMode.Measure_Normal, 16);
        camera.DisplayConfig.ExpTimeR = camera.DisplayConfig.ExpTime = 350;
        camera.DisplayConfig.Gain = 10;
        camera.DisplayConfig.LocalAutoFocusJson = new LocalAutoFocusParameters(cvColorVision.EvaFunc.Variance,
            10000, 260000, 20000, 500, 0.3, 200, 0, 300000).ToJson();
        var window = new FocusAnalysisWindow(camera);
        try
        {
            Assert.Equal("10000", window.StartBox.Text);
            Assert.Equal("250000", window.EndBox.Text);
            Assert.Contains("260000", window.RangeText.Text);
            Assert.Contains("250000", window.RangeText.Text);
            window.StartBox.Text = "0";
            Assert.Contains("240000", window.PlanText.Text);
            Assert.Contains("39", window.PlanText.Text);
            Assert.True(window.RunButton.IsEnabled);
            window.EndBox.Text = "250001";
            Assert.False(window.RunButton.IsEnabled);
            Assert.Contains("250001", window.PlanText.Text);
            Assert.Contains("250000", window.PlanText.Text);
            window.EndBox.Text = "180000";
            Assert.True(window.RunButton.IsEnabled);
            motor.MaxPosition = 240000;
            window.StepBox.Text = "10000";
            Assert.False(window.RunButton.IsEnabled);
            Assert.Equal(EngineLocalization.Get("FocusAnalysis_Reconnect"), window.PlanText.Text);
            Assert.False(camera.CameraBackend.IsCommandRunning);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void SharedLocalVideoUsesThePhysicalMotorConfiguration()
    {
        WpfTestHost.Invoke(() =>
        {
            using var scope = new Scope();
            using var camera = new DeviceCamera(Resource("video-motor-panel"));
            var physical = (PhyCamera)RuntimeHelpers.GetUninitializedObject(typeof(PhyCamera));
            physical.SysResourceModel = Resource("physical-video-motor");
            physical.VisualChildren = [];
            physical.CalibrationParams = [];
            physical.Config = new ConfigPhyCamera();
            physical.Config.MotorConfig.IsUseMotor = true;
            camera.PhyCamera = physical;
            Assert.False(camera.Config.MotorConfig.IsUseMotor);

            var display = Assert.IsType<DisplayCamera>(camera.GetDisplayControl());
            var capture = Assert.IsType<CameraCaptureControl>(display.FindName("Capture"));
            camera.CameraBackend.SetLocalStatus(DeviceStatusType.LiveOpened);
            camera.DisplayConfig.IsLocalVideoOpen = true;
            Pump();

            Assert.Equal(Visibility.Collapsed, capture.CaptureOnlyPanel.Visibility);
            Assert.Equal(Visibility.Visible, capture.Visibility);
            Assert.Same(capture.CaptureOnlyPanel.Parent, capture.MotorControls.Parent);
            Assert.Equal(Visibility.Visible, capture.MotorControls.Visibility);
            Assert.Equal(Visibility.Visible, capture.MotorPanel.Visibility);

            camera.Config.MotorConfig.IsUseMotor = true;
            physical.Config.MotorConfig = new MotorConfig();
            Pump();
            Assert.Equal(Visibility.Collapsed, capture.MotorPanel.Visibility);

            camera.PhyCamera = null;
            Pump();
            Assert.Equal(Visibility.Visible, capture.MotorPanel.Visibility);

            camera.CameraBackend.SetLocalStatus(DeviceStatusType.Closed);
            camera.CameraBackend.BeginLocalOpen(video: true);
            Pump();
            Assert.Equal(Visibility.Collapsed, capture.MotorControls.Visibility);
        });
    }

    [Fact]
    public void FocusOverlayFollowsTheVisibleImageToolbarsAndStaysInsideThePreview() => WpfTestHost.Invoke(() =>
    {
        using var scope = new Scope();
        using var camera = new DeviceCamera(Resource("focus-layout"));
        DockViewManager.GetInstance().OpenView(camera.ViewRegistration);
        var view = camera.View;
        view.EnsureInitialized();
        view.ImageView.Config.IsToolBarTopVisible = true;
        var top = (ToolBarTray)view.ImageView.FindName("ToolBarTop");
        var chart = view.FocusChart;
        var window = new Window { Width = 800, Height = 600, Content = view, ShowActivated = false, ShowInTaskbar = false, Opacity = 0 };
        view.Margin = new Thickness(260, 76, 0, 16);
        try
        {
            window.Show();
            chart.BeginAutoFocus("Laplace");
            chart.AddAutoFocusSample(370000, 2080.14);
            chart.AddAutoFocusSample(380000, 1700);
            chart.CompleteAutoFocus(new LocalAutoFocusResult(370000, 2080.14, 2, 100)
                { Boundary = FocusBoundary.Lower, ActualPosition = 370027, VidPosition = -28563.347 });
            Pump();
            window.UpdateLayout();
            Assert.True(top.IsVisible && top.ActualHeight > 0);
            double topEdge = top.TranslatePoint(new Point(0, top.ActualHeight), view).Y;
            Assert.True(chart.ChartPanel.TranslatePoint(new Point(), view).Y >= topEdge);
            Assert.True(chart.BoundaryReadout.TranslatePoint(new Point(0, chart.BoundaryReadout.ActualHeight), view).Y <= view.ImageView.ActualHeight);
            double compactWidth = chart.ActualWidth;
            chart.HideChartButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.UpdateLayout();
            Assert.True(chart.ShowChartButton.TranslatePoint(new Point(), view).Y >= topEdge);
            chart.ShowChartButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.Width = 1350;
            Pump();
            window.UpdateLayout();
            Assert.True(chart.ActualWidth > compactWidth);
            chart.ChartDragHandle.RaiseEvent(new DragDeltaEventArgs(-2000, -2000) { RoutedEvent = Thumb.DragDeltaEvent });
            Assert.True(chart.ChartPanel.TranslatePoint(new Point(), view).Y >= topEdge);
            window.Width = 800;
            Pump();
            window.UpdateLayout();
            Assert.True(chart.ChartPanel.TranslatePoint(new Point(), view).X >= 0);
            view.ImageView.Config.IsToolBarTopVisible = false;
            Pump();
            window.UpdateLayout();
            Assert.True(chart.ChartPanel.TranslatePoint(new Point(), view).Y < topEdge);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void MotorPreviewKeepsPositionWithoutVidAndPublishesOnlyTheDisplayedFrameScore()
    {
        WpfTestHost.Invoke(() =>
        {
            using var scope = new Scope();
            using var camera = new DeviceCamera(Resource("motor-vid"));
            DockViewManager.GetInstance().OpenView(camera.ViewRegistration);
            var view = camera.View;
            view.EnsureInitialized();

            camera.Config.MotorConfig.IsUseMotor = true;
            camera.Config.MotorConfig.VID.IsUseVID = true;
            camera.Config.MotorConfig.VIDPosition = 42.5;
            camera.Config.MotorConfig.Position = 107921;
            Pump();
            Assert.Null(view.FocusChart.MotorVid);
            Assert.Null(view.FocusChart.MotorPosition);

            camera.CameraBackend.SetLocalStatus(DeviceStatusType.Opened);
            Pump();
            Assert.Equal(42.5, view.FocusChart.MotorVid);
            Assert.Equal(107921, view.FocusChart.MotorPosition);

            camera.Config.MotorConfig.VID.IsUseVID = false;
            Pump();
            Assert.Null(view.FocusChart.MotorVid);
            Assert.Equal(107921, view.FocusChart.MotorPosition);
            Assert.Equal(Visibility.Collapsed, view.FocusChart.ChartPanel.Visibility);

            using var frame = LocalFlowFrame.Allocate(new LocalFrameMetadata { Width = 20, Height = 10, SourceBpp = 8, Channels = 1 }, 200, 0);
            using var lease = frame.Acquire();
            var pixels = Enumerable.Range(0, 200).Select(i => (byte)(i % 20 < 10 ? 0 : 220)).ToArray();
            Marshal.Copy(pixels, 0, lease.RawPointer, pixels.Length);
            var source = new LocalAutoFocusFrame(lease.RawPointer, 20, 10, 8, 1);
            camera.DisplayConfig.LocalAutoFocusJson = new LocalAutoFocusParameters(cvColorVision.EvaFunc.Laplace, 0, 200000, 1000, 100, 0.5, 10, 0, 10000).ToJson();
            camera.PublishMotorMovePreview(frame, 107921, default, () => true);
            Pump();
            Assert.Contains("Laplace", view.FocusChart.ChartTitle.Text);
            Assert.Contains(source.Score(cvColorVision.EvaFunc.Laplace).ToString("G6"), view.FocusChart.ChartTitle.Text);
            Assert.Contains("107921", view.FocusChart.ChartReadout.Text);
            Assert.DoesNotContain("VID", view.FocusChart.ChartReadout.Text);
            Assert.Equal(pixels, lease.CopyRawToArray());
            Assert.Equal(Visibility.Visible, view.FocusChart.ChartPanel.Visibility);
            var previous = view.ImageView.ViewBitmapSource;
            Assert.NotNull(previous);

            bool current = true;
            camera.PublishMotorMovePreview(frame, 107921, default, () => current);
            current = false;
            camera.Config.MotorConfig.Position = 107922;
            Pump();
            Assert.Same(previous, view.ImageView.ViewBitmapSource);
            Assert.Equal(Visibility.Collapsed, view.FocusChart.ChartPanel.Visibility);
            camera.DisplayConfig.LocalAutoFocusJson = "invalid";
            camera.PublishMotorMovePreview(frame, 107922, default, () => true);
            Pump();
            Assert.NotSame(previous, view.ImageView.ViewBitmapSource);
            Assert.Equal(Visibility.Collapsed, view.FocusChart.ChartPanel.Visibility);

            camera.DisplayConfig.LocalAutoFocusJson = string.Empty;
            camera.DisplayConfig.UseLocalAutoFocus = false;
            camera.DisplayConfig.AutoFocusTemplateIndex = -1;
            camera.Config.MotorConfig.VID.IsUseVID = true;
            camera.Config.MotorConfig.VIDPosition = 42.75;
            Pump();
            camera.PublishMotorMovePreview(frame, 107922, default, () => true);
            Pump();
            Assert.Contains("Variance", view.FocusChart.ChartTitle.Text);
            Assert.Contains(source.Score(cvColorVision.EvaFunc.Variance).ToString("G6"), view.FocusChart.ChartTitle.Text);
            Assert.Contains("107922", view.FocusChart.ChartReadout.Text);
            Assert.Contains("VID", view.FocusChart.ChartReadout.Text);
            Assert.Contains(42.75.ToString(), view.FocusChart.ChartReadout.Text);

            view.FocusChart.HideChartButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(EngineLocalization.Get("CameraFocusChart_Score"), view.FocusChart.ShowChartButton.Content);
            camera.PublishLocalPreview(frame, null, forceDisplay: true);
            Pump();
            Assert.Equal("VID", view.FocusChart.ShowChartButton.Content);
            Assert.Equal(Visibility.Visible, view.FocusChart.ShowChartButton.Visibility);
            Assert.DoesNotContain("Variance", view.FocusChart.ChartTitle.Text);
            Assert.Contains("VID", view.FocusChart.ChartReadout.Text);
        });
    }

    [Theory]
    [InlineData("camera")]
    [InlineData("algorithm")]
    [InlineData("calibration")]
    public async Task ClosedViewsAndRawBuffersCanBeCollectedWhileDeviceStaysAlive(string kind)
    {
        using var sample = new RawFile();
        Scope? scope = null;
        DeviceService? device = null;
        try
        {
            WpfTestHost.Invoke(() => { scope = new Scope(); device = CreateDevice(kind); device.GetDisplayControl(); });
            for (int cycle = 0; cycle < 3; cycle++)
            {
                Task loading = WpfTestHost.Invoke(() => OpenRaw(device!, sample.Path));
                await loading.WaitAsync(TimeSpan.FromSeconds(15));
                // Publication runs before the opener releases its load gate. Await that completion,
                // so the close assertions observe cleanup rather than an in-flight load continuation.
                SemaphoreSlim gate = WpfTestHost.Invoke(() => (SemaphoreSlim)typeof(CalibratedImageCapability)
                    .GetField("_fileOpenGate", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(Image(device!).EditorContext.IImageOpen)!);
                Assert.True(await gate.WaitAsync(TimeSpan.FromSeconds(15)));
                gate.Release();
                WeakReference[] references = WpfTestHost.Invoke(() => CloseAndCapture(device!));
                Collect(references);
                Assert.All(references, reference => Assert.False(reference.IsAlive,
                    "A live device must not retain its closed view, bitmap or pinned RAW pixels."));
                WpfTestHost.Invoke(() => Assert.Null(Registration(device!).Current));
            }
        }
        finally
        {
            WpfTestHost.Invoke(() => { device?.Dispose(); scope?.Dispose(); });
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LeavingRawReleasesItsPixelsButToolbarRefreshPreservesMeasurement(bool calibrated)
    {
        using var sample = new RawFile(4, 3);
        using CVCIEFile raw = RawColorCalibrationTests.CreateRaw(4, 3, 16, 3);
        Assert.True(CVFileUtil.WriteCIEFile(sample.Path, raw));
        var transform = RawColorTransformV1.Create();
        transform.Kind = 0; transform.Channels = 3; transform.InterleavedBgr = 1;
        transform.Coefficients = [0.1, 0.02, 0.03, 0.04, 0.2, 0.06, 0.07, 0.08, 0.3];
        var snapshot = ColorCalibrationSnapshot.Create(transform, 4, 3, 16, raw.Exp, "lifetime-test");
        if (calibrated) CameraFileTestData.WriteCalibration(sample.Path, snapshot, true);
        using PoiMeasurementBuffer reference = new(raw, snapshot);
        PoiMeasurementPoint[] points = [new(1, 1, 1, 1, PoiMeasurementShape.Point)];
        var expected = PoiMeasurementService.CalculateRaw(reference, points);
        string png = System.IO.Path.ChangeExtension(sample.Path, ".png");
        Scope? scope = null;
        DeviceService? device = null;
        CVRawOpen? opener = null;
        CvRawPixelBuffer? buffer = null;
        byte[]? pixels = null;
        PoiMeasurementBuffer? measurement = null;
        try
        {
            WpfTestHost.Invoke(() =>
            {
                scope = new Scope();
                device = CreateDevice("camera");
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(2, 2, 96, 96, PixelFormats.Gray8, null, new byte[] { 1, 2, 3, 4 }, 2)));
                using var stream = File.Create(png);
                encoder.Save(stream);
            });
            await WpfTestHost.Invoke(() => OpenRaw(device!, sample.Path)).WaitAsync(TimeSpan.FromSeconds(15));
            WpfTestHost.Invoke(() =>
            {
                ImageView image = Image(device!);
                opener = Assert.IsType<CVRawOpen>(image.EditorContext.IImageOpen);
                buffer = GetOpenerField<CvRawPixelBuffer>(opener, "_rawPixels")!;
                pixels = GetRawPixels(buffer);
                Assert.Equal(raw.Data, pixels);
                measurement = GetOpenerField<PoiMeasurementBuffer>(opener, "_measurementBuffer");
                image.IEditorToolFactory.ApplyImageOpenTools(opener);
                image.IEditorToolFactory.ApplyImageOpenTools(opener);
                Assert.Same(pixels, GetRawPixels(buffer));
                if (calibrated)
                {
                    Assert.NotNull(measurement);
                    Assert.Same(pixels, measurement.RawSource!.BorrowRaw(file => file.Data));
                    Assert.Equal(expected, PoiMeasurementService.CalculateRaw(measurement, points));
                }
                else Assert.Null(measurement);
            });

            await WpfTestHost.Invoke(() => BeginOpen(Image(device!), png)).WaitAsync(TimeSpan.FromSeconds(15));
            await WpfTestHost.Invoke(() => Image(device!).PendingContentRelease).WaitAsync(TimeSpan.FromSeconds(15));
            WpfTestHost.Invoke(() =>
            {
                Assert.Null(GetRawPixels(buffer!));
                Assert.Null(GetOpenerField<PoiMeasurementBuffer>(opener!, "_measurementBuffer"));
                if (calibrated) Assert.Throws<ObjectDisposedException>(() => measurement!.RawSource!.BorrowRaw(file => file.Data));
                Assert.Equal(2, ((BitmapSource)Image(device!).ViewBitmapSource).PixelWidth);
            });

            await WpfTestHost.Invoke(() => BeginOpen(Image(device!), sample.Path)).WaitAsync(TimeSpan.FromSeconds(15));
            WpfTestHost.Invoke(() =>
            {
                Assert.Same(opener, Image(device!).EditorContext.IImageOpen);
                var reopened = GetRawPixels(GetOpenerField<CvRawPixelBuffer>(opener!, "_rawPixels")!);
                Assert.NotSame(pixels, reopened);
                Assert.Equal(raw.Data, reopened);
                if (calibrated) Assert.Equal(expected, PoiMeasurementService.CalculateRaw(GetOpenerField<PoiMeasurementBuffer>(opener!, "_measurementBuffer")!, points));
            });
        }
        finally
        {
            WpfTestHost.Invoke(() => { device?.Dispose(); scope?.Dispose(); });
            File.Delete(png);
        }
    }

    [Fact]
    public async Task RetiringQueuedRawLoadCannotPublishOrClearTheNextImage()
    {
        using var first = new RawFile(4, 3);
        using var second = new RawFile(3, 2);
        Scope? scope = null;
        DeviceService? device = null;
        SemaphoreSlim? gate = null;
        bool held = false;
        try
        {
            WpfTestHost.Invoke(() => { scope = new Scope(); device = CreateDevice("camera"); });
            await WpfTestHost.Invoke(() => OpenRaw(device!, first.Path)).WaitAsync(TimeSpan.FromSeconds(15));
            CVRawOpen opener = WpfTestHost.Invoke(() => Assert.IsType<CVRawOpen>(Image(device!).EditorContext.IImageOpen));
            gate = GetOpenerField<SemaphoreSlim>(opener, "_fileOpenGate")!;
            Assert.True(await gate.WaitAsync(TimeSpan.FromSeconds(15)));
            held = true;
            CvRawPixelBuffer retired = GetOpenerField<CvRawPixelBuffer>(opener, "_rawPixels")!;
            byte[] originalPixels = GetRawPixels(retired)!;
            Task load = WpfTestHost.Invoke(() =>
            {
                ImageView image = Image(device!);
                // The old request and its release both wait behind a controlled reader.
                image.OpenImage(second.Path);
                Assert.Same(originalPixels, GetRawPixels(GetOpenerField<CvRawPixelBuffer>(opener, "_rawPixels")!));
                image.Clear();
                Assert.False(image.PendingContentRelease.IsCompleted);
                return BeginOpen(image, first.Path);
            });
            gate.Release(); held = false;
            await load.WaitAsync(TimeSpan.FromSeconds(15));
            await WpfTestHost.Invoke(() => Image(device!).PendingContentRelease).WaitAsync(TimeSpan.FromSeconds(15));
            WpfTestHost.Invoke(() =>
            {
                Assert.Null(GetRawPixels(retired));
                Assert.NotNull(GetRawPixels(GetOpenerField<CvRawPixelBuffer>(opener, "_rawPixels")!));
                Assert.Equal(first.Path, Image(device!).Config.FilePath);
                Assert.Equal(4, ((BitmapSource)Image(device!).ViewBitmapSource).PixelWidth);
            });
        }
        finally
        {
            if (held) gate!.Release();
            WpfTestHost.Invoke(() => { device?.Dispose(); scope?.Dispose(); });
        }
    }

    private static T? GetOpenerField<T>(CVRawOpen opener, string name) where T : class
        => (T?)typeof(CalibratedImageCapability).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(opener);

    private static byte[]? GetRawPixels(CvRawPixelBuffer buffer)
        => (byte[]?)typeof(CvRawPixelBuffer).GetField("pixels", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(buffer);

    private static Task BeginOpen(ImageView image, string path)
    {
        TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<ImageViewImageSourceLoadedEventArgs>? handler = null;
        handler = (_, _) => { image.ImageSourceLoaded -= handler; completion.TrySetResult(); };
        image.ImageSourceLoaded += handler;
        image.OpenImage(path);
        return completion.Task;
    }

    private static Task OpenRaw(DeviceService device, string path)
    {
        DockViewManager.GetInstance().OpenView(Registration(device));
        ImageView image = Image(device);
        image.IEditorToolFactory.IEditorTools.Clear();
        image.IEditorToolFactory.IImageOpens[".cvraw"] = new CVRawOpen(image.EditorContext);
        TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<ImageViewImageSourceLoadedEventArgs>? handler = null;
        handler = (_, _) => { image.ImageSourceLoaded -= handler; completion.TrySetResult(); };
        image.ImageSourceLoaded += handler;
        image.OpenImage(path);
        return completion.Task;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] CloseAndCapture(DeviceService device)
    {
        Control control = Registration(device).Current!;
        ImageView image = Image(device);
        using (var lease = image.AcquireImageFrame()) Assert.NotNull(lease);
        var opener = Assert.IsType<CVRawOpen>(image.EditorContext.IImageOpen);
        object raw = typeof(CalibratedImageCapability).GetField("_rawPixels", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(opener)!;
        object pixels = raw.GetType().GetField("pixels", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(raw)!;
        var references = new[] { new WeakReference(control), new WeakReference(image), new WeakReference(image.ViewBitmapSource), new WeakReference(pixels) };

        // Exercise menu closures as well as the columns retained by the global preferences.
        var list = Assert.IsType<ListView>(control.FindName("listView1"));
        var columns = Assert.IsType<ObservableCollection<GridViewColumnVisibility>>(
            control.GetType().GetProperty("GridViewColumnVisibilitys")!.GetValue(control));
        columns.First().IsVisible = false;
        control.GetType().GetMethod("ContextMenu_Opened", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(control, [list.ContextMenu, new RoutedEventArgs()]);

        DockViewManager.GetInstance().CloseView(control);
        Assert.Null(image.ViewBitmapSource);
        Assert.Null(raw.GetType().GetField("pixels", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(raw));
        Assert.DoesNotContain(control, DockViewManager.GetInstance().Views);
        Pump();
        return references;
    }

    private static void Collect(WeakReference[] references)
    {
        for (int i = 0; i < 3 && references.Any(reference => reference.IsAlive); i++)
        {
            WpfTestHost.Invoke(Pump);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
    }

    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static SysResourceModel Resource(string kind) => new()
    {
        Id = -2, Code = $"dock-lifetime-{kind}-{Guid.NewGuid():N}", Name = "Offline view lifecycle", Value = "{}"
    };

    private static DeviceService CreateDevice(string kind) => kind switch
    {
        "camera" => new DeviceCamera(Resource(kind)),
        "algorithm" => new DeviceAlgorithm(Resource(kind)),
        "calibration" => new DeviceCalibration(Resource(kind)),
        _ => throw new ArgumentException(kind)
    };

    private static DockViewRegistration Registration(DeviceService device) => device switch
    {
        DeviceCamera camera => camera.ViewRegistration,
        DeviceAlgorithm algorithm => algorithm.ViewRegistration,
        DeviceCalibration calibration => calibration.ViewRegistration,
        _ => throw new ArgumentException("Unsupported device.", nameof(device))
    };

    private static ImageView Image(DeviceService device) => device switch
    {
        DeviceCamera camera => camera.View.ImageView,
        DeviceAlgorithm algorithm => algorithm.View.ImageView,
        DeviceCalibration calibration => calibration.View.ImageView,
        _ => throw new ArgumentException("Unsupported device.", nameof(device))
    };

    private sealed class TestDisplayControl(string key, string name) : UserControl, IDisPlayControl
    {
        public event RoutedEventHandler Selected { add { } remove { } }
        public event RoutedEventHandler Unselected { add { } remove { } }
        public event EventHandler SelectChanged { add { } remove { } }
        public bool IsSelected { get; set; }
        public string DisPlayName => name;
        public string PersistenceKey => key;
    }

    private sealed class DisposableTestView : UserControl, IDisposable
    {
        public bool IsDisposed { get; private set; }
        public void Dispose() => IsDisposed = true;
    }

    private sealed class Scope : IDisposable
    {
        private readonly IConfigService? _previousConfig = ConfigService.Instance;
        private readonly LayoutDocumentPane _previousPane = WorkspaceManager.LayoutDocumentPane;
        private readonly LayoutRoot _previousRoot = WorkspaceManager.layoutRoot;
        private readonly List<ResourceDictionary> _dictionaries = [];
        private readonly DockViewManager _manager = DockViewManager.GetInstance();
        private readonly Action<Control>? _active;
        private readonly Action<Control>? _select;
        private readonly Action<Control>? _added;
        private readonly Action<Control>? _removed;
        private readonly Action<Control, string>? _title;
        private readonly Action? _showAll;
        private readonly Control? _lastActive;
        private readonly Control[] _views;
        private readonly DockViewRegistration[] _registrationsBefore;
        public LayoutDocumentPane Pane { get; } = new();

        // DockViewManager is a process-wide singleton; other test classes leave views and registrations
        // behind, and ShowAllViews would re-open them into this scope's pane.
        private List<DockViewRegistration> Registrations => (List<DockViewRegistration>)typeof(DockViewManager)
            .GetField("_registrations", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_manager)!;

        public Scope()
        {
            _views = _manager.Views.ToArray();
            _registrationsBefore = Registrations.ToArray();
            _manager.Views.Clear();
            Registrations.Clear();
            _active = _manager.ActiveViewHandler;
            _select = _manager.SelectViewHandler;
            _added = _manager.ViewAddedHandler;
            _removed = _manager.ViewRemovedHandler;
            _title = _manager.ViewTitleChangedHandler;
            _showAll = _manager.ShowAllViewsHandler;
            _lastActive = _manager.LastActiveView;
            TestEnvironment.SetConfig(new ConfigHandler { IsAutoSave = false });
            foreach (string uri in ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase))
            {
                var dictionary = new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) };
                _dictionaries.Add(dictionary);
                Application.Current.Resources.MergedDictionaries.Add(dictionary);
            }
            var root = new LayoutRoot { RootPanel = new LayoutPanel() };
            root.RootPanel.Children.Add(Pane);
            WorkspaceManager.layoutRoot = root;
            WorkspaceManager.LayoutDocumentPane = Pane;
            DockViewManagerHost.Initialize();
        }

        public void Dispose()
        {
            _manager.ActiveViewHandler = _active;
            _manager.SelectViewHandler = _select;
            _manager.ViewAddedHandler = _added;
            _manager.ViewRemovedHandler = _removed;
            _manager.ViewTitleChangedHandler = _title;
            _manager.ShowAllViewsHandler = _showAll;
            _manager.LastActiveView = _lastActive;
            _manager.Views.Clear();
            _manager.Views.AddRange(_views);
            Registrations.Clear();
            Registrations.AddRange(_registrationsBefore);
            WorkspaceManager.LayoutDocumentPane = _previousPane;
            WorkspaceManager.layoutRoot = _previousRoot;
            TestEnvironment.SetConfig(_previousConfig!);
            foreach (var dictionary in _dictionaries) Application.Current.Resources.MergedDictionaries.Remove(dictionary);
        }
    }

    private sealed class RawFile : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"dock-lifetime-{Guid.NewGuid():N}.cvraw");
        public RawFile(int width = 1024, int height = 1024)
        {
            using var raw = new CVCIEFile
            {
                Version = 1, FileExtType = CVType.Raw, Cols = width, Rows = height, Bpp = 16, Channels = 3,
                Exp = [1, 1, 1], Data = new byte[width * height * 6]
            };
            Assert.True(CVFileUtil.WriteCIEFile(Path, raw));
        }
        public void Dispose() { CVFileReadCache.Release(); File.Delete(Path); }
    }
}
