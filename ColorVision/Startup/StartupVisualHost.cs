using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace ColorVision.Startup;

/// <summary>Composes a second STA's visual tree into the existing startup HWND.</summary>
internal sealed class StartupVisualHost : FrameworkElement
{
    private readonly HostVisual _host = new();

    internal StartupVisualHost()
    {
        IsHitTestVisible = false;
        AddVisualChild(_host);
    }

    protected override int VisualChildrenCount => 1;
    protected override Visual GetVisualChild(int index) => index == 0 ? _host : throw new ArgumentOutOfRangeException(nameof(index));

    internal Task<StartupSurface> StartAsync(bool dark, string headline, string version, CancellationToken cancellationToken)
    {
        var ready = new TaskCompletionSource<StartupSurface>(TaskCreationOptions.RunContinuationsAsynchronously);
        HostVisual host = _host;
        var thread = new Thread(Render)
        {
            Name = "ColorVision Startup Presentation",
            IsBackground = true,
            CurrentCulture = CultureInfo.CurrentCulture,
            CurrentUICulture = CultureInfo.CurrentUICulture
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return ready.Task;

        void Render()
        {
            Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var surface = new StartupSurface(dark, headline, version);
                using var source = new SurfaceSource(host);
                source.RootVisual = surface;
                surface.Measure(new Size(surface.Width, surface.Height));
                surface.Arrange(new Rect(surface.DesiredSize));
                surface.UpdateLayout();

                // HostVisual connects via this dispatcher. Never wait synchronously for the UI thread.
                using var registration = cancellationToken.Register(() =>
                    dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
                    {
                        source.Dispose();
                        dispatcher.BeginInvokeShutdown(DispatcherPriority.ApplicationIdle);
                    }));
                dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () => ready.TrySetResult(surface));
                Dispatcher.Run();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                ready.TrySetCanceled(cancellationToken);
            }
            catch (Exception ex)
            {
                if (!ready.TrySetException(ex))
                    log4net.LogManager.GetLogger(typeof(StartupVisualHost)).Error("Startup presentation stopped.", ex);
            }
            finally
            {
                ready.TrySetCanceled(cancellationToken);
                if (!dispatcher.HasShutdownStarted) dispatcher.InvokeShutdown();
            }
        }
    }

    // VisualTarget alone does not provide the PresentationSource needed by WPF's
    // Loaded, IsVisible and Unloaded notifications and the scene's animation clocks.
    private sealed class SurfaceSource : PresentationSource, IDisposable
    {
        private readonly VisualTarget _target;

        internal SurfaceSource(HostVisual host)
        {
            _target = new VisualTarget(host);
            AddSource();
        }

        public override Visual RootVisual
        {
            get => _target.RootVisual;
            set
            {
                Visual old = _target.RootVisual;
                _target.RootVisual = value;
                RootChanged(old, value);
            }
        }

        private bool _disposed;
        public override bool IsDisposed => _disposed;
        protected override CompositionTarget GetCompositionTargetCore() => _target;

        public void Dispose()
        {
            if (_disposed) return;
            RootVisual = null;
            RemoveSource();
            _target.Dispose();
            _disposed = true;
        }
    }
}
