using ColorVision.Algorithms;
using ColorVision.ImageEditor.Algorithms;

namespace ColorVision.UI.Tests;

public sealed class ContourAnalysisTests
{
    [Fact]
    public async Task ContourRoiKeepsFullImageCoordinatesAndNestedHierarchy()
    {
        const int width = 80, height = 60, stride = 84;
        byte[] pixels = new byte[stride * height];
        Fill(14, 16, 32, 30, 255);
        Fill(22, 23, 16, 15, 0);
        Fill(26, 27, 7, 6, 255);
        Fill(58, 10, 11, 13, 255);
        using AlgorithmImageBuffer image = new(width, height, stride, AlgorithmImageFormat.Gray8, pixels);
        using AlgorithmExecutionScheduler scheduler = new(cpuConcurrency: 1);
        AlgorithmRunner runner = new(StandardAlgorithmCatalog.Create(), [new ContourAnalysisAlgorithmProvider()], scheduler);
        using AlgorithmResult result = await runner.RunAsync(new AlgorithmRunRequest
        {
            Invocation = AlgorithmInvocation.Create(StandardAlgorithmIds.Contours,
                new ContourAnalysisParameters { RetrievalMode = ContourRetrievalMode.Tree, ExcludeImageBorder = true },
                roi: new RectangleAlgorithmRoi(16, 16, 32, 30)),
            Inputs = [new AlgorithmInput { Name = "source", Image = image, Ownership = AlgorithmInputOwnership.Borrowed }],
            RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local,
        });

        Assert.Equal(AlgorithmResultStatus.Succeeded, result.Status);
        var rows = Assert.Single(result.Artifacts.OfType<AlgorithmTableArtifact>()).Rows;
        Assert.Equal(3, rows.Count);
        Assert.Equal(16, rows[0]["Left"].GetInt32());
        Assert.Equal(16, rows[0]["Top"].GetInt32());
        Assert.Equal(30, rows[0]["Width"].GetInt32());
        Assert.Equal(30, rows[0]["Height"].GetInt32());
        Assert.False(rows[0]["TouchesImageBorder"].GetBoolean());
        Assert.True(rows[0]["Accepted"].GetBoolean());
        Assert.Equal(1, rows[0]["Child"].GetInt32());
        Assert.Equal(0, rows[1]["Parent"].GetInt32());
        Assert.Equal(2, rows[1]["Child"].GetInt32());
        Assert.Equal(1, rows[2]["Parent"].GetInt32());

        void Fill(int left, int top, int regionWidth, int regionHeight, byte value)
        {
            for (int y = top; y < top + regionHeight; y++)
                pixels.AsSpan(y * stride + left, regionWidth).Fill(value);
        }
    }
}
