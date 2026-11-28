using ColorVision.Engine.FlowProcessing.Diagnostics;
using FlowEngineLib;
using FlowEngineLib.Base;
using FlowEngineLib.Runtime;
using System.Collections.Concurrent;
using System.IO;

namespace ProjectARVRPro.Tests;

public class FlowNodeExecutionRecorderTests
{
    [Fact]
    public async Task CompletesOwnedRecordingWithoutCurrentResultAndAllowsNextRun()
    {
        var records = new ConcurrentBag<FlowNodeRecord>();
        int nextRecordId = 0;
        using var recorder = new FlowNodeExecutionRecorder(
            (record, _) =>
            {
                record.Id = Interlocked.Increment(ref nextRecordId);
                records.Add(record);
                return Task.FromResult(record.Id);
            },
            (_, _) => Task.CompletedTask,
            _ => true,
            _ => { });
        var node = new CVDeviceNode("Camera", "CameraType", "CameraNode", "Device");
        recorder.AttachNodes([node]);
        recorder.StartRun(100, "previous-run");
        node.nodeRunEvent.Invoke(node, new FlowEngineNodeRunEventArgs { SerialNumber = "previous-run" });

        // An exception can clear the host's current result and its serial number.
        // Cleanup must still finish the recording owned by that host.
        Assert.True(await recorder.CompleteRunAsync());
        Assert.False(recorder.IsRecording());
        Assert.NotNull(Assert.Single(records).EndTime);

        recorder.StartRun(101, "next-run");
        node.nodeRunEvent.Invoke(node, new FlowEngineNodeRunEventArgs { SerialNumber = "previous-run" });
        node.nodeEndEvent.Invoke(node, new FlowEngineNodeEndEventArgs { SerialNumber = "previous-run" });
        Assert.True(recorder.IsRecording("next-run"));
        node.nodeRunEvent.Invoke(node, new FlowEngineNodeRunEventArgs { SerialNumber = "next-run" });
        Assert.True(await recorder.CompleteRunAsync("next-run"));

        Assert.Equal(2, records.Count);
        FlowNodeRecord nextRecord = Assert.Single(records, record => record.BatchId == 101);
        Assert.Equal("next-run", nextRecord.SerialNumber);
        Assert.NotNull(nextRecord.EndTime);
    }

