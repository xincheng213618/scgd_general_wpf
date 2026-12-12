using ColorVision.Themes;
using System;
using System.Windows;
using System.Windows.Shell;
using System.Windows.Threading;

namespace ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;

/// <summary>Only the initial position follows the image. Moving the window never changes the image viewport.</summary>
internal sealed class AnalysisWorkbenchWindow : Window
{
    private readonly FrameworkElement _anchor;
    private readonly AnalysisWorkbenchPanel _panel;
    private bool _selecting;
    private bool _closed;

    internal AnalysisWorkbenchWindow(FrameworkElement anchor, AnalysisWorkbenchPanel panel)
    {
        _anchor = anchor;
        _panel = panel;
        Title = DisplayText.Get("算法分析台");
        Owner = GetWindow(anchor);
        ShowInTaskbar = false;
        MinWidth = 350;
        MinHeight = 360;
        Width = 573;
        Height = 630;
        WindowStartupLocation = WindowStartupLocation.Manual;
        if (PresentationSource.FromVisual(anchor)?.CompositionTarget is { } target && anchor.ActualWidth > 0)
        {
            var fromDevice = target.TransformFromDevice;
            var right = anchor.PointToScreen(new Point(anchor.ActualWidth, 0));
            var area = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point((int)right.X - 1, (int)right.Y)).WorkingArea;
            var workArea = new Rect(fromDevice.Transform(new Point(area.Left, area.Top)), fromDevice.Transform(new Point(area.Right, area.Bottom)));
            var bounds = InitialBounds(fromDevice.Transform(right), anchor.ActualHeight, workArea);
            MinWidth = Math.Min(MinWidth, bounds.Width);
            MinHeight = Math.Min(MinHeight, bounds.Height);
            Left = bounds.Left;
            Top = bounds.Top;
            Width = bounds.Width;
            Height = bounds.Height;
        }
        else WindowStartupLocation = WindowStartupLocation.CenterOwner;
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 31, ResizeBorderThickness = new Thickness(5),
            CornerRadius = new CornerRadius(0), GlassFrameThickness = new Thickness(1), UseAeroCaptionButtons = false
        });
        this.ApplyCaption();
        Content = panel;
        anchor.IsVisibleChanged += AnchorVisibilityChanged;
    }

    internal static Rect InitialBounds(Point rightTop, double imageHeight, Rect workArea)
    {
        double width = Math.Min(573, workArea.Width);
        double height = Math.Min(Math.Max(360, imageHeight), workArea.Height);
        double left = Math.Clamp(rightTop.X - width, workArea.Left, workArea.Right - width);
        double top = Math.Clamp(rightTop.Y, workArea.Top, workArea.Bottom - height);
        return new Rect(left, top, width, height);
    }

    private void AnchorVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        // Switching fullscreen temporarily detaches and reattaches the image grid.
        Dispatcher.InvokeAsync(() =>
        {
            if (_closed) return;
            if (!_anchor.IsVisible)
            {
                _panel.CancelSelection();
                Hide();
            }
            else if (!_selecting && !IsVisible)
            {
                Owner = GetWindow(_anchor);
                ShowActivated = false;
                Show();
            }
        }, DispatcherPriority.Loaded);
    }

    internal void SetSelecting(bool selecting)
    {
        if (_closed) return;
        _selecting = selecting;
        if (selecting)
        {
            Hide();
            Owner?.Activate();
        }
        else if (_anchor.IsVisible)
        {
            Show();
            Activate();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _anchor.IsVisibleChanged -= AnchorVisibilityChanged;
        _panel.CancelSelection();
        Content = null;
        base.OnClosed(e);
    }
}
