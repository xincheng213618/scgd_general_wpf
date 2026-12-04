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
using ColorVision.Engine.Templates.Jsons.FOV2;
using ColorVision.Engine.Templates.Jsons.Ghost2;
using ColorVision.Engine.Templates.Jsons.KB;
using ColorVision.Engine.Templates.Jsons.MTF2;
using ColorVision.Engine.Templates.Jsons.OLEDAOI.FPForQuardImg;
using ColorVision.Core;
using ColorVision.FileIO;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Abstractions;
using ColorVision.ImageEditor.Documents;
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
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

public sealed class DockViewLifecycleTests
{
    [Fact]
    public void AlgorithmDevicePanelFiltersItsDropdownWithoutRemovingServiceAlgorithms()
    {
        WpfTestHost.Invoke(() =>
        {
            using var scope = new Scope();
            using var device = new DeviceAlgorithm(Resource("algorithm-panel"));
            var manager = DisplayAlgorithmManager.GetInstance();
            Type[] hidden = [typeof(AlgorithmFOV2), typeof(AlgorithmMTF2), typeof(AlgorithmGhost2), typeof(AlgorithmKB)];
            device.DisplayConfig.LastSelectTemplate = Assert.Single(manager.AlgorithmMetas, meta => meta.Type == typeof(AlgorithmGhost2)).Name;

            var panel = Assert.IsType<DisplayAlgorithm>(device.GetDisplayControl());
            var dropdown = Assert.IsType<ComboBox>(panel.FindName("CB_Algorithms"));
            var items = dropdown.Items.Cast<DisplayAlgorithmMeta>().ToArray();
            Assert.Contains(items, meta => meta.Type == typeof(AlgorithmFPForQuardImg));
            Assert.Same(items[0], dropdown.SelectedItem);
            Assert.Equal(items[0].Name, device.DisplayConfig.LastSelectTemplate);
            foreach (Type type in hidden)
            {
                Assert.DoesNotContain(items, meta => meta.Type == type);
                Assert.IsType(type, manager.CreateAlgorithm(type, device));
            }
        });
    }

