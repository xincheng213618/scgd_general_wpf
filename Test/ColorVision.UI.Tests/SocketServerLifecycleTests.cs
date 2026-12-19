using ColorVision.SocketProtocol;
using System.Collections.Concurrent;
using System.Net.Sockets;

namespace ColorVision.UI.Tests;

public sealed class SocketServerLifecycleTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task NormalStartIgnoresDuplicateAndStopsCleanly()
    {
        var work = new ManualWorkQueue();
        var listener = new BlockingListener();
        var factory = new SequencedListenerFactory(listener);
        var transitions = new ConcurrentQueue<SocketServerTransition>();
        var lifecycle = CreateLifecycle(work, factory, transitions);
        SocketServerSettings settings = CreateSettings();

        Assert.True(lifecycle.Start(settings));
        Assert.False(lifecycle.Start(settings with { ServerPort = 7777 }));
        Assert.Equal(SocketServerState.Starting, lifecycle.State);
        Assert.Equal(1, work.Count);

        Task serverWorker = Task.Run(work.Dequeue());
        Assert.True(listener.Started.Wait(TestTimeout));
        Assert.True(listener.AcceptEntered.Wait(TestTimeout));
        Assert.Equal(SocketServerState.Running, lifecycle.State);
        Assert.Equal(1, factory.CreateCalls);

        Assert.True(lifecycle.Stop(isServerEnabled: true));
        Assert.Equal(SocketServerState.Stopping, lifecycle.State);
        work.RunNext();
        await serverWorker.WaitAsync(TestTimeout);

        Assert.Equal(SocketServerState.Stopped, lifecycle.State);
        Assert.Equal(1, listener.StartCalls);
        Assert.Equal(1, listener.StopCalls);
        Assert.Equal(
            [SocketServerState.Starting, SocketServerState.Running, SocketServerState.Stopping, SocketServerState.Stopped],
            transitions.Select(item => item.State));
    }

    [Fact]
    public void BindFailureTransitionsToErrorWithAttemptedSettings()
    {
        var work = new ManualWorkQueue();
        var bindException = new SocketException((int)SocketError.AddressAlreadyInUse);
        var listener = new FailingStartListener(bindException);
        var factory = new SequencedListenerFactory(listener);
        var transitions = new ConcurrentQueue<SocketServerTransition>();
        var lifecycle = CreateLifecycle(work, factory, transitions);
        SocketServerSettings settings = CreateSettings(6201);

        lifecycle.Start(settings);
        work.RunNext();

        Assert.Equal(SocketServerState.Error, lifecycle.State);
        SocketServerTransition failure = Assert.Single(transitions, item => item.State == SocketServerState.Error);
        Assert.Same(bindException, failure.Exception);
        Assert.Equal(SocketServerFailureStage.Start, failure.FailureStage);
        Assert.Equal(settings, failure.Settings);
        Assert.Equal(1, listener.StopCalls);
    }

    [Fact]
    public async Task ShutdownClosesCurrentAndRetiringGenerationClients()
    {
        var work = new ManualWorkQueue();
        var tracker = new SocketWorkerTracker();
        using var oldClient = new TcpClient();
        using var currentClient = new TcpClient();
        var oldListener = new BlockingListener(oldClient);
        var currentListener = new BlockingListener(currentClient);
        var factory = new SequencedListenerFactory(oldListener, currentListener);
        using var accepted = new CountdownEvent(2);
        var connections = new ConcurrentQueue<SocketServerClient>();
        var closed = new ConcurrentQueue<SocketServerClient>();
        var lifecycle = new SocketServerLifecycle(
            SocketServerState.Stopped,
            factory,
            work.Enqueue,
            tracker,
            _ => { },
            connection =>
            {
                connections.Enqueue(connection);
                accepted.Signal();
            },
            connection =>
            {
                closed.Enqueue(connection);
                connection.Client.Dispose();
            });

        lifecycle.Start(CreateSettings(6400));
        Task oldWorker = Task.Run(work.Dequeue());
        Assert.True(SpinWait.SpinUntil(() => accepted.CurrentCount == 1, TestTimeout));
        lifecycle.Stop(isServerEnabled: true);
        lifecycle.Start(CreateSettings(6401));

        Action oldStopCleanup = work.Dequeue();
        Task currentWorker = Task.Run(work.Dequeue());
        Assert.True(accepted.Wait(TestTimeout));

        lifecycle.BeginShutdown();
        Assert.True(SpinWait.SpinUntil(() => closed.Count == 2, TestTimeout));
        Assert.False(tracker.Wait(TimeSpan.Zero));
        oldStopCleanup();

        Assert.True(tracker.Wait(TestTimeout));
        await oldWorker.WaitAsync(TestTimeout);
        await currentWorker.WaitAsync(TestTimeout);
        Assert.Equal(2, closed.Count);
        Assert.All(connections, connection => Assert.Empty(connection.Session.TakeClients()));
        Assert.False(lifecycle.Start(CreateSettings(6402)));
    }

    private static SocketServerLifecycle CreateLifecycle(
        ManualWorkQueue work,
        ISocketServerListenerFactory factory,
        ConcurrentQueue<SocketServerTransition> transitions) => new(
            SocketServerState.Stopped,
            factory,
            work.Enqueue,
            new SocketWorkerTracker(),
            transitions.Enqueue,
            _ => { },
            connection => connection.Client.Dispose());

    private static SocketServerSettings CreateSettings(int port = 6000) => new(
        "127.0.0.1",
        port,
        4096,
        SocketPhraseType.Json,
        true);

    private sealed class ManualWorkQueue
    {
        private readonly Queue<Action> _actions = new();

        public int Count
        {
            get
            {
                lock (_actions)
                    return _actions.Count;
            }
        }

        public void Enqueue(Action action)
        {
            lock (_actions)
                _actions.Enqueue(action);
        }

        public Action Dequeue()
        {
            lock (_actions)
                return _actions.Dequeue();
        }

        public void RunNext() => Dequeue()();
    }

    private sealed class SequencedListenerFactory(params ISocketServerListener[] listeners) : ISocketServerListenerFactory
    {
        private readonly Queue<ISocketServerListener> _listeners = new(listeners);
        private int _createCalls;

        public int CreateCalls => Volatile.Read(ref _createCalls);
        public ConcurrentQueue<SocketServerSettings> Settings { get; } = new();

        public ISocketServerListener Create(SocketServerSettings settings)
        {
            Interlocked.Increment(ref _createCalls);
            Settings.Enqueue(settings);
            lock (_listeners)
                return _listeners.Dequeue();
        }
    }

    private sealed class BlockingListener : ISocketServerListener
    {
        private readonly ConcurrentQueue<TcpClient> _clients = new();
        private readonly ManualResetEventSlim _stopped = new();
        private readonly Exception? _stopException;
        private int _startCalls;
        private int _stopCalls;

        public BlockingListener(TcpClient? client = null, Exception? stopException = null)
        {
            if (client != null)
                _clients.Enqueue(client);
            _stopException = stopException;
        }

        public ManualResetEventSlim Started { get; } = new();
        public ManualResetEventSlim AcceptEntered { get; } = new();
        public int StartCalls => Volatile.Read(ref _startCalls);
        public int StopCalls => Volatile.Read(ref _stopCalls);

        public void Start()
        {
            Interlocked.Increment(ref _startCalls);
            Started.Set();
        }

        public TcpClient AcceptTcpClient()
        {
            AcceptEntered.Set();
            if (_clients.TryDequeue(out TcpClient? client))
                return client;

            if (!_stopped.Wait(TestTimeout))
                throw new TimeoutException("The fake listener was not stopped.");

            throw new ObjectDisposedException(nameof(BlockingListener));
        }

        public void Stop()
        {
            Interlocked.Increment(ref _stopCalls);
            _stopped.Set();
            if (_stopException != null)
                throw _stopException;
        }
    }

    private sealed class FailingStartListener(Exception exception) : ISocketServerListener
    {
        private int _stopCalls;

        public int StopCalls => Volatile.Read(ref _stopCalls);
        public void Start() => throw exception;
        public TcpClient AcceptTcpClient() => throw new NotSupportedException();
        public void Stop() => Interlocked.Increment(ref _stopCalls);
    }
}
