using System.Text;

namespace ProjectARVRPro.SemiAuto.Tests;

public sealed class JsonStreamMessageReaderTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(8192)]
    public async Task ReadsFragmentedAndCoalescedUtf8Objects(int chunkSize)
    {
        const string first = """{"Data":{"Text":"测试😀 {\"inside\"} \\","Items":[{"Value":1}]}}""";
        const string second = """{"EventName":"ProjectARVRResult"}""";
        using var stream = new ChunkedMemoryStream("\r\n" + first + "\u2002 " + second + "\r\n ", chunkSize);
        var reader = new JsonStreamMessageReader(stream);

        Assert.Equal(first, await reader.ReadMessageAsync());
        Assert.Equal(second, await reader.ReadMessageAsync());
        Assert.Null(await reader.ReadMessageAsync());
    }

    [Fact]
    public async Task ReadsLargeFilePayloadAndRetainsFollowingObject()
    {
        string result = "{\"EventName\":\"ProjectARVRResult\",\"Data\":{\"DemuraTestResults\":{\"Demura\":{\"FileName\":\"W128.csv\",\"Data\":\"" +
            new string('1', 1024 * 1024) + "\"}}}}";
        const string next = """{"EventName":"Status"}""";
        using var stream = new ChunkedMemoryStream(result + next, 8192);
        var reader = new JsonStreamMessageReader(stream);

        Assert.Equal(result, await reader.ReadMessageAsync());
        Assert.Equal(next, await reader.ReadMessageAsync());
        Assert.Null(await reader.ReadMessageAsync());
    }

    [Fact]
    public async Task PreservesCompleteObjectBeforeReportingTruncatedNextObject()
    {
        const string first = """{"EventName":"Status"}""";
        using var stream = new ChunkedMemoryStream(first + """{"Data":{"Text":"unfinished }""", 8192);
        var reader = new JsonStreamMessageReader(stream);

        Assert.Equal(first, await reader.ReadMessageAsync());
        await Assert.ThrowsAsync<EndOfStreamException>(() => reader.ReadMessageAsync());
    }

    private sealed class ChunkedMemoryStream(string text, int chunkSize) : MemoryStream(Encoding.UTF8.GetBytes(text))
    {
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            base.ReadAsync(buffer, offset, Math.Min(count, chunkSize), cancellationToken);
    }
}
