using ColorVision.Engine.Services.Devices.Camera.Local;

namespace ColorVision.UI.Tests;

public sealed class HikCameraIpRecoveryTests
{
    private const string Serial = "GigE-1";
    private const int NetworkError = unchecked((int)0x80000206);
    private const uint Host = 0xA9FE9BBB; // 169.254.155.187
    private const uint Mask = 0xFFFF0000;
    private const uint Candidate = 0xA9FE9B29;
    private static readonly HikCameraAddress Camera = new(Serial, 0x001122334455, 0xC0A80029, 0xFFFFFF00, Host);
    private static readonly HikHostAddress Adapter = new(Host, Mask, true);

    [Theory]
    [InlineData(1, "OpenDevice", Serial, false)]
    [InlineData(-10009, "OpenDevice", Serial, false)]
    [InlineData(unchecked((int)0x80000203), "OpenDevice", Serial, false)]
    [InlineData(NetworkError, "SetGain", Serial, false)]
    [InlineData(NetworkError, "OpenDevice", "other", false)]
    [InlineData(NetworkError, "OpenDevice", Serial, true)]
    public void OnlyMatchingOpenNetworkErrorRetriesOnce(int result, string operation, string serial, bool recover)
    {
        int opens = 0, changes = 0;
        int actual = HikCameraIpRecovery.WithConfirmation(approved => HikCameraIpRecovery.OpenWithRecovery(Serial, approved, () => { opens++; return result; },
            () => $"MVS MV_E_NETER (0x80000206): Network error; Operation={operation}; SN={serial}",
            () => new(Camera, Adapter, Candidate), _ => changes++), _ => true);
        Assert.Equal(result, actual);
        Assert.Equal(recover ? 2 : 1, opens);
        Assert.Equal(recover ? 1 : 0, changes);
    }

    [Fact]
    public void MismatchedSubnetChangesCameraOnlyAndVerifiesBeforeRetry()
    {
        var state = new Simulation();
        state.Confirm = message =>
        {
            Assert.Contains(Serial, message);
            Assert.Contains("192.168.0.41", message);
            Assert.Contains("169.254.155.187", message);
            Assert.Contains("169.254.155.41", message);
            Assert.Contains("255.255.0.0", message);
            Assert.Empty(state.Writes);
            return true;
        };
        Assert.True(state.Run());
        Assert.Equal(2, state.Opens);
        Assert.Equal([(Host, Candidate), (Host, Candidate)], state.Probes);
        Assert.Equal([(Candidate, Mask)], state.Writes);
        Assert.Equal(3, state.Scans);
    }

    [Fact]
    public void InvalidOrAmbiguousDiscoveryNeverWrites()
    {
        Simulation[] cases =
        [
            new() { Devices = [] },
            new() { Devices = [Camera with { Serial = "other" }] },
            new() { Devices = [Camera, Camera with { Mac = 4 }] },
            new() { Devices = [Camera, Camera with { Serial = "other" }] },
            new() { Devices = [Camera with { Mac = 0 }] },
            new() { Devices = [Camera with { Ip = Candidate }] },
            new() { Devices = [Camera with { Mask = 0 }] },
            new() { Hosts = [] },
            new() { Hosts = [Adapter, Adapter] },
            new() { Hosts = [Adapter with { Eligible = false }] },
            new() { Hosts = [Adapter with { Mask = 0xFF00FF00 }] },
            new() { Hosts = [Adapter with { Mask = 0xFFFFFFFE }] }
        ];
        foreach (var state in cases)
        {
            Assert.False(state.Run());
            Assert.Empty(state.Probes);
            Assert.Empty(state.Writes);
        }
    }

    [Fact]
    public void SkipsReservedAddressesOtherCamerasAndArpResponders()
    {
        var state = new Simulation
        {
            Devices = [Camera, Camera with { Serial = "peer", Mac = 2, Ip = Candidate + 1 }],
            Reserved = [Candidate],
            InUse = ip => ip == Candidate + 2
        };
        Assert.True(state.Run());
        Assert.Equal([(Host, Candidate + 2), (Host, Candidate + 3), (Host, Candidate + 3)], state.Probes);
        Assert.Equal([(Candidate + 3, Mask)], state.Writes);
    }

    [Fact]
    public void UsesActualInterfaceMaskAndDoesNotAssignTheHostOrBroadcast()
    {
        const uint local = 0xC0A80529;
        var state = new Simulation
        {
            Devices = [Camera with { Host = local }],
            Hosts = [new(local, 0xFFFFFFFC, true)]
        };
        Assert.True(state.Run());
        Assert.Equal([(local + 1, 0xFFFFFFFCu)], state.Writes);
    }

