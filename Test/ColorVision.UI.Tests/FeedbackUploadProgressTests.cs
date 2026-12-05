using ColorVision.UI.Desktop.Feedback;
using System.IO;
using System.Net;
using System.Net.Http;

namespace ColorVision.UI.Tests;

public sealed class FeedbackUploadProgressTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UploadContentStreamsBytesAndReportsIntermediateProgress(bool hasKnownLength)
    {
        using var source = new StreamingOnlyContent(hasKnownLength);
        List<FeedbackUploadProgress> updates = [];
        using var content = new ProgressableStreamContent(source, new InlineProgress(updates.Add));

        await content.CopyToAsync(Stream.Null);

        Assert.Equal(4, source.ChunksWritten);
        long? totalLength = hasKnownLength ? 4 * 4096 : null;
        Assert.Equal(new FeedbackUploadProgress(4096, totalLength, IsComplete: false), updates[0]);
        Assert.Equal(new FeedbackUploadProgress(4 * 4096, totalLength, IsComplete: true), updates[^1]);
        Assert.Single(updates, sample => sample.IsComplete);
    }

    private sealed class StreamingOnlyContent(bool hasKnownLength) : HttpContent
    {
        public int ChunksWritten { get; private set; }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            byte[] chunk = new byte[4096];
            for (int index = 0; index < 4; index++)
            {
                await stream.WriteAsync(chunk);
                ChunksWritten++;
            }
        }

        protected override Task<Stream> CreateContentReadStreamAsync()
            => throw new InvalidOperationException("Upload must not buffer the source content.");

        protected override bool TryComputeLength(out long length)
        {
            length = hasKnownLength ? 4 * 4096 : -1;
            return hasKnownLength;
        }
    }

    private sealed class InlineProgress(Action<FeedbackUploadProgress> report) : IProgress<FeedbackUploadProgress>
    {
        public void Report(FeedbackUploadProgress value) => report(value);
    }
}
