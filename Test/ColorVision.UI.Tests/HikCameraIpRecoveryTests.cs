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

    private sealed class Simulation
    {
        internal HikCameraAddress[] Devices = [Camera];
        internal HikHostAddress[] Hosts = [Adapter];
        internal HashSet<uint> Reserved = [];
        internal Func<uint, bool> InUse = _ => false;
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
                Devices[index] = camera with { Ip = ip, Mask = mask };
            })).ToArray(), Hosts, Reserved);
        }
    }
}
