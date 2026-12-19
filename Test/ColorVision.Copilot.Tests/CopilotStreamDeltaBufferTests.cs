using System.IO;
using System.Windows.Threading;

namespace ColorVision.Copilot.Tests;

public sealed class CopilotStreamDeltaBufferTests
{
    [Fact]
    public void PostedApplyFailureIsObservedByFlushAndCompleteWithItsOriginalCause()
    {
        StaTest.Run(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            try
            {
                var cause = new IOException("Expected posted Chat application failure.");
                var buffer = new CopilotStreamDeltaBuffer(new DispatcherSynchronizationContext(dispatcher),
                    _ => throw cause, isOnTargetThread: dispatcher.CheckAccess);

                buffer.Enqueue(new CopilotStreamDelta(string.Empty, "Accepted tail."));
                DrainPostedCallbacks(dispatcher);

                var flushError = Assert.Throws<InvalidOperationException>(() => { _ = buffer.FlushAsync(); });
                Assert.Same(cause, flushError.InnerException);
                var completionError = Assert.Throws<InvalidOperationException>(() => { _ = buffer.CompleteAsync(); });
                Assert.Same(cause, completionError.InnerException);
            }
            finally
            {
                dispatcher.InvokeShutdown();
            }
        });
    }

    private static void DrainPostedCallbacks(Dispatcher dispatcher)
    {
        var frame = new DispatcherFrame();
        dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }
}
