using ProjectKB.Modbus;
using System.Collections.Concurrent;
using System.IO;
using Xunit;

namespace ProjectKB.Tests;

public sealed class ModbusPollingTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task ReadFailurePausesUntilReconnectAndDoesNotRepeatTrigger()
    {
        using var clock = new PollClock();
        using var stop = new CancellationTokenSource();
        int polls = 0;
        var control = new ModbusControl(timeout =>
        {
            if (timeout == 1000)
                return Task.FromResult<ushort[]>([0]);

            return Task.FromResult<ushort[]>(++polls == 1 ? [] : [1]);
        }, publish => publish(), clock.WaitForNextPoll);
        var changes = new List<ushort>();
        control.StatusChanged += (_, _) => changes.Add(control.CurrentValue);
        Assert.True(await control.Connect());

        Task worker = control.RunPollingAsync(stop.Token);
        try
        {
            await clock.ObservePoll();
            Assert.False(control.IsConnect);
            Assert.Equal(1, polls);
            Assert.Empty(changes);
            await control.RunPollingAsync(stop.Token).WaitAsync(TestTimeout);

            clock.Advance();
            await clock.ObservePoll();
            Assert.Equal(1, polls);
            Assert.True(await control.Connect());
            Assert.Equal((ushort)0, control.CurrentValue);

            clock.Advance();
            await clock.ObservePoll();
            Assert.Equal((ushort)1, Assert.Single(changes));
            clock.Advance();
            await clock.ObservePoll();
            Assert.Equal(3, polls);
            Assert.Equal((ushort)1, Assert.Single(changes));
        }
        finally
        {
            stop.Cancel();
            await worker.WaitAsync(TestTimeout);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LateReadFromOldConnectionCannotChangeReconnectedState(bool readFails)
    {
        using var clock = new PollClock();
        using var stop = new CancellationTokenSource();
        var oldRead = new TaskCompletionSource<ushort[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pendingUi = new ConcurrentQueue<Action>();
        int connects = 0;
        int polls = 0;
        var control = new ModbusControl(timeout =>
        {
            if (timeout == 1000)
                return Task.FromResult<ushort[]>(++connects == 1 ? [1] : [0]);

            return ++polls == 1 ? oldRead.Task : Task.FromResult<ushort[]>([1]);
        }, pendingUi.Enqueue, clock.WaitForNextPoll);
        var changes = new List<ushort>();
        control.StatusChanged += (_, _) => changes.Add(control.CurrentValue);
        Assert.True(await control.Connect());

        Task worker = control.RunPollingAsync(stop.Token);
        try
        {
            Assert.Equal(1, polls);
            Assert.True(await control.Connect());
            DispatchNext(); // queued first connection sample is stale
            DispatchNext(); // replacement connection publishes 0
            Assert.Empty(changes);

            if (readFails)
                oldRead.SetException(new IOException("Old connection failed"));
            else
                oldRead.SetResult([1]);

            await clock.ObservePoll();
            Assert.True(control.IsConnect);
            Assert.True(pendingUi.IsEmpty);
            Assert.Empty(changes);

            clock.Advance();
            await clock.ObservePoll();
            DispatchNext();
            Assert.Equal((ushort)1, Assert.Single(changes));
        }
        finally
        {
            stop.Cancel();
            oldRead.TrySetCanceled(stop.Token);
            await worker.WaitAsync(TestTimeout);
        }

        void DispatchNext()
        {
            Assert.True(pendingUi.TryDequeue(out Action? publish));
            publish();
        }
    }

    private sealed class PollClock : IDisposable
    {
        private readonly SemaphoreSlim _observations = new(0);
        private readonly SemaphoreSlim _next = new(0);

        public Task WaitForNextPoll(CancellationToken cancellationToken)
        {
            _observations.Release();
            return _next.WaitAsync(cancellationToken);
        }

        public async Task ObservePoll() => Assert.True(await _observations.WaitAsync(TestTimeout));

        public void Advance() => _next.Release();

        public void Dispose()
        {
            _next.Dispose();
            _observations.Dispose();
        }
    }
}