    [Fact]
    public void ConflictsAndProbeErrorsDoNotWrite()
    {
        var occupied = new Simulation { InUse = _ => true };
        Assert.Throws<InvalidOperationException>(() => occupied.Run());
        Assert.Equal(3, occupied.Probes.Count);
        Assert.Empty(occupied.Writes);

        var ambiguous = new Simulation { Hosts = [Adapter, Adapter with { Ip = Host + 1 }] };
        Assert.Throws<InvalidOperationException>(() => ambiguous.Run());
        Assert.Empty(ambiguous.Writes);

        var unknown = new Simulation { InUse = _ => throw new InvalidOperationException("probe failed") };
        Assert.Throws<InvalidOperationException>(() => unknown.Run());
        Assert.Empty(unknown.Writes);
    }

    [Fact]
    public void DeviceReplacementDuringProbeAbortsBeforeWrite()
    {
        var state = new Simulation();
        state.InUse = _ => { state.Devices = [Camera with { Mac = 2 }]; return false; };
        Assert.Throws<InvalidOperationException>(() => state.Run());
        Assert.Empty(state.Writes);
    }

    [Fact]
    public void UnverifiedChangeDoesNotRetryOpenOrIssueAnotherWrite()
    {
        var state = new Simulation { ReplaceAfterWrite = true };
        var error = Assert.Throws<InvalidOperationException>(() => state.Run());
        Assert.Contains("MV_E_NETER", error.Message);
        Assert.Contains("169.254.155.41", error.Message);
        Assert.Single(state.Writes);
        Assert.Equal(1, state.Opens);
    }

    [Fact]
    public void DecliningLeavesCameraUnchangedAndDoesNotRetry()
    {
        var state = new Simulation { Confirm = _ => false };
        Assert.Throws<HikIpDeclinedException>(() => state.Run());
        Assert.Empty(state.Writes);
        Assert.Equal(1, state.Opens);
    }

    [Fact]
    public void AddressTakenDuringConfirmationAbortsInsteadOfChangingToAnotherIp()
    {
        var state = new Simulation();
        state.Confirm = _ => { state.InUse = ip => ip == Candidate; return true; };
        Assert.Throws<InvalidOperationException>(() => state.Run());
        Assert.Empty(state.Writes);
        Assert.Equal(1, state.Opens);
    }

    [Fact]
    public void ADeclinedProposalDoesNotSuppressConfirmationOnTheNextConnection()
    {
        int prompts = 0;
        var state = new Simulation { Confirm = _ => ++prompts == 2 };
        Assert.Throws<HikIpDeclinedException>(() => state.Run());
        Assert.Empty(state.Writes);
        state.Opens = 0;
        Assert.True(state.Run());
        Assert.Equal(2, prompts);
        Assert.Equal([(Candidate, Mask)], state.Writes);
    }

    private sealed class Simulation
    {
        internal HikCameraAddress[] Devices = [Camera];
        internal HikHostAddress[] Hosts = [Adapter];
        internal HashSet<uint> Reserved = [];
        internal Func<uint, bool> InUse = _ => false;
        internal bool ReplaceAfterWrite;
        internal readonly List<(uint, uint)> Probes = [];
        internal readonly List<(uint, uint)> Writes = [];
        internal int Scans;
        internal int Opens;
        internal Func<string, bool> Confirm = _ => true;

        internal bool Run() => HikCameraIpRecovery.WithConfirmation(approved =>
            HikCameraIpRecovery.OpenWithRecovery(Serial, approved, () => ++Opens == 1 ? NetworkError : 1,
                () => $"MVS MV_E_NETER; Operation=OpenDevice; SN={Serial}",
                () => HikCameraIpRecovery.Plan(Serial, Scan(), Probe),
                change => HikCameraIpRecovery.Apply(change, Scan, Probe, _ => { })), Confirm) == 1;

        private bool Probe(uint host, uint ip)
        {
            Probes.Add((host, ip));
            return InUse(ip);
        }

        private HikIpSnapshot Scan()
        {
            Scans++;
            return new(Devices.Select((camera, index) => new HikIpDevice(camera, (ip, mask) =>
            {
                Writes.Add((ip, mask));
                Devices[index] = camera with { Ip = ip, Mask = mask, Mac = ReplaceAfterWrite ? 2 : camera.Mac };
            })).ToArray(), Hosts, Reserved);
        }
    }
}
