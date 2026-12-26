using System.IO;

namespace ColorVision.Copilot.Tests;

// Read results hide line endings, so an edit copied from them must survive files that mix endings.
public sealed class CopilotWorkspacePatchLineEndingTests : IDisposable
{
    private readonly string _workspace = Directory.CreateTempSubdirectory("CopilotPatchLineEndings-").FullName;
    private readonly CopilotWorkspacePatchStore _store;

    public CopilotWorkspacePatchLineEndingTests()
    {
        _store = new CopilotWorkspacePatchStore(new CopilotWorkspaceChangeSetCheckpointStore(Path.Combine(_workspace, "checkpoints")));
    }

    [Fact]
    public async Task EditMatchesAcrossLineEndingsAndKeepsTheLocalStyle()
    {
        const string original = "one\r\ntwo\r\nthree\nfour\nfive\r\n";
        var path = Write("mixed.txt", original);
        var preview = await PreviewAsync(new { operation = "update", path, oldText = "three\nfour", newText = "THREE\nFOUR" });
        Assert.True(preview.Success, preview.ErrorMessage);
        var input = ChangeSet(preview);

        Assert.True((await _store.ApplyPatchEnvelopeAsync(Request(), input, CancellationToken.None)).Success);
        Assert.Equal("one\r\ntwo\r\nTHREE\nFOUR\nfive\r\n", File.ReadAllText(path));

        Assert.True((await _store.RollbackPatchEnvelopeAsync(Request(), input, CancellationToken.None)).Success);
        Assert.Equal(original, File.ReadAllText(path));
    }

    public void Dispose() => Directory.Delete(_workspace, recursive: true);

    private string Write(string name, string content)
    {
        var path = Path.Combine(_workspace, name);
        File.WriteAllText(path, content);
        return path;
    }

    private Task<CopilotToolResult> PreviewAsync(object operation) => _store.PreviewPatchEnvelopeAsync(Request(), new()
    {
        Arguments = new Dictionary<string, object?> { ["operations"] = new[] { operation } },
    }, CancellationToken.None);

    private static CopilotAgentToolInput ChangeSet(CopilotToolResult preview) => new()
    {
        Arguments = new Dictionary<string, object?>
        {
            ["changeSetId"] = preview.Content.Split('\n').Single(line => line.StartsWith("change_set_id:", StringComparison.Ordinal))["change_set_id:".Length..].Trim(),
        },
    };

    private CopilotAgentRequest Request() => new()
    {
        ConversationId = "line-endings", TaskId = "patch", WorkspacePath = _workspace,
        Mode = CopilotAgentMode.Code, UserText = "Apply the patch.", TaskIntentText = "Apply the patch.",
        WritableLocalRootPaths = [_workspace], SearchRootPaths = [_workspace], CodexHooksEnabled = false,
    };
}
