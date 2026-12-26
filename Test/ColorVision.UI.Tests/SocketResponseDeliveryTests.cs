using ColorVision.SocketProtocol;
using Newtonsoft.Json;
using System.IO;
using System.Text;

namespace ColorVision.UI.Tests;

public sealed class SocketResponseDeliveryTests
{
    [Fact]
    public void ResponseCallbackRunsAfterWritingAndStaysOutOfJson()
    {
        using var stream = new MemoryStream();
        var writesObservedByCallback = new List<string>();
        var response = new SocketResponse
        {
            EventName = "SwitchPG",
            AfterSend = () => writesObservedByCallback.Add(Encoding.UTF8.GetString(stream.ToArray())),
        };
        string json = JsonConvert.SerializeObject(response);

        SocketManager.WriteJsonResponse(stream, response, json);

        Assert.DoesNotContain(nameof(SocketResponse.AfterSend), json);
        Assert.Equal(json, Assert.Single(writesObservedByCallback));
    }
}
