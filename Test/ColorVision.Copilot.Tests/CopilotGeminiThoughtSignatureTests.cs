using Microsoft.Extensions.AI;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace ColorVision.Copilot.Tests;

public sealed class CopilotGeminiThoughtSignatureTests
{
    [Theory]
    [InlineData("gemini-4-hydrogen", "https://generativelanguage.googleapis.com/v1beta/openai", "xhigh")]
    [InlineData("gemini-4-neon", "https://generativelanguage.googleapis.com/v1beta/openai/chat/completions", "xhigh")]
    [InlineData("gemini-4-carbon", "https://generativelanguage.googleapis.com/v1beta/openai", "high")]
    [InlineData("gemini-3.5-flash-lite", "https://generativelanguage.googleapis.com/v1beta/openai", "high")]
    [InlineData("gemini-4-hydrogen", "https://gateway.example.test/v1", null)]
    public void RawChatSendsOnlySupportedEffortsToTheOfficialEndpoint(string model, string endpoint, string? expected)
    {
        var profile = CreateProfile();
        profile.Model = model;
        profile.BaseUrl = endpoint;
        var payload = new Dictionary<string, object?>();

        CopilotReasoningRequestMapper.Apply(profile, payload);

        Assert.Equal(expected, payload.GetValueOrDefault("reasoning_effort"));
        Assert.Equal(expected != null, CopilotReasoningCapabilities.HasConfigurableReasoning(profile));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OfficialGeminiReplaysTheSignatureOnlyOnItsOriginalToolCall(bool streaming)
    {
        using var handler = new FixtureTransport(streaming);
        using var http = new HttpClient(handler);
        var profile = CreateProfile();
        using var client = CopilotOpenAiAgentChatClientFactory.Create(profile, http);
        var options = CopilotMicrosoftAgentFrameworkRuntime.BuildChatOptions(new CopilotAgentRequest { Profile = profile }, []);
        var user = new ChatMessage(ChatRole.User, "Read the fixture.");
        var response = streaming
            ? await client.GetStreamingResponseAsync([user], options).ToChatResponseAsync()
            : await client.GetResponseAsync([user], options);
        // A provider checkpoint keeps portable messages, so the signature must survive without SDK objects.
        var assistantJson = JsonSerializer.Serialize(Assert.Single(response.Messages), AIJsonUtilities.DefaultOptions);
        var assistant = JsonSerializer.Deserialize<ChatMessage>(assistantJson, AIJsonUtilities.DefaultOptions)!;
        Assert.Null(assistant.RawRepresentation);
        Assert.Equal(new[] { "call-first", "call-second" }, assistant.Contents.OfType<FunctionCallContent>().Select(call => call.CallId));

        await client.GetResponseAsync([user, assistant, new ChatMessage(ChatRole.Tool,
        [new FunctionResultContent("call-first", "first"), new FunctionResultContent("call-second", "second")])], options);

        using var firstRequest = JsonDocument.Parse(handler.RequestBodies[0]);
        Assert.Equal("xhigh", firstRequest.RootElement.GetProperty("reasoning_effort").GetString());
        using var replay = JsonDocument.Parse(handler.RequestBodies[1]);
        var messages = replay.RootElement.GetProperty("messages").EnumerateArray().ToArray();
        var replayedAssistant = Assert.Single(messages, message => message.GetProperty("role").GetString() == "assistant");
        var calls = replayedAssistant.GetProperty("tool_calls");
        Assert.Equal("call-first", calls[0].GetProperty("id").GetString());
        Assert.Equal("fixture-signature", calls[0].GetProperty("extra_content").GetProperty("google").GetProperty("thought_signature").GetString());
        using var firstCallArguments = JsonDocument.Parse(calls[0].GetProperty("function").GetProperty("arguments").GetString()!);
        Assert.Equal(1, firstCallArguments.RootElement.GetProperty("index").GetInt32());
        Assert.Equal("call-second", calls[1].GetProperty("id").GetString());
        Assert.False(calls[1].TryGetProperty("extra_content", out _));
        Assert.Equal(new[] { "call-first", "call-second" }, messages.Where(message => message.GetProperty("role").GetString() == "tool")
            .Select(message => message.GetProperty("tool_call_id").GetString()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DuplicateIdsCannotAttachOneSignatureToTwoToolCalls(bool streaming)
    {
        using var handler = new FixtureTransport(streaming, duplicateId: true);
        using var http = new HttpClient(handler);
        using var client = CopilotOpenAiAgentChatClientFactory.Create(CreateProfile(), http);
        ChatMessage[] messages = [new(ChatRole.User, "Read the fixture.")];

        var exception = await Assert.ThrowsAsync<System.IO.InvalidDataException>(async () =>
        {
            if (!streaming)
            {
                await client.GetResponseAsync(messages);
                return;
            }
            await foreach (var update in client.GetStreamingResponseAsync(messages))
                Assert.DoesNotContain(update.Contents, content => content is FunctionCallContent);
        });
        Assert.Contains("duplicate tool call IDs", exception.Message);
    }

    private static CopilotProfileConfig CreateProfile() => new()
    {
        VendorType = CopilotVendorType.Gemini,
        ProviderType = CopilotProviderType.OpenAICompatible,
        BaseUrl = "https://generativelanguage.googleapis.com/v1beta/openai",
        Model = "gemini-4-hydrogen",
        ApiKey = "fixture-key",
        ReasoningMode = CopilotReasoningMode.XHigh,
    };

    private sealed class FixtureTransport(bool streaming, bool duplicateId = false) : HttpMessageHandler
    {
        public List<string> RequestBodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestBodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            var isFirst = RequestBodies.Count == 1;
            var body = !isFirst ? FinalCompletion : streaming ? Stream : ToolCompletion;
            if (duplicateId)
                body = body.Replace("call-second", "call-first", StringComparison.Ordinal);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, isFirst && streaming ? "text/event-stream" : "application/json"),
            };
        }

        private const string ToolCompletion = """
            {"id":"fixture-1","object":"chat.completion","created":1,"model":"gemini-4-hydrogen","choices":[{"index":0,"message":{"role":"assistant","content":"checking","tool_calls":[{"id":"call-first","type":"function","function":{"name":"read","arguments":"{\"index\":1}"},"extra_content":{"google":{"thought_signature":"fixture-signature"}}},{"id":"call-second","type":"function","function":{"name":"read","arguments":"{\"index\":2}"}}]},"finish_reason":"stop"}]}
            """;

        private const string Stream = """
            data: {"id":"fixture-stream","object":"chat.completion.chunk","created":1,"model":"gemini-4-hydrogen","choices":[{"index":0,"delta":{"role":"assistant","content":"checking","tool_calls":[{"index":0,"id":"call-first","type":"function","function":{"name":"read","arguments":"{"}},{"index":1,"id":"call-second","type":"function","function":{"name":"read","arguments":"{\"index\":2}"}}]},"finish_reason":null}]}

            data: {"id":"fixture-stream","object":"chat.completion.chunk","created":1,"model":"gemini-4-hydrogen","choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"function":{"arguments":"\"index\":1}"},"extra_content":{"google":{"thought_signature":"fixture-signature"}}}]},"finish_reason":null}]}

            data: {"id":"fixture-stream","object":"chat.completion.chunk","created":1,"model":"gemini-4-hydrogen","choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}

            data: [DONE]

            """ + "\n";

        private const string FinalCompletion = """
            {"id":"fixture-2","object":"chat.completion","created":2,"model":"gemini-4-hydrogen","choices":[{"index":0,"message":{"role":"assistant","content":"ok"},"finish_reason":"stop"}]}
            """;
    }
}