    [Fact]
    public void PinningACameraReordersItsGroupAndKeepsItsHeaderActionsAligned()
    {
        WpfTestHost.Invoke(() =>
        {
            using var scope = new Scope();
            using var device = new DeviceCamera(Resource("pin-camera"));
            var camera = Assert.IsType<DisplayCamera>(device.GetDisplayControl());
            var first = new TestDisplayControl("first-in-group", "First");
            var other = new TestDisplayControl("other-group", "Other group");
            var displays = new DisPlayManager();
            var group = new DisPlayGroupConfig { Name = "Devices" };
            displays.Groups.Add(group);
            var config = DisPlayManagerConfig.Instance;
            config.ControlGroups[first.PersistenceKey] = group.Id;
            config.ControlGroups[camera.PersistenceKey] = group.Id;
            config.StoreIndex[first.PersistenceKey] = 0;
            config.StoreIndex[camera.PersistenceKey] = 1;

            using var source = new HwndSource(new HwndSourceParameters("Device card header test", 320, 600));
            var host = new StackPanel();
            source.RootVisual = host;
            displays.Init(new Window(), host);
            displays.ReplaceControls([other, first, camera]);
            displays.SelectControl(first);
            displays.SetControlExpanded(camera, false);
            var groupPanel = Assert.IsType<StackPanel>(camera.Parent);
            var otherPanel = other.Parent;
            var header = Assert.IsType<DisplayControlHeader>(camera.FindName("DisplayHeaderRow"));
            var headerPanel = Assert.IsType<DockPanel>(header.Child);
            var actions = Assert.Single(headerPanel.Children.OfType<DisplayControlHeaderActions>());
            var info = Assert.IsType<Button>(actions.Content);

            host.UpdateLayout();
            var pin = Assert.IsType<DisplayPinButton>(actions.Template.FindName("PinButton", actions));
            Assert.Same(device.PropertyCommand, info.Command);

            void AssertHeaderLayout(bool pinned)
            {
                host.UpdateLayout();
                Point pinCenter = pin.TranslatePoint(new Point(pin.ActualWidth / 2, pin.ActualHeight / 2), header);
                Point infoCenter = info.TranslatePoint(new Point(info.ActualWidth / 2, info.ActualHeight / 2), header);
                Assert.Equal(new Size(24, 24), pin.RenderSize);
                Assert.Equal(pin.RenderSize, info.RenderSize);
                Assert.Equal(infoCenter.Y, pinCenter.Y, precision: 8);
                Assert.Equal(pinned ? 24 : -24, pinCenter.X - infoCenter.X, precision: 8);
            }

            AssertHeaderLayout(pinned: false);
            Assert.Equal(headerPanel.ActualHeight, header.ActualHeight);
            Assert.Equal(1, camera.Margin.Bottom);
            Assert.False(pin.IsHitTestVisible);
            Assert.False(info.IsHitTestVisible);
            Assert.Equal(0, pin.Opacity);
            Assert.Equal(0, info.Opacity);

            displays.SetPinned(camera, true);
            Assert.Same(camera, groupPanel.Children[0]);
            Assert.Same(first, groupPanel.Children[1]);
            Assert.Same(otherPanel, other.Parent);
            Assert.Same(first, displays.SelectedControl);
            Assert.False(displays.IsControlExpanded(camera));
            Assert.True(pin.IsChecked);
            Assert.True(pin.IsHitTestVisible);
            Assert.Equal(1, pin.Opacity);
            Assert.Equal(1, config.StoreIndex[camera.PersistenceKey]);
            AssertHeaderLayout(pinned: true);

            displays.SetPinned(camera, false);
            Assert.Same(camera, groupPanel.Children[1]);
            Assert.False(pin.IsChecked);
            Assert.False(pin.IsHitTestVisible);
            AssertHeaderLayout(pinned: false);
        });
    }

    [Fact]
    public void TogglingDeviceTitleKeepsItsHitAreaAndAlignsExpandedControls()
    {
        WpfTestHost.Invoke(() =>
        {
            using var scope = new Scope();
            using var device = new DeviceCamera(Resource("header-spacing"));
            var camera = Assert.IsType<DisplayCamera>(device.GetDisplayControl());
            using var source = new HwndSource(new HwndSourceParameters("Device header spacing", 320, 600));
            source.RootVisual = camera;
            var header = Assert.IsType<DisplayControlHeader>(camera.FindName("DisplayHeaderRow"));
            var title = Assert.IsType<ToggleButton>(camera.FindName("DisplayHeaderToggle"));
            var body = Assert.IsType<Border>(camera.FindName("DisPlayBorder"));
            var actions = Assert.IsAssignableFrom<FrameworkElement>(camera.FindName("Actions"));
            var toggle = Assert.IsAssignableFrom<IToggleProvider>(
                new ToggleButtonAutomationPeer(title).GetPattern(PatternInterface.Toggle));
            camera.UpdateLayout();
            var caption = Assert.IsType<ContentPresenter>(ViewHelper.FindVisualChild<ContentPresenter>(title));
            var chevron = Assert.IsAssignableFrom<FrameworkElement>(title.Template.FindName("Chevron", title));

            double Top(FrameworkElement element) => element.TranslatePoint(new Point(), camera).Y;
            Rect TitleBounds() => new(title.TranslatePoint(new Point(), camera), title.RenderSize);
            var hitArea = TitleBounds();
            double captionTop = Top(caption);
            double chevronTop = Top(chevron);

            void AssertExpandedControls()
            {
                Assert.True(title.IsChecked);
                Assert.Equal(Visibility.Visible, body.Visibility);
                Assert.Equal(Top(header) + header.ActualHeight, Top(body), precision: 8);
                Assert.Equal(body.BorderThickness.Top + 4, Top(actions) - Top(body), precision: 8);
            }

            void AssertTitlePosition()
            {
                Assert.Equal(captionTop, Top(caption), precision: 8);
                Assert.Equal(chevronTop, Top(chevron), precision: 8);
                Assert.Equal(hitArea, TitleBounds());
                double middle = hitArea.Left + hitArea.Width / 2;
                foreach (double y in new[] { hitArea.Top + 1, hitArea.Bottom - 1 })
                {
                    var hit = Assert.IsAssignableFrom<DependencyObject>(camera.InputHitTest(new Point(middle, y)));
                    Assert.True(hit == title || title.IsAncestorOf(hit));
                }
            }

            AssertExpandedControls();
            AssertTitlePosition();

            toggle.Toggle();
            camera.UpdateLayout();
            Assert.False(title.IsChecked);
            Assert.Equal(Visibility.Collapsed, body.Visibility);
            AssertTitlePosition();

            toggle.Toggle();
            camera.UpdateLayout();
            AssertExpandedControls();
            AssertTitlePosition();
        });
    }

