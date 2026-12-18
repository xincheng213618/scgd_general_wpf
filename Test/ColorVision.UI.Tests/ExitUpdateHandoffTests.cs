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

        [Fact]
        public void FailedReopenRequestStillDefersLaunchAndKeepsTheActiveMarker()
        {
            var (program, root, stateRoot) = CreateActiveUpdate();
            var state = ExitUpdateHandoff.Prepare(program, root, stateRoot);
            Directory.CreateDirectory(state.ReopenRequestPath);
            Assert.True(ExitUpdateHandoff.TryDeferLaunchForActiveUpdate(program, null, stateRoot, true));
            Assert.True(ExitUpdateHandoff.IsUpdateActive(program, stateRoot));
        }

        [Fact]
        public void SimultaneousPreparationsElectOnlyOneOwner()
        {
            var (program, root, stateRoot) = CreateActiveUpdate();
            var owners = new System.Collections.Concurrent.ConcurrentBag<ExitUpdateHandoffState>();
            Parallel.For(0, 12, _ =>
            {
                try { owners.Add(ExitUpdateHandoff.Prepare(program, root, stateRoot)); }
                catch (InvalidOperationException) { }
            });
            var owner = Assert.Single(owners);
            Assert.Equal(owner.LaunchToken, File.ReadAllLines(owner.MarkerPath)[0]);
        }

        [Fact]
        public void ActiveUpdateDefersLaunchAndRecordsReopenRequest()
        {
            (string programDirectory, string updateRoot, string stateRoot) = CreateActiveUpdate();
            ExitUpdateHandoffState state = ExitUpdateHandoff.Prepare(programDirectory, updateRoot, stateRoot);

            bool shouldDefer = ExitUpdateHandoff.TryDeferLaunchForActiveUpdate(
                programDirectory,
                launchToken: null,
                stateRootOverride: stateRoot,
                requestReopen: true);

            Assert.True(shouldDefer);
            Assert.True(File.Exists(state.MarkerPath));
            Assert.True(File.Exists(state.ReopenRequestPath));
        }

        [Fact]
        public void ActiveUpdateCanBeDetectedWithoutRecordingAReopenRequest()
        {
            (string programDirectory, string updateRoot, string stateRoot) = CreateActiveUpdate();
            ExitUpdateHandoffState state = ExitUpdateHandoff.Prepare(programDirectory, updateRoot, stateRoot);

            bool isActive = ExitUpdateHandoff.IsUpdateActive(programDirectory, stateRoot);

            Assert.True(isActive);
            Assert.True(File.Exists(state.MarkerPath));
            Assert.False(File.Exists(state.ReopenRequestPath));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("other-process")]
        public void ActiveUpdateDefersExportWithoutRecordingAReopenRequest(string? launchToken)
        {
            (string programDirectory, string updateRoot, string stateRoot) = CreateActiveUpdate();
            ExitUpdateHandoffState state = ExitUpdateHandoff.Prepare(programDirectory, updateRoot, stateRoot);

            bool shouldDefer = ExitUpdateHandoff.TryDeferLaunchForActiveUpdate(programDirectory, launchToken, stateRoot, requestReopen: false);

            Assert.True(shouldDefer);
            Assert.True(File.Exists(state.MarkerPath));
            Assert.False(File.Exists(state.ReopenRequestPath));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void UpdaterAuthorizedLaunchClearsHandoffAndContinues(bool requestReopen)
        {
            (string programDirectory, string updateRoot, string stateRoot) = CreateActiveUpdate();
            ExitUpdateHandoffState state = ExitUpdateHandoff.Prepare(programDirectory, updateRoot, stateRoot);
            File.WriteAllText(state.ReopenRequestPath, "requested", new UTF8Encoding(false));

            bool shouldDefer = ExitUpdateHandoff.TryDeferLaunchForActiveUpdate(
                programDirectory,
                state.LaunchToken,
                stateRoot,
                requestReopen);

            Assert.False(shouldDefer);
            Assert.False(File.Exists(state.MarkerPath));
            Assert.False(File.Exists(state.ReopenRequestPath));
        }

        [Fact]
        public void MissingUpdateBatchClearsStaleHandoffAndContinues()
        {
            string programDirectory = Path.Combine(_rootDirectory, "ColorVision");
            string updateRoot = Path.Combine(_rootDirectory, "UpdateRoot");
            string stateRoot = Path.Combine(_rootDirectory, "State");
            Directory.CreateDirectory(programDirectory);
            Directory.CreateDirectory(updateRoot);
            ExitUpdateHandoffState state = ExitUpdateHandoff.Prepare(programDirectory, updateRoot, stateRoot);

            bool shouldDefer = ExitUpdateHandoff.TryDeferLaunchForActiveUpdate(
                programDirectory,
                launchToken: null,
                stateRootOverride: stateRoot,
                requestReopen: true);

            Assert.False(shouldDefer);
            Assert.False(File.Exists(state.MarkerPath));
        }

        [Fact]
        public void LongRunningUpdaterRetainsOwnershipButReusedPidDoesNot()
        {
            var (program, root, stateRoot) = CreateActiveUpdate();
            var state = ExitUpdateHandoff.Prepare(program, root, stateRoot);
            Assert.True(ExitUpdateHandoff.TryActivate(state, Environment.ProcessId));
            File.SetLastWriteTimeUtc(state.MarkerPath, DateTime.UtcNow.AddHours(-1));
            Assert.True(ExitUpdateHandoff.IsUpdateActive(program, stateRoot));
            Assert.True(ExitUpdateHandoff.HasActiveUpdateForCleanup(stateRoot));
            Assert.Throws<InvalidOperationException>(() => ExitUpdateHandoff.Prepare(program, root, stateRoot));

            string[] lines = File.ReadAllLines(state.MarkerPath);
            Assert.True(long.Parse(lines[3]) > 0);
            lines[3] = "1";
            File.WriteAllLines(state.MarkerPath, lines);
            Assert.False(ExitUpdateHandoff.HasActiveUpdateForCleanup(stateRoot));
            Assert.False(ExitUpdateHandoff.IsUpdateActive(program, stateRoot));
            Assert.False(File.Exists(state.MarkerPath));
        }

        [Fact]
        public void LegacyMarkerWithPidOnlyRetainsItsExpiry()
        {
            var (program, root, stateRoot) = CreateActiveUpdate();
            var state = ExitUpdateHandoff.Prepare(program, root, stateRoot);
            File.WriteAllLines(state.MarkerPath, [state.LaunchToken, root, Environment.ProcessId.ToString()]);
            Assert.True(ExitUpdateHandoff.IsUpdateActive(program, stateRoot));
            File.SetLastWriteTimeUtc(state.MarkerPath, DateTime.UtcNow.AddHours(-1));
            Assert.False(ExitUpdateHandoff.IsUpdateActive(program, stateRoot));
        }

        [Fact]
        public void ExitedUpdaterProcessClearsHandoffAndContinues()
        {
            (string programDirectory, string updateRoot, string stateRoot) = CreateActiveUpdate();
            ExitUpdateHandoffState state = ExitUpdateHandoff.Prepare(programDirectory, updateRoot, stateRoot);
            Assert.True(ExitUpdateHandoff.TryActivate(state, int.MaxValue));

            bool shouldDefer = ExitUpdateHandoff.TryDeferLaunchForActiveUpdate(
                programDirectory,
                launchToken: null,
                stateRootOverride: stateRoot,
                requestReopen: true);

            Assert.False(shouldDefer);
            Assert.False(File.Exists(state.MarkerPath));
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
