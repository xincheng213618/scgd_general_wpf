using System.IO;
using System.Text;

namespace ColorVision.Copilot.Tests;

public sealed class CopilotUnicodeFileReadTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("CopilotUnicodeFileReadTests-");

    [Fact]
    public async Task ReadAndSearchAgreeOnBomEncodedText()
    {
        const string source = "设备=相机🔬\r\nSUMMARY serial=CV-628 result=NG\r\n结束\r\n";
        var path = Path.Combine(_directory.FullName, "capture.log");
        await File.WriteAllTextAsync(path, source, new UTF8Encoding(true));
        var before = await File.ReadAllBytesAsync(path);
        var request = new CopilotAgentRequest
        {
            UserText = "读取 capture.log 中的 SUMMARY 并解释检测结果。",
            Mode = CopilotAgentMode.Auto,
            SearchRootPaths = [_directory.FullName],
        };

        var result = await new CopilotReadLocalFileTool().ExecuteAsync(request, new CopilotAgentToolInput { Path = "capture.log" }, CancellationToken.None);
        var search = CopilotGrepTextCapability.SearchWithinScope([_directory.FullName], [_directory.FullName], "SUMMARY", null, cursor: null, new CopilotTextSearchOptions(), CancellationToken.None);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Contains("设备=相机🔬", result.Content);
        Assert.Contains("SUMMARY serial=CV-628 result=NG", result.Content);
        Assert.Contains("结束", result.Content);
        Assert.Equal(path, Assert.Single(result.SuccessfullyReadLocalFilePaths));
        Assert.True(search.Success, search.ErrorMessage);
        Assert.Equal(2, Assert.Single(search.Matches).LineNumber);
        Assert.Equal(before, await File.ReadAllBytesAsync(path));
    }

    public void Dispose()
    {
        var resolved = Path.GetFullPath(_directory.FullName);
        if (!string.Equals(Path.GetDirectoryName(resolved), Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())), StringComparison.OrdinalIgnoreCase)
            || !Path.GetFileName(resolved).StartsWith("CopilotUnicodeFileReadTests-", StringComparison.Ordinal))
            throw new InvalidOperationException("The fixture directory is outside its temporary root.");
        Directory.Delete(resolved, recursive: true);
    }
}