    [Fact]
    public void MovingDeviceCardsReordersOnlyTheEligibleSlotsAndSelfDropIsHandled()
    {
        WpfTestHost.Invoke(() =>
        {
            using var scope = new Scope();
            var displays = new DisPlayManager();
            var config = DisPlayManagerConfig.Instance;
            var group = new DisPlayGroupConfig { Name = "Other devices" };
            displays.Groups.Add(group);
            var a = new TestDisplayControl("move-a", "A");
            var b = new TestDisplayControl("move-b", "B");
            var c = new TestDisplayControl("move-c", "C");
            var d = new TestDisplayControl("move-d", "D");
            var other = new TestDisplayControl("move-other", "Other");
            config.ControlGroups[other.PersistenceKey] = group.Id;
            var host = new StackPanel();
            var cards = new[] { a, b, c, d };
            displays.Init(new Window { Content = host }, host);
            displays.ReplaceControls([a, b, c, d, other]);

            void AssertBaseOrder(params TestDisplayControl[] order) =>
                Assert.Equal(order, cards.OrderBy(card => config.StoreIndex[card.PersistenceKey]));

            displays.SetPinned(b, true);
            displays.SetPinned(d, true);
            Assert.Equal<IDisPlayControl>([b, d, a, c, other], displays.IDisPlayControls);
            AssertBaseOrder(a, b, c, d);

            displays.MoveControl(d, -1);
            Assert.Equal<IDisPlayControl>([d, b, a, c, other], displays.IDisPlayControls);
            var deviceGroupPanel = Assert.IsType<StackPanel>(d.Parent);
            Assert.Equal<TestDisplayControl>([d, b, a, c], deviceGroupPanel.Children.OfType<TestDisplayControl>());
            AssertBaseOrder(a, d, c, b);

            displays.MoveControl(b, 1);
            displays.MoveControl(a, -1);
            displays.MoveControl(other, -1);
            AssertBaseOrder(a, d, c, b);

            var data = new DataObject("ColorVision.UI.DisPlayControl", a.PersistenceKey);
            var groupsBeforeDrop = config.ControlGroups.OrderBy(entry => entry.Key).ToArray();
            ConstructorInfo dropConstructor = Assert.Single(typeof(DragEventArgs).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic));
            var drop = (DragEventArgs)dropConstructor.Invoke([data, DragDropKeyStates.None, DragDropEffects.Move, a, new Point()]);
            drop.RoutedEvent = DragDrop.DropEvent;
            a.RaiseEvent(drop);
            Assert.True(drop.Handled);
            Assert.Equal(groupsBeforeDrop, config.ControlGroups.OrderBy(entry => entry.Key));
            AssertBaseOrder(a, d, c, b);

            displays.SetPinned(b, false);
            displays.SetPinned(d, false);
            AssertBaseOrder(a, d, c, b);
            displays.SetControlVisible(d, false);
            displays.MoveControl(c, -1);
            AssertBaseOrder(c, d, a, b);
            displays.MoveControl(d, 1);
            AssertBaseOrder(c, a, d, b);
        });
    }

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
    public void ACallbackForARetiredDeviceDoesNotBlockItsReplacementsLayout()
    {
        WpfTestHost.Invoke(() =>
        {
            using var scope = new Scope();
            var manager = DockViewManager.GetInstance();
            const string key = "replacement-device";
            using var retired = new DockViewRegistration(() => new DisposableTestView(), "Original") { PersistenceKey = key };
            manager.OpenView(retired);
            var oldView = Assert.IsType<DisposableTestView>(retired.Current);
            retired.Dispose();

            // The removed device's display card can still have a pending open callback.
            manager.OpenView(retired);
            Assert.True(oldView.IsDisposed);
            Assert.Null(retired.Current);

            using var replacement = new DockViewRegistration(() => new DisposableTestView(), "Replacement") { PersistenceKey = key };
            manager.RegisterView(replacement);
            Assert.True(manager.TryGetViewForLayout("DockView:" + key, out var restored));
            manager.ShowAllViews();
            Assert.Same(restored, Assert.Single(scope.Pane.Children).Content);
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

    [Fact]
    public void SpectrumRenderingVisibilityPreservesIndividualColumnPreferences()
    {
        WpfTestHost.Invoke(() =>
        {
            using var scope = new Scope();
            using var device = new DeviceSpectrum(Resource("spectrum"));
            var config = ViewSpectrumConfig.Instance;
            Assert.True(config.IsShowColorRendering);
            config.IsShowColorRendering = false;
            using var view = new ViewSpectrum(device);
            var list = Assert.IsType<ListView>(view.FindName("listView1"));
            var grid = Assert.IsType<GridView>(list.View);
            var renderingColumns = Enumerable.Range(1, 15).Select(index => $"R{index}Column")
                .Prepend("RaColumn").Append("RenderingStatusColumn")
                .Select(name => Assert.IsType<GridViewColumn>(view.FindName(name))).ToArray();
            Assert.All(renderingColumns, column => Assert.DoesNotContain(column, grid.Columns));

            config.IsShowColorRendering = true;
            Assert.All(renderingColumns, column => Assert.Contains(column, grid.Columns));
            var columnMenu = Assert.IsType<ContextMenu>(list.FindResource("ItemContextMenu"));
            columnMenu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
            var r9 = Assert.Single(columnMenu.Items.OfType<MenuItem>(), item => Equals(item.Header, "R9"));
            var r9Column = Assert.Single(renderingColumns, column => Equals(column.Header, r9.Header));
            r9.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.DoesNotContain(r9Column, grid.Columns);

            config.IsShowColorRendering = false;
            device.DisplayConfig.IsLuminousFluxMode = true;
            columnMenu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
            Assert.Equal(Visibility.Collapsed, r9.Visibility);
            Assert.All(renderingColumns, column => Assert.DoesNotContain(column, grid.Columns));

            config.IsShowColorRendering = true;
            Assert.All(renderingColumns.Where(column => column != r9Column),
                column => Assert.Contains(column, grid.Columns));
            Assert.DoesNotContain(r9Column, grid.Columns);
        });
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
    public void DockedCameraReportsItsDisplayedImageAsTheActiveDocument() => WpfTestHost.Invoke(() =>
    {
        using var scope = new Scope();
        using var camera = new DeviceCamera(Resource("image-status"));
        DockViewManager.GetInstance().OpenView(camera.ViewRegistration);
        var view = camera.View;
        var provider = Assert.IsAssignableFrom<IActiveDocumentStatusProvider>(Assert.Single(scope.Pane.Children).Content);
        Assert.Same(view, provider);
        Assert.Empty(provider.GetActiveStatusBarItems());

        object? updateSource = null;
        provider.StatusBarItemsChanged += (sender, _) => updateSource = sender;
        view.ImageView.SetImageSource(new WriteableBitmap(4, 3, 96, 96, PixelFormats.Gray8, null));
        Assert.Same(provider, updateSource);
        var imageStatus = Assert.Single(provider.GetActiveStatusBarItems());
        Assert.Same(Assert.Single(view.ImageView.GetActiveStatusBarItems()).Source, imageStatus.Source);

        updateSource = null;
        view.ImageView.Clear();
        Assert.Same(provider, updateSource);
        Assert.Empty(provider.GetActiveStatusBarItems());
    });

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
    public void CameraViewBindsTheCurrentMotorVidWhenMappingIsEnabled()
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
            Assert.Null(view.FocusChart.MotorPosition);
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

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference[], Task) RetireLargeImage(DeviceService device, bool closeView)
    {
        ImageView image = Image(device);
        var opener = Assert.IsType<CVRawOpen>(image.EditorContext.IImageOpen);
        object raw = typeof(CalibratedImageCapability).GetField("_rawPixels", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(opener)!;
        object pixels = raw.GetType().GetField("pixels", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(raw)!;
        var references = new[] { new WeakReference(image.ViewBitmapSource), new WeakReference(pixels) };
        if (closeView) Assert.Single(WorkspaceManager.LayoutDocumentPane.Children).Close();
        else image.Clear();
        Assert.Null(image.ViewBitmapSource);
        return (references, ImageMemoryReclaimer.PendingCollection);
    }

    [Fact]
    public void CieProbeReplacementStopsHiddenPixelReadoutAndRestoresNormalTool()
    {
        Assert.NotNull(typeof(IEditorToolFactory).GetMethod(nameof(IEditorToolFactory.ApplyImageOpenTools), [typeof(IImageOpen)]));
        WpfTestHost.Invoke(() =>
        {
            using var scope = new Scope();
            using var image = new ImageView();
            image.SetImageSource(new WriteableBitmap(200, 200, 96, 96, PixelFormats.Gray8, null));
            var factory = image.IEditorToolFactory;
            var normal = Assert.Single(factory.IEditorTools.OfType<MouseMagnifierManager>());
            int childCount = VisualTreeHelper.GetChildrenCount(image.ImageShow);
            normal.IsChecked = true;
            factory.RefreshToolBars();
            Assert.True(normal.IsChecked);
            Assert.Equal(childCount + 1, VisualTreeHelper.GetChildrenCount(image.ImageShow));

            var opener = new CVRawOpen(image.EditorContext);
            opener.AttachLiveCvcie(image, 200, 200, 32, 1, new byte[200 * 200 * sizeof(float)], [1]);
            Assert.False(normal.IsChecked);
            Assert.Equal(childCount, VisualTreeHelper.GetChildrenCount(image.ImageShow));
            var probe = Assert.IsAssignableFrom<IEditorToggleTool>(factory.GetIEditorTool(nameof(MouseMagnifierManager)));
            Assert.NotSame(normal, probe);
            probe.IsChecked = true;
            image.ImageShow.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount) { RoutedEvent = Mouse.MouseEnterEvent });
            Assert.Equal(childCount + 1, VisualTreeHelper.GetChildrenCount(image.ImageShow));

            factory.ApplyImageOpenTools(null);
            Assert.False(probe.IsChecked);
            Assert.Same(normal, factory.GetIEditorTool(nameof(MouseMagnifierManager)));
            Assert.Equal(childCount, VisualTreeHelper.GetChildrenCount(image.ImageShow));
            normal.IsChecked = true;
            Assert.Equal(childCount + 1, VisualTreeHelper.GetChildrenCount(image.ImageShow));
            normal.IsChecked = false;
        });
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
        if (calibrated) snapshot.Save(sample.Path, true);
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
