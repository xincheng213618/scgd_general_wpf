using System;
using System.Threading;
using System.Threading.Tasks;

namespace ThreeAxisControl
{
    internal sealed class MotionSession
    {
        private readonly int axisCount;
        private readonly SemaphoreSlim gate = new SemaphoreSlim(1, 1);
        private volatile IMotionController controller;
        private int stopVersion;

        public MotionSession(int axisCount)
        {
            if (axisCount <= 0)
                throw new ArgumentOutOfRangeException(nameof(axisCount));

            this.axisCount = axisCount;
        }

        public bool IsConnected => controller != null;

        public Task ConnectAsync(IMotionController nextController)
        {
            if (nextController == null)
                throw new ArgumentNullException(nameof(nextController));

            return RunAsync(() =>
            {
                try
                {
                    if (controller != null)
                        throw new InvalidOperationException("控制器已连接。");

                    nextController.Connect();
                    controller = nextController;
                }
                catch
                {
                    nextController.Dispose();
                    throw;
                }
            });
        }

        public Task DisconnectAsync()
        {
            Interlocked.Increment(ref stopVersion);
            return RunAsync(() =>
            {
                if (controller == null)
                    return;

                try
                {
                    controller.StopAll();
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException($"连接已断开，但控制器未确认停止。{ex.Message}", ex);
                }
                finally
                {
                    var current = controller;
                    controller = null;
                    current.Dispose();
                }
            });
        }

        public async Task<AxisState[]> ReadAxesAsync()
        {
            if (!gate.Wait(0))
                return null;

            try
            {
                if (controller == null)
                    return null;

                int readVersion = Volatile.Read(ref stopVersion);
                return await Task.Run(() =>
                {
                    var states = new AxisState[axisCount];
                    for (int axis = 0; axis < states.Length; axis++)
                    {
                        if (readVersion != Volatile.Read(ref stopVersion))
                            return null;
                        states[axis] = controller.ReadAxis(axis);
                    }
                    return states;
                }).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }

        public Task MoveRelativeAsync(int axis, int pulses, int? speed)
        {
            if (axis < 0 || axis >= axisCount)
                throw new ArgumentOutOfRangeException(nameof(axis));
            if (pulses == 0 || pulses == int.MinValue)
                throw new ArgumentOutOfRangeException(nameof(pulses));
            if (speed <= 0)
                throw new ArgumentOutOfRangeException(nameof(speed));

            int requestedVersion = Volatile.Read(ref stopVersion);
            return RunAsync(() =>
            {
                ThrowIfStopped(requestedVersion);
                if (controller == null)
                    throw new InvalidOperationException("请先连接控制器。");

                var state = controller.ReadAxis(axis);
                if (state.Alarm == true)
                    throw new InvalidOperationException("轴处于报警状态。");
                if (state.Moving == true)
                    throw new InvalidOperationException("轴正在移动，请等待或先停止。");
                if ((pulses > 0 && state.PositiveLimit == true) ||
                    (pulses < 0 && state.NegativeLimit == true))
                    throw new InvalidOperationException("该方向限位已触发。");

                ThrowIfStopped(requestedVersion);
                controller.MoveRelative(axis, pulses, speed);
            });
        }

        public Task StopAsync()
        {
            Interlocked.Increment(ref stopVersion);
            return RunAsync(() => controller?.StopAll());
        }

        private void ThrowIfStopped(int requestedVersion)
        {
            if (requestedVersion != Volatile.Read(ref stopVersion))
                throw new OperationCanceledException("移动指令已取消。");
        }

        private async Task RunAsync(Action action)
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                await Task.Run(action).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }
    }
}
