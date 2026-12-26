#pragma warning disable CA1707
using ColorVision.NativeLogging;

namespace ColorVision.UI.Tests;

public sealed class NativeLogPendingBufferTests
{
    [Fact]
    public void Enqueue_RespectsCapacityAndKeepsNewestEntries()
    {
        NativeLogPendingBuffer buffer = new(capacity: 3);

        Assert.True(buffer.Enqueue(CreateEntry(1)));
        Assert.True(buffer.Enqueue(CreateEntry(2)));
        Assert.True(buffer.Enqueue(CreateEntry(3)));
        Assert.False(buffer.Enqueue(CreateEntry(4)));

        NativeLogDrainBatch batch = buffer.Drain(maxEntries: 10);

        Assert.Equal(3, buffer.Capacity);
        Assert.Equal(1, batch.DroppedCount);
        Assert.Equal(0, batch.RemainingCount);
        Assert.Equal(["entry-2", "entry-3", "entry-4"], batch.Entries.Select(entry => entry.Message));
    }

    private static NativeLogDisplayEntry CreateEntry(int id)
    {
        return new NativeLogDisplayEntry(
            DateTimeOffset.UnixEpoch.AddSeconds(id),
            id,
            "opencv_helper",
            NativeLogSeverity.Info,
            $"entry-{id}");
    }
}
