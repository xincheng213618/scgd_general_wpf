using ColorVision.Solution.Explorer;
using System.IO;
using System.Reflection;

namespace ColorVision.UI.Tests;

public sealed class SolutionNodePopulationTests
{
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public void WorkspaceExitKeepsExternalChangesAndPreservesTheLocalDraft(bool localEdit, bool externalEdit)
    {
        WpfTestHost.Invoke(() =>
        {
            using PopulationFixture fixture = new();
            SolutionConfigStore.Save(fixture.SolutionPath, new SolutionConfig { StartupProject = "opened.cvproj" });
            using var root = new SolutionExplorer(new SolutionEnvironments { SolutionPath = fixture.SolutionPath });
            if (externalEdit)
                SolutionConfigStore.Save(fixture.SolutionPath, new SolutionConfig { StartupProject = "external.cvproj" });
            byte[] beforeExit = File.ReadAllBytes(fixture.SolutionPath);
            if (localEdit) root.Config.StartupProject = "unsaved.cvproj";

            var handler = (EventHandler)typeof(SolutionExplorer)
                .GetField("_processExitHandler", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(root)!;
            handler(null, EventArgs.Empty);

            string[] drafts = Directory.GetFiles(fixture.Root, "*.cvsln.conflict-*");
            if (externalEdit)
                Assert.Equal(beforeExit, File.ReadAllBytes(fixture.SolutionPath));
            else
                Assert.Equal("unsaved.cvproj", SolutionConfigStore.Load(fixture.SolutionPath).Config.StartupProject);

            if (localEdit && externalEdit)
                Assert.Equal("unsaved.cvproj", SolutionConfigStore.Load(Assert.Single(drafts)).Config.StartupProject);
            else
                Assert.Empty(drafts);
        });
    }

    [Fact]
    public void FailedSolutionItemRegistrationKeepsTheWorkspaceUnchangedAndCanBeRetried()
    {
        WpfTestHost.Invoke(() =>
        {
            using PopulationFixture fixture = new();
            string source = fixture.WriteFile("Notes.txt");
            SolutionConfigStore.Save(fixture.SolutionPath, new SolutionConfig());
            using var root = new SolutionExplorer(new SolutionEnvironments { SolutionPath = fixture.SolutionPath });
            SolutionConfig original = root.Config;
            string originalConfig = SolutionConfigStore.Serialize(original);
            byte[] originalFile = File.ReadAllBytes(fixture.SolutionPath);
            bool registered = false;
            string error = string.Empty;
            Exception? escaped;
            using (File.Open(fixture.SolutionPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                escaped = Record.Exception(() => registered = root.RegisterSolutionItems([source], null, out error));

            Assert.Equal(originalConfig, SolutionConfigStore.Serialize(root.Config));
            Assert.Same(original, root.Config);
            Assert.Null(escaped);
            Assert.False(registered);
            Assert.Contains("保存解决方案", error);
            Assert.Equal(originalFile, File.ReadAllBytes(fixture.SolutionPath));
            Assert.False(root.OperationHistory.CanUndo);

            Assert.True(root.RegisterSolutionItems([source], null, out error), error);
            Assert.Single(root.Config.SolutionItems);
            Assert.Single(SolutionConfigStore.Load(fixture.SolutionPath).Config.SolutionItems);
            Assert.True(root.OperationHistory.CanUndo);
            Assert.True(File.Exists(source));
        });
    }

    private sealed class PopulationFixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "ColorVisionSolutionPopulationTests", Guid.NewGuid().ToString("N"));
        public string SolutionPath => Path.Combine(Root, "Workspace.cvsln");

        public PopulationFixture() => Directory.CreateDirectory(Root);

        public string WriteFile(string name)
        {
            string path = Path.Combine(Root, name);
            File.WriteAllText(path, "fixture");
            return path;
        }

        public void Dispose()
        {
            string path = Path.GetFullPath(Root);
            string allowedRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "ColorVisionSolutionPopulationTests")) + Path.DirectorySeparatorChar;
            if (!path.StartsWith(allowedRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Unexpected test workspace path.");
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
    }
}
