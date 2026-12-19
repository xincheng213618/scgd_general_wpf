using System.IO;

namespace ColorVision.Copilot.Tests;

public sealed class CopilotLocalPathAuthorizationTests
{
    [Fact]
    public void TraversalRemainsAnAuthorizationFailureEvenWhenTheTargetIsMissing()
    {
        using var fixture = new PathResolutionFixture();
        Assert.False(CopilotWorkspaceSearchSupport.TryResolveExistingFileWithinRoots("../outside/missing/camera.json", [fixture.Workspace], out var resolved, out var error));
        Assert.Empty(resolved);
        Assert.Contains("outside", error, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("does not exist", error, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class PathResolutionFixture : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("copilot-path-resolution-").FullName;
        public string Workspace { get; }
        public string Outside { get; }
        public PathResolutionFixture()
        {
            Workspace = Directory.CreateDirectory(Path.Combine(Root, "workspace")).FullName;
            Outside = Directory.CreateDirectory(Path.Combine(Root, "outside")).FullName;
            File.WriteAllText(Path.Combine(Outside, "camera.json"), "protected");
        }
        public void Dispose()
        {
            var fullPath = Path.GetFullPath(Root);
            Assert.StartsWith(Path.GetFullPath(Path.GetTempPath()), fullPath, StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith("copilot-path-resolution-", Path.GetFileName(fullPath));
            Directory.Delete(fullPath, recursive: true);
        }
    }

    [Fact]
    public void ExplicitAllowListRequiresAnExactFullyQualifiedPath()
    {
        var allowedPath = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "copilot-explicit-path", "sample.cs"));

        Assert.True(CopilotWorkspaceSearchSupport.IsExplicitlyAllowedPath(
            allowedPath.ToUpperInvariant(),
            [allowedPath]));
        Assert.False(CopilotWorkspaceSearchSupport.IsExplicitlyAllowedPath("sample.cs", [allowedPath]));
        Assert.False(CopilotWorkspaceSearchSupport.IsExplicitlyAllowedPath(
            Path.Combine(Path.GetDirectoryName(allowedPath)!, "sibling.cs"),
            [allowedPath]));
    }
}
