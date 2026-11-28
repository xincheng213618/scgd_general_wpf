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
        var control = new ModbusControl((_, timeout) =>
        {
            if (timeout == 1000)
                return Task.FromResult<ushort[]>([0]);

            return Task.FromResult<ushort[]>(++polls == 1 ? [] : [1]);
        }, publish => publish(), clock.WaitForNextPoll, (_, _) => Task.CompletedTask, () => new("configured-host", 502, 4));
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
        var control = new ModbusControl((_, timeout) =>
        {
            if (timeout == 1000)
                return Task.FromResult<ushort[]>(++connects == 1 ? [1] : [0]);

            return ++polls == 1 ? oldRead.Task : Task.FromResult<ushort[]>([1]);
        }, pendingUi.Enqueue, clock.WaitForNextPoll, (_, _) => Task.CompletedTask, () => new("configured-host", 502, 4));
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

    [Fact]
    public async Task PollingUsesLastConnectedTargetAndInFlightWriteKeepsItsOriginalAddress()
    {
        var first = new ModbusTarget("plc-a", 502, 11);
        var second = new ModbusTarget("plc-b", 503, 22);
        var unavailable = new ModbusTarget("plc-unavailable", 504, 33);
        ModbusTarget configured = first;
        using var clock = new PollClock();
        using var stop = new CancellationTokenSource();
        var releaseFirstWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestedPolls = new List<ModbusTarget>();
        var writes = new List<(ModbusTarget Target, ushort Value)>();
        var control = new ModbusControl((target, timeout) =>
        {
            if (timeout != 1000)
                requestedPolls.Add(target);
            return Task.FromResult<ushort[]>(target == unavailable ? [] : [0]);
        }, publish => publish(), clock.WaitForNextPoll, async (target, value) =>
        {
            await releaseFirstWrite.Task;
            writes.Add((target, value));
        }, () => configured);
        Assert.True(await control.Connect());

        configured = second;
        Task worker = control.RunPollingAsync(stop.Token);
        try
        {
            await clock.ObservePoll();
            Assert.Equal(first, Assert.Single(requestedPolls));

            Task<bool> firstWrite = control.SetRegisterValue(0);
            Assert.False(firstWrite.IsCompleted);
            Assert.True(await control.Connect());
            releaseFirstWrite.SetResult();
            Assert.True(await firstWrite.WaitAsync(TestTimeout));
            Assert.Equal((first, (ushort)0), Assert.Single(writes));

            clock.Advance();
            await clock.ObservePoll();
            Assert.Equal([first, second], requestedPolls);

            configured = unavailable;
            Assert.False(await control.Connect());
            Assert.True(await control.SetRegisterValue(0));
            Assert.Equal((second, (ushort)0), writes[1]);
        }
        finally
        {
            releaseFirstWrite.TrySetResult();
            stop.Cancel();
            await worker.WaitAsync(TestTimeout);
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
