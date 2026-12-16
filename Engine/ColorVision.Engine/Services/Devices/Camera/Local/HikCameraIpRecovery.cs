using ColorVision.Themes.Controls;
using cvColorVision;
using log4net;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Windows;

namespace ColorVision.Engine.Services.Devices.Camera.Local;

// IPv4 values use the MVS numeric representation, e.g. 192.168.0.41 = 0xC0A80029.
internal readonly record struct HikCameraAddress(string Serial, ulong Mac, uint Ip, uint Mask, uint Host);
internal sealed record HikIpDevice(HikCameraAddress Address, Action<uint, uint> SetCurrentIp);
internal readonly record struct HikHostAddress(uint Ip, uint Mask, bool Eligible);
internal sealed record HikIpSnapshot(IReadOnlyList<HikIpDevice> Cameras, IReadOnlyList<HikHostAddress> Hosts, IReadOnlySet<uint> Reserved);
internal sealed record HikIpChange(HikCameraAddress Camera, HikHostAddress Host, uint Candidate);
internal sealed class HikIpDeclinedException() : OperationCanceledException(EngineLocalization.Get("Camera_HikIpDeclined"));
internal sealed class HikIpConfirmationRequired(HikIpChange change, string message) : InvalidOperationException(message)
{
    public HikIpChange Change { get; } = change;
}

internal static class HikCameraIpRecovery
{
    private const int NetworkError = unchecked((int)0x80000206); // MV_E_NETER
    private static readonly ILog Log = LogManager.GetLogger(typeof(HikCameraIpRecovery));
    private static readonly object RecoveryGate = new();

    // Unwind the original session and video locks before invoking the UI. Approval is scoped to
    // the exact plan and passed only to the second attempt, which reacquires camera ownership.
    internal static T WithConfirmation<T>(Func<HikIpChange?, T> attempt, Func<string, bool>? confirm = null)
    {
        try { return attempt(null); }
        catch (HikIpConfirmationRequired request)
        {
            var change = request.Change;
            string prompt = Describe(change.Camera) + Environment.NewLine + Environment.NewLine
                + string.Format(EngineLocalization.Get("Camera_HikIpConfirm"), Ip(change.Candidate), Ip(change.Host.Mask));
            if (!(confirm ?? Ask)(prompt))
            {
                Log.Info($"[HikCameraIp] SN={change.Camera.Serial} declined; no IP change.");
                throw new HikIpDeclinedException();
            }
            return attempt(change);
        }
    }

