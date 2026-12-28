using System;
using System.Windows.Interop;

namespace ColorVision
{

    public partial class MainWindow
    {

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            IntPtr handle = new WindowInteropHelper(this).Handle;
            HwndSource.FromHwnd(handle).AddHook(new HwndSourceHook((IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) => {
                if (msg == SingleInstanceCommandLineTransport.MessageId
                    && SingleInstanceCommandLineTransport.TryReceive(lParam, out string[] parsedArgs, out bool isUpdatePackage))
                {
                    try
                    {
                        if (isUpdatePackage)
                        {
                            handled = true;
                            if (!Update.StartupUpdatePackageHandler.TryQueueInteractivePackage(this, parsedArgs))
                                return IntPtr.Zero;
                        }
                        else
                        {
                            if (parsedArgs is ["-i", string file] &&
                                string.Equals(System.IO.Path.GetExtension(file), ".xbak", StringComparison.OrdinalIgnoreCase))
                                _ = Dispatcher.InvokeAsync(() => ForwardedCommandLineHandler.Handle(parsedArgs));
                            else
                                ForwardedCommandLineHandler.Handle(parsedArgs);
                        }
                        if (WindowState == System.Windows.WindowState.Minimized)
                            WindowState = System.Windows.WindowState.Normal;
                        Activate();
                        handled = true;
                        return new IntPtr(1);
                    }
                    catch (Exception ex) 
                    { 
                        log.Error(ex);
                    }
                }
                return IntPtr.Zero;
            }));
        }

    }
}
