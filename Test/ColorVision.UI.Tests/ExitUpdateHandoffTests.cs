using ColorVision.Update;
using System.IO;
using System.Text;

namespace ColorVision.UI.Tests
{
    public sealed class ExitUpdateHandoffTests : IDisposable
    {
        private readonly string _rootDirectory = Path.Combine(
            Path.GetTempPath(),
            $"ColorVisionUpdateHandoff-{Guid.NewGuid():N}");

        public ExitUpdateHandoffTests()
        {
            Directory.CreateDirectory(_rootDirectory);
        }

        [Fact]
        public void ActiveOwnerCannotBeOverwrittenOrClearedByAnExpiredOwner()
        {
            var (program, root, stateRoot) = CreateActiveUpdate();
            var original = ExitUpdateHandoff.Prepare(program, root, stateRoot);
            Assert.True(ExitUpdateHandoff.TryDeferLaunchForActiveUpdate(program, null, stateRoot, true));
            Assert.Throws<InvalidOperationException>(() => ExitUpdateHandoff.Prepare(program, root, stateRoot));
            Assert.True(File.Exists(original.ReopenRequestPath));
            ExitUpdateHandoff.Clear(original);
            var current = ExitUpdateHandoff.Prepare(program, root, stateRoot);
            Assert.True(ExitUpdateHandoff.TryDeferLaunchForActiveUpdate(program, null, stateRoot, true));
            Assert.False(ExitUpdateHandoff.TryActivate(original, Environment.ProcessId));
            ExitUpdateHandoff.Clear(original);
            Assert.Equal(current.LaunchToken, File.ReadAllLines(current.MarkerPath)[0]);
            Assert.True(File.Exists(current.ReopenRequestPath));
            Assert.True(ExitUpdateHandoff.IsUpdateActive(program, stateRoot));
        }

        private (string ProgramDirectory, string UpdateRoot, string StateRoot) CreateActiveUpdate()
        {
            string programDirectory = Path.Combine(_rootDirectory, "ColorVision Install");
            string updateRoot = Path.Combine(_rootDirectory, "Update Root");
            string stateRoot = Path.Combine(_rootDirectory, "State");
            Directory.CreateDirectory(programDirectory);
            Directory.CreateDirectory(updateRoot);
            File.WriteAllText(Path.Combine(updateRoot, "update.bat"), "@echo off", new UTF8Encoding(false));
            return (programDirectory, updateRoot, stateRoot);
        }

        public void Dispose()
        {
            if (Directory.Exists(_rootDirectory))
                Directory.Delete(_rootDirectory, recursive: true);
        }
    }
}