    private static bool Ask(string prompt) =>
        Application.Current?.Dispatcher is { HasShutdownStarted: false, HasShutdownFinished: false }
        && MessageBox1.Show(prompt, EngineLocalization.Get("Camera_AutoAdaptHikIp"), MessageBoxButton.YesNo,
            MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    private static string Describe(HikCameraAddress camera) => string.Format(EngineLocalization.Get("Camera_HikIpMismatch"),
        camera.Serial, Ip(camera.Ip), Ip(camera.Host));

    internal static int Open(IntPtr handle, string serial, CameraModel model, CameraMode mode, bool useMvs, HikIpChange? approved)
    {
        bool supported = model == CameraModel.HK_USB && useMvs && mode != CameraMode.CV_MODE && !string.IsNullOrWhiteSpace(serial);
        if (approved != null && (!supported || serial != approved.Camera.Serial || cvCameraCSLib.CM_IsOpen(handle)))
            throw new InvalidOperationException(EngineLocalization.Get("Camera_HikIpConflict"));
        if (model != CameraModel.HK_USB) return cvCameraCSLib.CM_Open(handle);
        int OpenOnce() => cvCameraCSLib.WithHikDeviceList(() => cvCameraCSLib.CM_Open(handle));
        if (!supported) return OpenOnce();
        int result = OpenWithRecovery(serial, approved, OpenOnce, () =>
        {
            // Read this thread's native error context before any further discovery.
            string error = string.Empty;
            cvCameraCSLib.CM_GetErrorMessage(NetworkError, ref error);
            return cvCameraCSLib.CM_IsOpen(handle) ? string.Empty : error;
        }, () => Plan(serial, HikCameraNetwork.Scan(), HikCameraNetwork.HasArpReply),
            change => Apply(change, HikCameraNetwork.Scan, HikCameraNetwork.HasArpReply, Thread.Sleep));
        if (approved != null && result != cvErrorDefine.CV_ERR_SUCCESS)
        {
            string message = string.Format(EngineLocalization.Get("Camera_HikIpRetryFailed"), serial, Ip(approved.Candidate));
            throw LocalCameraCaptureService.CreateNativeException(message + Environment.NewLine + "CM_Open", result);
        }
        return result;
    }

    internal static int OpenWithRecovery(string serial, HikIpChange? approved, Func<int> open, Func<string> readError,
        Func<HikIpChange?> plan, Action<HikIpChange> apply)
    {
        string error = "MV_E_NETER (0x80000206)";
        if (approved == null)
        {
            int result = open();
            if (result != NetworkError) return result;
            error = readError();
            if (!error.EndsWith($"; Operation=OpenDevice; SN={serial}", StringComparison.Ordinal)) return result;
        }
        try
        {
            if (approved == null)
            {
                var proposal = plan();
                if (proposal == null) return NetworkError;
                Log.Info($"[HikCameraIp] SN={serial} requesting confirmation: {Ip(proposal.Camera.Ip)} -> {Ip(proposal.Candidate)}");
                throw new HikIpConfirmationRequired(proposal, Describe(proposal.Camera) + Environment.NewLine + EngineLocalization.Get("Camera_HikIpManual"));
            }
            lock (RecoveryGate)
            {
                apply(approved);
            }
        }
        catch (Exception ex) when (ex is not HikIpConfirmationRequired)
        {
            Log.Warn($"[HikCameraIp] SN={serial} original={error}", ex);
            string message = string.Format(EngineLocalization.Get("Camera_HikIpFailed"), serial, ex.Message);
            throw new InvalidOperationException($"{message}{Environment.NewLine}CM_Open: {error}", ex);
        }
        int retry = open();
        Log.Info($"[HikCameraIp] SN={serial} CM_Open retry={retry}");
        return retry;
    }

    internal static HikIpChange? Plan(string serial, HikIpSnapshot initial, Func<uint, uint, bool> hasArpReply)
    {
        var device = Find(initial, serial);
        if (device == null)
        {
            Log.Warn($"[HikCameraIp] SN={serial} skipped: no unique GigE camera and MAC.");
            return null;
        }
        var camera = device.Address;
        var hosts = initial.Hosts.Where(h => h.Ip == camera.Host).ToArray();
        if (hosts.Length != 1 || !hosts[0].Eligible || !PrivateNetwork(camera.Host)
            || !ValidHost(camera.Host, hosts[0].Mask) || !ValidHost(camera.Ip, camera.Mask)
            || OnLink(camera.Ip, hosts[0]) || initial.Hosts.Any(h => h.Ip == camera.Ip))
        {
            Log.Warn($"[HikCameraIp] SN={serial} camera={Ip(camera.Ip)} host={Ip(camera.Host)} skipped: no confirmed subnet mismatch on a unique local interface.");
            return null;
        }

        var host = hosts[0];
        uint candidate = Candidates(camera, host).Where(ip => Available(initial, camera, host, ip))
            .Take(3).FirstOrDefault(ip => !hasArpReply(host.Ip, ip));
        if (candidate == 0) throw new InvalidOperationException(Describe(camera) + Environment.NewLine + EngineLocalization.Get("Camera_HikIpConflict"));
        return new(camera, host, candidate);
    }

    internal static void Apply(HikIpChange change, Func<HikIpSnapshot> scan, Func<uint, uint, bool> hasArpReply, Action<int> wait)
    {
        var (camera, host, candidate) = change;
        string serial = camera.Serial;
        // Never silently substitute another address after the operator has approved this one.
        if (hasArpReply(host.Ip, candidate)) throw new InvalidOperationException(EngineLocalization.Get("Camera_HikIpConflict"));
        var current = scan();
        var target = Find(current, serial);
        if (target == null || target.Address != camera || !Available(current, camera, host, candidate))
            throw new InvalidOperationException(EngineLocalization.Get("Camera_HikIpConflict"));

        Log.Info($"[HikCameraIp] SN={serial} MAC={camera.Mac:X12} host={Ip(host.Ip)} old={Ip(camera.Ip)}/{Ip(camera.Mask)} ForceIp={Ip(candidate)}/{Ip(host.Mask)}");
        target.SetCurrentIp(candidate, host.Mask);

        var expected = camera with { Ip = candidate, Mask = host.Mask };
        for (int attempt = 0; attempt < 10; attempt++)
        {
            wait(250);
            var updated = scan();
            var found = Find(updated, serial);
            if (found?.Address == expected && Available(updated, expected, host, candidate))
            {
                Log.Info($"[HikCameraIp] SN={serial} verified={Ip(candidate)} attempt={attempt + 1}");
                return;
            }
        }
        throw new InvalidOperationException(string.Format(EngineLocalization.Get("Camera_HikIpUnverified"), Ip(candidate)));
    }

    private static HikIpDevice? Find(HikIpSnapshot data, string serial)
    {
        var matches = data.Cameras.Where(c => c.Address.Serial == serial).ToArray();
        if (matches.Length != 1) return null;
        var target = matches[0];
        ulong mac = target.Address.Mac;
        return mac is > 0 and <= 0xFFFFFFFFFFFF && (mac & 0x010000000000) == 0
            && data.Cameras.Count(c => c.Address.Mac == mac) == 1 ? target : null;
    }

    private static bool Available(HikIpSnapshot data, HikCameraAddress camera, HikHostAddress host, uint ip) =>
        data.Hosts.Count(h => h.Ip == host.Ip) == 1 && data.Hosts.Contains(host)
        && !data.Hosts.Any(h => h.Ip == ip || (h != host && OnLink(ip, h)))
        && !data.Reserved.Contains(ip)
        && !data.Cameras.Any(c => c.Address.Mac != camera.Mac && (c.Address.Ip == ip || c.Address.Ip == camera.Ip));

    private static IEnumerable<uint> Candidates(HikCameraAddress camera, HikHostAddress host)
    {
        // Prefer the old last octet within the adapter's subnet. Bound retries even on broad subnets.
        uint hostBits = Math.Min(~host.Mask, 255u);
        uint network = host.Ip & ~hostBits;
        for (uint i = 0; i <= hostBits; i++)
        {
            uint ip = network | ((camera.Ip + i) & hostBits);
            if (ip != host.Ip && (ip & 255) is not (0 or 255) && ValidHost(ip, host.Mask)) yield return ip;
        }
    }

    private static bool PrivateNetwork(uint ip) => ip >> 24 == 10 || ip >> 20 == 0xAC1 || ip >> 16 == 0xC0A8
        || (ip >> 16 == 0xA9FE && ((ip >> 8) & 255) is > 0 and < 255);

    private static bool ValidHost(uint ip, uint mask) => mask != 0 && ~mask >= 3 && (~mask & (~mask + 1)) == 0
        && ip >> 24 is > 0 and < 224 and not 127 && (ip & ~mask) != 0 && (ip | mask) != uint.MaxValue;

    private static bool OnLink(uint ip, HikHostAddress host) => (ip & host.Mask) == (host.Ip & host.Mask);

    private static string Ip(uint ip) => new IPAddress(BinaryPrimitives.ReverseEndianness(ip)).ToString();
}
