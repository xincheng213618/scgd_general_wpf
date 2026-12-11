using System.IO;
using System.Reflection;
using System.Text.Json;

namespace ColorVision.Copilot.Tests;

// A search that always answers would hand the model unrelated pages as documentation evidence.
public sealed class CopilotDocsSearchRankingTests
{
    private static readonly string Index = JsonSerializer.Serialize(new
    {
        entries = new object[]
        {
            new { kind = "page", status = "current", title = "设置与流程的导入导出", text = "按对象选择入口。", aliases = new[] { "如何导出CSV" }, url = "exports.html", relativePath = "exports.md" },
            new { kind = "page", status = "current", title = "相机配置", text = "在设备页设置曝光时间和增益。", aliases = Array.Empty<string>(), url = "camera.html", relativePath = "camera.md" },
            new { kind = "page", status = "planned", title = "相机配置路线图", text = "以后设置曝光时间的计划。", aliases = Array.Empty<string>(), url = "roadmap.html", relativePath = "roadmap.md" },
        },
    });

    [Theory]
    [InlineData("the quick brown fox")]
    [InlineData("量子纠缠隐形传态")]
    public async Task UnrelatedQueryReturnsNothing(string query)
    {
        var result = await SearchCachedIndexAsync(query, CopilotDocsToolSupport.ParseSearchIndex(Index), isStale: false);
        Assert.Empty(result.Hits);
    }

    [Theory]
    [InlineData("如何导出CSV", "exports.md")]
    [InlineData("相机怎么设置曝光时间", "camera.md")]
    public async Task QuestionFindsTheTopicThatAnswersIt(string query, string expected)
    {
        var result = await SearchCachedIndexAsync(query, CopilotDocsToolSupport.ParseSearchIndex(Index), isStale: false);
        Assert.Equal(expected, result.Hits[0].RelativePath);
    }

    [Fact]
    public async Task SavedIndexServesRestartsAndAnswersWhenARefreshFails()
    {
        var directory = Directory.CreateTempSubdirectory("CopilotDocsCache-");
        try
        {
            var cachePath = Path.Combine(directory.FullName, "nested", "index.json");
            var downloads = 0;
            Task<string> Download(CancellationToken _) { downloads++; return Task.FromResult(Index); }
            Task<string> Offline(CancellationToken _) => throw new InvalidOperationException("offline");

            var first = await CopilotDocsToolSupport.LoadThroughDiskCacheAsync(cachePath, Download, CancellationToken.None);
            var restarted = await CopilotDocsToolSupport.LoadThroughDiskCacheAsync(cachePath, Download, CancellationToken.None);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                CopilotDocsToolSupport.LoadThroughDiskCacheAsync(cachePath + ".missing", Offline, CancellationToken.None));
            File.SetLastWriteTimeUtc(cachePath, DateTime.UtcNow.AddDays(-2));
            var offline = await CopilotDocsToolSupport.LoadThroughDiskCacheAsync(cachePath, Offline, CancellationToken.None);
            var result = await SearchCachedIndexAsync("相机配置", offline.Index, offline.IsStale);

            Assert.Equal(1, downloads);
            Assert.False(first.IsStale);
            Assert.False(restarted.IsStale);
            Assert.True(offline.IsStale);
            Assert.True(result.IndexIsStale);
            Assert.NotEmpty(result.Hits);
            Assert.Contains("saved copy", CopilotDocsToolSupport.BuildContextBlock(result));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task PlannedTopicRanksBelowTheCurrentOne()
    {
        var result = await SearchCachedIndexAsync("相机 曝光时间", CopilotDocsToolSupport.ParseSearchIndex(Index), isStale: false);
        Assert.Equal(["camera.md", "roadmap.md"], result.Hits.Select(hit => hit.RelativePath));
    }

    private static async Task<CopilotDocsSearchQueryResult> SearchCachedIndexAsync(
        string query, CopilotDocsToolSupport.CopilotDocsSearchIndex index, bool isStale)
    {
        const BindingFlags staticState = BindingFlags.Static | BindingFlags.NonPublic;
        var indexField = typeof(CopilotDocsToolSupport).GetField("_cachedSearchIndex", staticState)!;
        var timeField = typeof(CopilotDocsToolSupport).GetField("_cachedSearchIndexUtc", staticState)!;
        var staleField = typeof(CopilotDocsToolSupport).GetField("_cachedSearchIndexIsStale", staticState)!;
        object? oldIndex = indexField.GetValue(null);
        object? oldTime = timeField.GetValue(null);
        object? oldStale = staleField.GetValue(null);
        try
        {
            indexField.SetValue(null, index);
            timeField.SetValue(null, DateTimeOffset.UtcNow);
            staleField.SetValue(null, isStale);
            return await CopilotDocsToolSupport.SearchAsync(query, CancellationToken.None);
        }
        finally
        {
            indexField.SetValue(null, oldIndex);
            timeField.SetValue(null, oldTime);
            staleField.SetValue(null, oldStale);
        }
    }
}
