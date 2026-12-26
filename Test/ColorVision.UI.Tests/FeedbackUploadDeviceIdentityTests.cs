using ColorVision.UI.Desktop.Feedback;
using ColorVision.UI.Marketplace;
using ColorVision.Update;
using System.Security.Cryptography;
using System.Text;

namespace ColorVision.UI.Tests;

public sealed class FeedbackUploadDeviceIdentityTests
{
    [Theory]
    [InlineData("file:///C:/offline-updates")]
    [InlineData("https://intranet.example.test")]
    public async Task OfficialFeedbackUsesTheSameOriginIdentityIndependentlyOfConfiguredUpdates(string configuredSource)
    {
        IReadOnlyList<string> previousSources = MarketplaceConfig.ServiceBaseUrls;
        string previousActive = MarketplaceConfig.UpdateSourceUrl;
        MarketplaceConfig.SetServiceBaseUrls([configuredSource]);
        try
        {
            Uri endpoint = UpdateHistoryDeviceIdentity.OfficialFeedbackEndpoint;
            Assert.Equal(MarketplaceConfig.ServiceBaseUrl + "/api/feedback", endpoint.AbsoluteUri);
            Assert.Null(UpdateHistoryDeviceIdentity.TryGetDeviceId(endpoint));

            byte[] seed = Enumerable.Range(0, 32).Select(value => (byte)value).ToArray();
            string key = UpdateHistoryDeviceIdentity.DeriveKey(seed, new Uri(MarketplaceConfig.ServiceBaseUrl).GetLeftPart(UriPartial.Authority));
            string expected = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
            string? actual = await FeedbackUploadDeviceIdentity.TryGetAsync(endpoint, CancellationToken.None, (target, _) =>
            {
                string targetKey = UpdateHistoryDeviceIdentity.DeriveKey(seed, target.GetLeftPart(UriPartial.Authority));
                return Task.FromResult<string?>(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(targetKey))));
            });

            Assert.Equal(expected, actual);
            Assert.NotEqual(key, actual);
        }
        finally
        {
            MarketplaceConfig.SetServiceBaseUrls(previousSources);
            MarketplaceConfig.SetActiveServiceBaseUrl(previousActive);
        }
    }
}
