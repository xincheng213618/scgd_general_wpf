using ColorVision.Solution.Workspace;

namespace ColorVision.UI.Tests;

public sealed class WorkspaceStartPageTests
{
    [Theory]
    [InlineData(" example.test ", "https://example.test/")]
    [InlineData("example.test:8443/page", "https://example.test:8443/page")]
    [InlineData("http://127.0.0.1:8080/page", "http://127.0.0.1:8080/page")]
    [InlineData("example.test/?redirect=http://example.test", "https://example.test/?redirect=http://example.test")]
    public void AddressesDefaultToHttpsAndPreserveExplicitWebSchemes(string input, string expected)
    {
        Assert.True(WorkspaceStartPage.TryParseAddress(input, out var address));
        Assert.Equal(expected, address!.AbsoluteUri);
    }

    [Theory]
    [InlineData("https://user@example.test/")]
    [InlineData("file:///C:/Documents/example.html")]
    [InlineData("file:/C:/Documents/example.html")]
    [InlineData("javascript:alert(1)")]
    [InlineData("mailto:recipient@example.test")]
    [InlineData("ftp://example.test/")]
    [InlineData("https://example.test\\folder")]
    [InlineData("//example.test/")]
    public void NonWebSchemesAndAmbiguousAddressesAreRejected(string input)
    {
        Assert.False(WorkspaceStartPage.TryParseAddress(input, out _));
        Assert.False(WorkspaceStartPage.TryParseLocalPath(input, out _));
    }

    [Theory]
    [InlineData(@"C:\Documents\image.png", @"C:\Documents\image.png")]
    [InlineData("\"D:\\My Images\\example.png\"", @"D:\My Images\example.png")]
    [InlineData(@"\\server\share\measurements", @"\\server\share\measurements")]
    public void LocalPathsStayInTheNativeRoutingPath(string input, string expected)
    {
        Assert.True(WorkspaceStartPage.TryParseLocalPath(input, out string? path));
        Assert.Equal(expected, path);
        Assert.False(WorkspaceStartPage.TryParseAddress(input, out _));
    }
}
