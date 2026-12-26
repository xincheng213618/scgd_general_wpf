using ColorVision.Update;
using System.Net.Http;

namespace ColorVision.UI.Tests;

public class UpdateRequestIdentityTests
{
    [Theory]
    [InlineData("GET", "https://updates.example/site/api/app/latest-version", true)]
    [InlineData("GET", "https://updates.example/site/api/plugins/Spectrum?view=update", true)]
    [InlineData("POST", "https://updates.example/site/api/plugins/batch-version-check", true)]
    [InlineData("GET", "https://updates.example/site/api/plugins/Spectrum", false)]
    [InlineData("GET", "https://updates.example/site2/api/app/latest-version", false)]
    [InlineData("GET", "https://another.example/site/api/app/latest-version", false)]
    [InlineData("GET", "file:///C:/site/api/app/latest-version", false)]
    public void OnlyConfiguredVersionRequestsCarryIdentity(string method, string url, bool expected)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), url);
        Assert.Equal(expected, UpdateRequestIdentityHandler.IsVersionCheck(request, ["https://updates.example/site"]));
    }
}