    [Fact]
    public async Task CompletionForDifferentRunDoesNotStopActiveRecording()
    {
        using var recorder = new FlowNodeExecutionRecorder((_, _) => Task.FromResult(1), (_, _) => Task.CompletedTask, _ => true, _ => { });
        recorder.StartRun(100, "active-run");

        Assert.False(await recorder.CompleteRunAsync("previous-run"));
        Assert.True(recorder.IsRecording("active-run"));
        Assert.Throws<InvalidOperationException>(() => recorder.StartRun(101, "next-run"));
        Assert.True(await recorder.CompleteRunAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedDiagnosticsFlushDoesNotBlockNextExecution(bool throwOnFlush)
    {
        using var recorder = new FlowNodeExecutionRecorder(
            (_, _) => Task.FromResult(1), (_, _) => Task.CompletedTask,
            _ => throwOnFlush ? throw new IOException("Synthetic diagnostics storage failure") : false,
            _ => { });
        recorder.StartRun(100, "previous-run");

        if (throwOnFlush)
            await Assert.ThrowsAsync<IOException>(() => recorder.CompleteRunAsync());
        else
            Assert.False(await recorder.CompleteRunAsync());

        Assert.False(recorder.IsRecording());
        recorder.StartRun(101, "next-run");
        Assert.True(recorder.IsRecording("next-run"));
    }

    [Fact]
    public async Task CompletionDeadlineLeavesQueuedWritesWithTheirOriginalRun()
    {
        var insertStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseInsert = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var updatedRecord = new TaskCompletionSource<FlowNodeRecord>(TaskCreationOptions.RunContinuationsAsynchronously);
        int flushCalls = 0;
        using var recorder = new FlowNodeExecutionRecorder(async (record, _) =>
        {
            insertStarted.SetResult();
            await releaseInsert.Task;
            record.Id = 1;
            return record.Id;
        }, (record, _) =>
        {
            updatedRecord.SetResult(record);
            return Task.CompletedTask;
        }, _ =>
        {
            Interlocked.Increment(ref flushCalls);
            return true;
        }, _ => { });
        var node = new CVDeviceNode("Camera", "CameraType", "CameraNode", "Device");
        recorder.AttachNodes([node]);
        recorder.StartRun(100, "blocked-run");
        try
        {
            node.nodeRunEvent.Invoke(node, new FlowEngineNodeRunEventArgs { SerialNumber = "blocked-run" });
            await insertStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Task<bool> completion = recorder.CompleteRunAsync("blocked-run", TimeSpan.FromMilliseconds(50));

            Assert.False(await completion.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(recorder.IsRecording());
            Assert.Equal(0, Volatile.Read(ref flushCalls));
            recorder.StartRun(101, "next-run");
        }
        finally
        {
            releaseInsert.TrySetResult();
        }

        FlowNodeRecord record = await updatedRecord.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(100, record.BatchId);
        Assert.Equal("blocked-run", record.SerialNumber);
        Assert.True(recorder.IsRecording("next-run"));
        Assert.True(await recorder.CompleteRunAsync("next-run"));
    }

    [Fact]
    public async Task PartsOfDifferentRunKeysDoNotShareAWriteQueue()
    {
        const string previousSerial = "previous|run";
        const string messageId = "msg";
        var previousNode = new CVDeviceNode("Camera", "Type", "CameraNode", "Device");
        var nextNode = new CVDeviceNode("Algorithm", "Type", "AlgorithmNode", "Device");
        string nextSerial = $"{previousSerial}|{previousNode.NodeID}";
        var previousInsertStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePreviousInsert = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextInsert = new TaskCompletionSource<FlowNodeRecord>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var recorder = new FlowNodeExecutionRecorder(async (record, _) =>
        {
            if (record.BatchId == 100)
            {
                previousInsertStarted.SetResult();
                await releasePreviousInsert.Task;
            }
            else
            {
                nextInsert.SetResult(record);
            }
            record.Id = record.BatchId;
            return record.Id;
        }, (_, _) => Task.CompletedTask, _ => true, _ => { });
        recorder.AttachNodes([previousNode, nextNode]);

        recorder.StartRun(100, previousSerial);
        try
        {
            previousNode.nodeRunEvent.Invoke(previousNode, new FlowEngineNodeRunEventArgs
            {
                SerialNumber = previousSerial,
                SendMsgId = $"{nextNode.NodeID}|{messageId}",
            });
            await previousInsertStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(await recorder.CompleteRunAsync(previousSerial, TimeSpan.Zero));

            recorder.StartRun(101, nextSerial);
            nextNode.nodeRunEvent.Invoke(nextNode,
                new FlowEngineNodeRunEventArgs { SerialNumber = nextSerial, SendMsgId = messageId });
            FlowNodeRecord record = await nextInsert.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(101, record.BatchId);
            Assert.Equal(nextSerial, record.SerialNumber);
            Assert.Equal(nextNode.NodeID, record.NodeId);
        }
        finally
        {
            releasePreviousInsert.TrySetResult();
        }

        Assert.True(await recorder.CompleteRunAsync(nextSerial));
    }

    [Fact]
    public async Task CompletionDeadlineAlsoBoundsTheFinalFlush()
    {
        var flushStarted = new TaskCompletionSource<TimeSpan?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFlush = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var recorder = new FlowNodeExecutionRecorder(
            (_, _) => Task.FromResult(1), (_, _) => Task.CompletedTask, remaining =>
            {
                flushStarted.SetResult(remaining);
                return releaseFlush.Task.GetAwaiter().GetResult();
            }, _ => { });
        recorder.StartRun(100, "blocked-flush");
        try
        {
            TimeSpan timeout = TimeSpan.FromSeconds(1);
            Task<bool> completion = recorder.CompleteRunAsync("blocked-flush", timeout);
            TimeSpan? remaining = await flushStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(remaining);
            Assert.InRange(remaining.Value, TimeSpan.Zero, timeout);
            Assert.False(await completion.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(recorder.IsRecording());
        }
        finally
        {
            releaseFlush.TrySetResult(true);
        }
    }

    [Theory]
    [InlineData(null, 0, true, FlowMessageState.Success)]
    [InlineData(FlowFailureKind.Technical, -1, true, FlowMessageState.Fail)]
    [InlineData(FlowFailureKind.Timeout, -2, true, FlowMessageState.Timeout)]
    [InlineData(FlowFailureKind.Canceled, -4, true, FlowMessageState.Canceled)]
    [InlineData(FlowFailureKind.Canceled, -4, false, FlowMessageState.Canceled)]
    public async Task RecordsNodeTimingAndMessageAgainstActiveBatch(
        FlowFailureKind? failureKind, int statusCode, bool hasResponseId, FlowMessageState expectedState)
    {
        var insertedRecords = new ConcurrentBag<FlowNodeRecord>();
        var updatedRecords = new ConcurrentBag<FlowNodeRecord>();
        var insertedMessages = new ConcurrentBag<FlowNodeMessage>();
        var updatedMessages = new ConcurrentBag<FlowNodeMessage>();
        var allowInsert = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int nextRecordId = 0;
        int nextMessageId = 0;
        using var recorder = new FlowNodeExecutionRecorder(
            async (record, message) =>
            {
                await allowInsert.Task;
                record.Id = Interlocked.Increment(ref nextRecordId);
                insertedRecords.Add(record);
                if (message != null)
                {
                    message.NodeRecordId = record.Id;
                    message.Id = Interlocked.Increment(ref nextMessageId);
                    insertedMessages.Add(message);
                }
                return record.Id;
            },
            (record, message) =>
            {
                updatedRecords.Add(record);
                if (message != null)
                    updatedMessages.Add(message);
                return Task.CompletedTask;
            },
            _ => true,
            _ => { });
        var node = new CVDeviceNode("Algorithm", "AlgorithmType", "AlgorithmNode", "Device");

        recorder.AttachNodes([node]);
        recorder.StartRun(24586, "run-001");
        node.nodeRunEvent.Invoke(node, new FlowEngineNodeRunEventArgs
        {
            SerialNumber = "run-001",
            SendMsgId = "msg-001",
            SendEventName = "Measure",
            SendTopic = "flow/request",
            SendPayload = """{"value":1}""",
        });
        node.nodeEndEvent.Invoke(node, new FlowEngineNodeEndEventArgs
        {
            SerialNumber = "run-001",
            RecvMsgId = hasResponseId ? "msg-001" : null,
            RecvTopic = "flow/response",
            RecvPayload = """{"response":true}""",
            RecvStatusCode = statusCode,
            RecvStatusMessage = "Fixture terminal status",
            FailureKind = failureKind,
        });

        Task<bool> completion = recorder.CompleteRunAsync("run-001");
        bool finishedBeforeInsert = completion.IsCompleted;
        allowInsert.SetResult();
        bool flushed = await completion;

        Assert.False(finishedBeforeInsert);
        Assert.True(flushed);
        FlowNodeRecord record = Assert.Single(insertedRecords);
        Assert.Equal(24586, record.BatchId);
        Assert.Equal("run-001", record.SerialNumber);
        Assert.Equal(node.NodeID, record.NodeId);
        Assert.NotNull(record.EndTime);
        Assert.True(record.ElapsedMs >= 0);
        Assert.Single(updatedRecords);

        FlowNodeMessage message = Assert.Single(insertedMessages);
        Assert.Equal(record.Id, message.NodeRecordId);
        Assert.Equal(expectedState, message.State);
        Assert.Equal(statusCode, message.StatusCode);
        Assert.Equal("Fixture terminal status", message.StatusMessage);
        Assert.Equal(hasResponseId ? "flow/response" : null, message.RecvTopic);
        Assert.Equal(hasResponseId ? """{"response":true}""" : null, message.RecvPayload);
        Assert.Single(updatedMessages);
        Assert.False(recorder.IsRecording());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyCompletesRowsThatWereInserted(bool timingInserted)
    {
        var updates = new List<(FlowNodeRecord Record, FlowNodeMessage? Message)>();
        using var recorder = new FlowNodeExecutionRecorder(
            (record, _) =>
            {
                record.Id = timingInserted ? 12 : 0;
                return Task.FromResult(timingInserted ? record.Id : -1);
            },
            (record, message) =>
            {
                updates.Add((record, message));
                return Task.CompletedTask;
            },
            _ => true,
            _ => { });
        var node = new CVDeviceNode("Camera", "CameraType", "CameraNode", "Device");
        recorder.AttachNodes([node]);
        recorder.StartRun(1, "run-failed-write");
        node.nodeRunEvent.Invoke(node, new FlowEngineNodeRunEventArgs { SerialNumber = "run-failed-write", SendMsgId = "msg" });

        Assert.True(await recorder.CompleteRunAsync());
        if (timingInserted)
        {
            var (record, message) = Assert.Single(updates);
            Assert.NotNull(record.EndTime);
            Assert.Null(message);
        }
        else
            Assert.Empty(updates);
    }

    [Fact]
    public async Task RepeatedCompletionDoesNotOverwriteAnotherMessageId()
    {
        const string serialNumber = "overlapping-node-run";
        var updatedMessages = new ConcurrentBag<FlowNodeMessage>();
        int nextId = 0;
        using var recorder = new FlowNodeExecutionRecorder(
            (record, message) =>
            {
                record.Id = Interlocked.Increment(ref nextId);
                if (message != null)
                    message.Id = record.Id;
                return Task.FromResult(record.Id);
            },
            (_, message) =>
            {
                if (message != null)
                    updatedMessages.Add(message);
                return Task.CompletedTask;
            },
            _ => true,
            _ => { });
        var node = new CVDeviceNode("Algorithm", "AlgorithmType", "AlgorithmNode", "Device");
        recorder.AttachNodes([node]);
        recorder.StartRun(100, serialNumber);

        Start("first");
        Start("second");
        End("second", 0, "Second completed");
        End("second", -1, "Repeated second completion");
        End("first", -2, "First completed");

        Assert.True(await recorder.CompleteRunAsync(serialNumber));
        Assert.Equal(2, updatedMessages.Count);
        FlowNodeMessage first = Assert.Single(updatedMessages, message => message.MsgId == "first");
        Assert.Equal(-2, first.StatusCode);
        Assert.Equal("First completed", first.StatusMessage);
        FlowNodeMessage second = Assert.Single(updatedMessages, message => message.MsgId == "second");
        Assert.Equal(0, second.StatusCode);
        Assert.Equal("Second completed", second.StatusMessage);

        void Start(string messageId) => node.nodeRunEvent.Invoke(node,
            new FlowEngineNodeRunEventArgs { SerialNumber = serialNumber, SendMsgId = messageId });

        void End(string messageId, int statusCode, string statusMessage) => node.nodeEndEvent.Invoke(node,
            new FlowEngineNodeEndEventArgs
            {
                SerialNumber = serialNumber,
                RecvMsgId = messageId,
                RecvStatusCode = statusCode,
                RecvStatusMessage = statusMessage,
            });
    }

    [Fact]
    public async Task FinalizesUnmatchedNodeAndDetachesReplacedNodes()
    {
        var updatedRecords = new ConcurrentBag<FlowNodeRecord>();
        var updatedMessages = new ConcurrentBag<FlowNodeMessage>();
        int insertedRecordCount = 0;
        using var recorder = new FlowNodeExecutionRecorder(
            (record, message) =>
            {
                record.Id = Interlocked.Increment(ref insertedRecordCount);
                if (message != null)
                    message.Id = 1;
                return Task.FromResult(record.Id);
            },
            (record, message) =>
            {
                updatedRecords.Add(record);
                if (message != null)
                    updatedMessages.Add(message);
                return Task.CompletedTask;
            },
            _ => true,
            _ => { });
        var oldNode = new CVDeviceNode("Old", "Type", "Old", "Device");
        var activeNode = new CVDeviceNode("Active", "Type", "Active", "Device");

        recorder.AttachNodes([oldNode]);
        recorder.AttachNodes([activeNode]);
        recorder.StartRun(99, "run-002");
        oldNode.nodeRunEvent?.Invoke(oldNode, new FlowEngineNodeRunEventArgs
        {
            SerialNumber = "run-002",
            SendMsgId = "old",
        });
        activeNode.nodeRunEvent.Invoke(activeNode, new FlowEngineNodeRunEventArgs
        {
            SerialNumber = "run-002",
            SendMsgId = "active",
            SendEventName = "Measure",
        });

        await recorder.CompleteRunAsync("run-002");

        Assert.Equal(1, insertedRecordCount);
        FlowNodeRecord record = Assert.Single(updatedRecords);
        Assert.Equal(activeNode.NodeID, record.NodeId);
        Assert.NotNull(record.EndTime);
        FlowNodeMessage message = Assert.Single(updatedMessages);
        Assert.Equal(FlowMessageState.Timeout, message.State);
        Assert.NotNull(message.RecvTime);
    }
}
