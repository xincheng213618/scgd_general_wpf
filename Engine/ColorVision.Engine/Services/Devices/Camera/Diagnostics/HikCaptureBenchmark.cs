extern alias HikMvsSdk;
using MyCamera = HikMvsSdk::MvCamCtrl.NET.MyCamera;
using PixelType = HikMvsSdk::MvCamCtrl.NET.MyCamera.MvGvspPixelType;
using cvColorVision;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace ColorVision.Engine.Services.Devices.Camera.Diagnostics;

internal sealed record HikTestDevice(string Serial, string Model, string Transport, MyCamera.MV_CC_DEVICE_INFO Native,
    MyCamera.MV_GENTL_DEV_INFO? GenTL = null)
{
    public override string ToString() => $"{Model} · {Serial} · {Transport}";
}

internal sealed record HikCaptureSample(int Run, int Index, double SetupMs, double CaptureMs,
    double WaitMs, double ConvertMs, double ThreadCpuMs, uint FrameId, uint Width, uint Height, float ActualExposureUs, float ActualGain,
    uint Channels, string? RawExportPath = null, string? RoiPhase = null, string? BayerRoute = null)
{
    public bool FirstFrame => Index == 1;
    public double CycleMs => SetupMs + CaptureMs;
    public string OutputFormat => Channels == 1 ? "Mono16" : "RGB48";
}

internal sealed record HikTestFrameFormat(PixelType Source, uint Channels, PixelType? ExpandedBayerFormat = null)
{
    public string OutputFormat => Channels == 1 ? "Mono16" : "RGB48";
    public int SourceBits => ExpandedBayerFormat.HasValue ? 12 : 16;
    public string RawFileName => Channels == 1 ? "frame.mono16.raw" : $"frame.bayer{SourceBits}.raw";
    public string BayerPattern => (ExpandedBayerFormat ?? Source) switch
    {
        PixelType.PixelType_Gvsp_BayerRG16 => "RGGB",
        PixelType.PixelType_Gvsp_BayerGR16 => "GRBG",
        PixelType.PixelType_Gvsp_BayerGB16 => "GBRG",
        PixelType.PixelType_Gvsp_BayerBG16 => "BGGR",
        _ => "None"
    };
}

// Used only in the --hik-capture-test process. No DeviceCamera, database, cache or flow state is involved.
internal static class HikCaptureBenchmark
{
    private const string AdcBitDepth = "ADCBitDepth";
    private const string Adc16Symbol = "ADCBitDepth_16";
    // The bundled managed SDK omits this constant from the native MVS error header.
    private const int NodeNotFound = unchecked((int)0x80000109);
    private static bool sdkInitialized;
    private static readonly object enumerationLock = new();

    private readonly record struct CameraRegion(long X, long Y, uint Width, uint Height);

    internal static IReadOnlyList<HikTestDevice> Discover(CameraModel model, IProgress<string>? log = null)
    {
        if (!HikCaptureTestSettings.SupportsModel(model))
            throw new InvalidOperationException(EngineLocalization.Get("HikTest_HkOnly"));
        lock (enumerationLock) return DiscoverCore(model, log);
    }

    private static IReadOnlyList<HikTestDevice> DiscoverCore(CameraModel model, IProgress<string>? log)
    {
        EnsureSdk();
        if (model == CameraModel.HK_CARD) return DiscoverFrameGrabbers(log);
        MyCamera.MV_CC_DEVICE_INFO_LIST list = new();
        Check(MyCamera.MV_CC_EnumDevices_NET(MyCamera.MV_GIGE_DEVICE | MyCamera.MV_USB_DEVICE, ref list), "EnumDevices");
        var devices = new List<HikTestDevice>();
        for (int i = 0; i < list.nDeviceNum; i++)
        {
            var info = Marshal.PtrToStructure<MyCamera.MV_CC_DEVICE_INFO>(list.pDeviceInfo[i]);
            if (info.nTLayerType == MyCamera.MV_GIGE_DEVICE)
            {
                var detail = (MyCamera.MV_GIGE_DEVICE_INFO)MyCamera.ByteToStruct(info.SpecialInfo.stGigEInfo, typeof(MyCamera.MV_GIGE_DEVICE_INFO));
                devices.Add(new(detail.chSerialNumber.TrimEnd('\0'), detail.chModelName.TrimEnd('\0'), "GigE", info));
            }
            else if (info.nTLayerType == MyCamera.MV_USB_DEVICE)
            {
                var detail = (MyCamera.MV_USB3_DEVICE_INFO)MyCamera.ByteToStruct(info.SpecialInfo.stUsb3VInfo, typeof(MyCamera.MV_USB3_DEVICE_INFO));
                devices.Add(new(detail.chSerialNumber.TrimEnd('\0'), detail.chModelName.TrimEnd('\0'), "USB3", info));
            }
        }
        return devices;
    }

    private static IReadOnlyList<HikTestDevice> DiscoverFrameGrabbers(IProgress<string>? log)
    {
        var directories = new List<string>();
        using (var process = Process.GetCurrentProcess())
            foreach (ProcessModule module in process.Modules)
                if (module.ModuleName.Equals("MvCameraControl.dll", StringComparison.OrdinalIgnoreCase)
                    && Path.GetDirectoryName(module.FileName) is string directory)
                    directories.Add(directory);
        foreach (string variable in new[] { "CommonProgramFiles(x86)", "CommonProgramFiles" })
            if (Environment.GetEnvironmentVariable(variable) is string common)
                directories.Add(Path.Combine(common, "MVS", "Runtime", "Win64_x64"));
        string[] producers = new[] { "MvFGProducerCML.cti", "MvFGProducerCXP.cti", "MvFGProducerGEV.cti", "MvFGProducerXoF.cti" }
            .Select(name => directories.Select(directory => Path.Combine(directory, name)).FirstOrDefault(File.Exists))
            .OfType<string>().ToArray();
        if (producers.Length == 0) throw new InvalidOperationException(EngineLocalization.Get("HikTest_SdkRequired"));
        var devices = new List<HikTestDevice>();
        Exception? firstError = null;
        foreach (string producer in producers)
        {
            MyCamera.MV_GENTL_IF_INFO_LIST interfaces = new();
            int code = MyCamera.MV_CC_EnumInterfacesByGenTL_NET(ref interfaces, producer);
            log?.Report($"[HikTestGenTL] Producer={producer}; Interfaces={interfaces.nInterfaceNum}; Result=0x{code:X8}");
            if (code != MyCamera.MV_OK)
            {
                firstError ??= new InvalidOperationException($"EnumInterfacesByGenTL: 0x{code:X8}; Producer={producer}");
                continue;
            }
            // SDK-owned enumeration pointers must be copied before another enumeration.
            var snapshots = new List<MyCamera.MV_GENTL_IF_INFO>();
            for (int i = 0; i < interfaces.nInterfaceNum; i++)
                snapshots.Add(Marshal.PtrToStructure<MyCamera.MV_GENTL_IF_INFO>(interfaces.pIFInfo[i]));
            foreach (var snapshot in snapshots)
            {
                var info = snapshot;
                MyCamera.MV_GENTL_DEV_INFO_LIST list = new();
                code = MyCamera.MV_CC_EnumDevicesByGenTL_NET(ref info, ref list);
                log?.Report($"[HikTestGenTL] Producer={producer}; Interface={info.chInterfaceID}; Type={info.chTLType}; Devices={list.nDeviceNum}; Result=0x{code:X8}");
                if (code != MyCamera.MV_OK)
                {
                    firstError ??= new InvalidOperationException($"EnumDevicesByGenTL: 0x{code:X8}; Interface={info.chInterfaceID}");
                    continue;
                }
                for (int i = 0; i < list.nDeviceNum; i++)
                {
                    var device = Marshal.PtrToStructure<MyCamera.MV_GENTL_DEV_INFO>(list.pDeviceInfo[i]);
                    devices.Add(new(device.chSerialNumber.TrimEnd('\0'), device.chModelName.TrimEnd('\0'),
                        $"GenTL/{device.chTLType.TrimEnd('\0')}", default, device));
                    log?.Report($"[HikTestGenTL] SN={device.chSerialNumber}; Model={device.chModelName}; CtiIndex={device.nCtiIndex}; Device={device.chDeviceID}");
                }
            }
        }
        // CTI indices are shared by open handles; do not unload producers after scanning.
        if (devices.Count == 0 && firstError != null) ExceptionDispatchInfo.Capture(firstError).Throw();
        return devices;
    }

    internal static void Run(HikCaptureTestSettings settings, int run, BlockingCollection<HikCaptureRequest> captureRequests,
        IProgress<bool> ready, IProgress<HikCaptureSample> samples, IProgress<string> log, CancellationToken cancellation)
    {
        if (!HikCaptureTestSettings.SupportsModel(settings.CameraModel) || string.IsNullOrWhiteSpace(settings.CameraId) || !float.IsFinite(settings.ExposureMs) || settings.ExposureMs <= 0
            || settings.ExposureMs > 60000 || !float.IsFinite(settings.Gain) || settings.Gain < 0
            || settings.BayerQuality > (uint)HikBayerQuality.AcceleratedQ3)
            throw new InvalidOperationException(EngineLocalization.Get("HikTest_InvalidSettings"));
        EnsureSdk();
        cancellation.ThrowIfCancellationRequested();
        log.Report($"Run {run} · MVS · {DateTimeOffset.Now:O}\n"
            + $"SN={settings.CameraId}; model={settings.CameraModel}; exposure={settings.ExposureMs.ToString(CultureInfo.InvariantCulture)} ms; gain={settings.Gain.ToString(CultureInfo.InvariantCulture)}; manual single-frame; average=1\n"
            + $"MVS SDK=0x{MyCamera.MV_CC_GetSDKVersion_NET():X8}; Bayer quality={settings.BayerQuality}; process={Environment.ProcessId}");
        using var process = Process.GetCurrentProcess();
        foreach (ProcessModule module in process.Modules)
            if (module.ModuleName.Equals("MvCameraControl.dll", StringComparison.OrdinalIgnoreCase))
                log.Report($"{module.ModuleName}: {module.FileVersionInfo.FileVersion} · {module.FileName}");
        RunMvs(settings, run, captureRequests, ready, samples, log, cancellation);
    }

    private static unsafe void RunMvs(HikCaptureTestSettings settings, int run, BlockingCollection<HikCaptureRequest> captureRequests,
        IProgress<bool> ready, IProgress<HikCaptureSample> samples, IProgress<string> log, CancellationToken cancellation)
    {
        HikTestDevice device = Discover(settings.CameraModel, log).FirstOrDefault(d => d.Serial.Equals(settings.CameraId, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException(EngineLocalization.Get("HikTest_NotFound"));
        var camera = new MyCamera();
        if (device.GenTL is { } genTL) Check(camera.MV_CC_CreateDeviceByGenTL_NET(ref genTL), "CreateDeviceByGenTL");
        else
        {
            var info = device.Native;
            Check(camera.MV_CC_CreateDevice_NET(ref info), "CreateDevice");
        }
        bool opened = false, grabbing = false;
        IntPtr output = IntPtr.Zero, expandedBayer = IntPtr.Zero;
        var restore = new Stack<(string Name, Action Restore)>();
        var cleanupErrors = new List<Exception>();
        Exception? captureFailure = null;
        try
        {
            var opening = Stopwatch.StartNew();
            Check(camera.MV_CC_OpenDevice_NET(), "OpenDevice");
            opened = true;
            log.Report($"{device}; open={opening.Elapsed.TotalMilliseconds:F3} ms (excluded from frame timing)");
            MyCamera.MVCC_ENUMVALUE adc = new();
            int adcCode = camera.MV_CC_GetEnumValue_NET(AdcBitDepth, ref adc);
            var originalPixel = ReadEnum("PixelFormat");
            LogCameraNodes(camera, log, "Before");

            bool color = !IsMonoFormat(originalPixel.nCurValue);
            bool restoreAdcAndPixel = color && PrepareColorAdc16(adc, adcCode, originalPixel.nCurValue);
            var pixel = color ? ReadEnum("PixelFormat") : originalPixel;
            var format = SelectFormat(pixel, originalPixel.nCurValue);
            var source = format.Source;
            bool advertised = pixel.nSupportValue.Take(checked((int)pixel.nSupportedNum)).Contains((uint)source);
            log.Report($"PixelFormat: current=0x{pixel.nCurValue:X8}; selected={source}; advertised={advertised}; SDK write/readback required.");
            SetEnum("PixelFormat", (uint)source, saveOriginal: !restoreAdcAndPixel);
            ConfigureSoftwareTrigger();
            SetEnum("ExposureAuto", 0);
            SetEnum("GainAuto", 0);
            // CameraManager::SetExpTime truncates milliseconds to integer microseconds.
            int exposureUs = checked((int)(settings.ExposureMs * 1000));
            SetFloat("ExposureTime", exposureUs);
            SetFloat("Gain", settings.Gain);
            var requestedQuality = (HikBayerQuality)settings.BayerQuality;
            bool tryCustomQ2 = requestedQuality == HikBayerQuality.AcceleratedQ2 && source == PixelType.PixelType_Gvsp_BayerRG16;
            // This diagnostic uses the SDK 3 reference for the native qualified Q3 path.
            uint sdkQuality = (uint)(requestedQuality switch
            {
                HikBayerQuality.AcceleratedQ2 when tryCustomQ2 => HikBayerQuality.Optimal,
                HikBayerQuality.AcceleratedQ2 or HikBayerQuality.AcceleratedQ3 => HikBayerQuality.OptimalPlus,
                _ => requestedQuality
            });
            if (format.Channels == 3) Check(camera.MV_CC_SetBayerCvtQuality_NET(sdkQuality), "SetBayerCvtQuality");
            Check(camera.MV_CC_SetImageNodeNum_NET(2), "SetImageNodeNum");
            uint baselineWidth = checked((uint)GetInt(camera, "Width")), baselineHeight = checked((uint)GetInt(camera, "Height"));
            int baselineOutputLength = OutputLength(baselineWidth, baselineHeight, format.Channels);
            output = Marshal.AllocHGlobal(baselineOutputLength);
            if (format.ExpandedBayerFormat.HasValue) expandedBayer = Marshal.AllocHGlobal(OutputLength(baselineWidth, baselineHeight, 1));
            string cameraSettings = LogCameraNodes(camera, log, "Capture");
            string conversionPath = format.ExpandedBayerFormat is { } expanded ? $"{source} → {expanded} (12-bit samples left-aligned) → {format.OutputFormat}"
                : $"{source} → {format.OutputFormat}";
            log.Report($"Output: {conversionPath}; SDK Bayer quality={(format.Channels == 3 ? sdkQuality.ToString() : "N/A")}; destination={baselineOutputLength} bytes; reused\n"
                + "ADC depth, ROI, black level, white balance and transport settings are read back for this capture; no UserSetSave is used.");
            Check(camera.MV_CC_StartGrabbing_NET(), "StartGrabbing");
            grabbing = true;
            uint? lastFrame = null;
            int sampleIndex = 0;
            ready.Report(true);
            while (true)
            {
                // Keep the same connection and buffer between manual clicks. Idle time is not measured.
                HikCaptureRequest request = captureRequests.Take(cancellation);
                if (request.TestHardwareRoi) CaptureHardwareRoi();
                else Capture(baselineWidth, baselineHeight, request.RawExportPath);
            }

            void Capture(uint width, uint height, string? rawExportPath = null, string? roiPhase = null)
            {
                cancellation.ThrowIfCancellationRequested();
                int i = ++sampleIndex;
                int sourceLength = OutputLength(width, height, 1);
                int length = OutputLength(width, height, format.Channels);
                var setup = Stopwatch.StartNew();
                // Match CameraManager's readback tolerances (0.05 gain / 200 us, 2 s deadline).
                float actualGain = SetAndVerifyFloat(camera, "Gain", settings.Gain, 0.05f, cancellation);
                float actualExposure = SetAndVerifyFloat(camera, "ExposureTime", exposureUs, 200, cancellation);
                Check(camera.MV_CC_ClearImageBuffer_NET(), "ClearImageBuffer");
                double setupMs = setup.Elapsed.TotalMilliseconds;
                MyCamera.MV_FRAME_OUT frame = new();
                double cpu = ThreadCpuMilliseconds();
                var capture = Stopwatch.StartNew();
                Check(camera.MV_CC_SetCommandValue_NET("TriggerSoftware"), "TriggerSoftware");
                int timeout = checked((int)Math.Max(5000, settings.ExposureMs + 3000));
                while (true)
                {
                    cancellation.ThrowIfCancellationRequested();
                    int code = camera.MV_CC_GetImageBuffer_NET(ref frame, 100);
                    if (code == MyCamera.MV_OK) break;
                    if (code != MyCamera.MV_E_NODATA) Check(code, "GetImageBuffer");
                    if (capture.ElapsedMilliseconds >= timeout) throw new TimeoutException("GetImageBuffer timed out.");
                }
                double waitMs = capture.Elapsed.TotalMilliseconds, convertMs;
                var frameInfo = frame.stFrameInfo;
                DateTimeOffset receivedAt = DateTimeOffset.Now;
                string? bayerRoute = null;
                try
                {
                    if (frame.pBufAddr == IntPtr.Zero || frameInfo.nWidth != width || frameInfo.nHeight != height || frameInfo.enPixelType != source
                        || frameInfo.nFrameLen < (uint)sourceLength || frameInfo.nLostPacket != 0 || frameInfo.nFrameNum == lastFrame)
                        throw new InvalidOperationException("Incomplete, repeated or unexpected MVS frame; sample excluded.");
                    var converting = Stopwatch.StartNew();
                    if (format.Channels == 1)
                    {
                        new ReadOnlySpan<byte>((void*)frame.pBufAddr, length).CopyTo(new Span<byte>((void*)output, length));
                    }
                    else if (tryCustomQ2 && rawExportPath == null && frameInfo.nFrameLen == (uint)sourceLength
                        && HikBayerConversion.CanAccelerate(source, width, height)
                        && HikBayerConversion.TryAccelerate(new ReadOnlySpan<ushort>((void*)frame.pBufAddr, sourceLength / sizeof(ushort)),
                            new Span<ushort>((void*)output, length / sizeof(ushort)), width, height))
                    {
                        bayerRoute = HikBayerConversion.AcceleratedRoute;
                    }
                    else
                    {
                        var conversion = new MyCamera.MV_CC_PIXEL_CONVERT_PARAM_EX
                        {
                            nWidth = width, nHeight = height, enSrcPixelType = source,
                            pSrcData = frame.pBufAddr, nSrcDataLen = frameInfo.nFrameLen,
                            enDstPixelType = PixelType.PixelType_Gvsp_RGB16_Packed,
                            pDstBuffer = output, nDstBufferSize = (uint)length
                        };
                        if (format.ExpandedBayerFormat is { } expandedType)
                        {
                            if (frameInfo.nFrameLen != (uint)sourceLength)
                                throw new InvalidOperationException("Unexpected Bayer12 payload layout; sample excluded.");
                            int sampleCount = sourceLength / sizeof(ushort);
                            ExpandBayer12To16(new ReadOnlySpan<ushort>((void*)frame.pBufAddr, sampleCount),
                                new Span<ushort>((void*)expandedBayer, sampleCount));
                            conversion.enSrcPixelType = expandedType;
                            conversion.pSrcData = expandedBayer;
                            conversion.nSrcDataLen = (uint)sourceLength;
                        }
                        Check(camera.MV_CC_ConvertPixelTypeEx_NET(ref conversion), "ConvertPixelTypeEx");
                        if (conversion.nDstLen != length) throw new InvalidOperationException("Unexpected RGB48 output length.");
                        bayerRoute = $"MVS-{sdkQuality}";
                    }
                    convertMs = converting.Elapsed.TotalMilliseconds;
                    lastFrame = frameInfo.nFrameNum;
                    if (rawExportPath != null)
                    {
                        // Export only on explicit request; ordinary captures add no copy or retained frame.
                        // Pause timing, keep ownership until writing ends, then return the SDK buffer normally.
                        capture.Stop();
                        double exportCpu = ThreadCpuMilliseconds();
                        var exporting = Stopwatch.StartNew();
                        ReadOnlySpan<byte> sdkRgb16 = format.Channels == 3 ? new ReadOnlySpan<byte>((void*)output, length) : default;
                        HikRawFrameExport.Save(rawExportPath, frame.pBufAddr, checked((int)frameInfo.nFrameLen), format.RawFileName, new
                        {
                            RawFile = format.RawFileName, ReceivedAt = receivedAt,
                            CameraSerial = device.Serial, CameraModel = device.Model, device.Transport,
                            Run = run, Index = i, FrameId = lastFrame.Value, Width = width, Height = height,
                            PixelFormat = source.ToString(), PixelFormatCode = $"0x{(uint)source:X8}",
                            format.BayerPattern, format.SourceBits, StorageBits = 16, Channels = 1, ByteOrder = "little-endian", HeaderBytes = 0,
                            SdkInputPixelFormat = (format.ExpandedBayerFormat ?? source).ToString(),
                            SdkInputLeftShift = 16 - format.SourceBits,
                            ImageBytes = sourceLength, PayloadBytes = frameInfo.nFrameLen,
                            RowStrideBytes = frameInfo.nFrameLen == (uint)sourceLength ? (long?)width * 2 : null,
                            OffsetX = frameInfo.nOffsetX, OffsetY = frameInfo.nOffsetY, UnparsedChunks = frameInfo.nUnparsedChunkNum,
                            ExposureUs = actualExposure, Gain = actualGain, BayerQuality = sdkQuality, RequestedBayerQuality = settings.BayerQuality,
                            SdkVersion = $"0x{MyCamera.MV_CC_GetSDKVersion_NET():X8}", CameraSettings = cameraSettings,
                            LayoutNote = "Exact SDK source payload, before output conversion/copy; no calibration, flip or normalization. If RowStrideBytes is null, inspect payload/chunk layout before decoding."
                        }, sdkRgb16, cancellation);
                        log.Report(FormattableString.Invariant($"[HikRawExport] Run={run} Index={i} FrameId={lastFrame} Path={rawExportPath} PayloadBytes={frameInfo.nFrameLen} ExportMs={exporting.Elapsed.TotalMilliseconds:F3} (excluded from capture timing)"));
                        cpu += ThreadCpuMilliseconds() - exportCpu;
                        capture.Start();
                    }
                }
                finally { Check(camera.MV_CC_FreeImageBuffer_NET(ref frame), "FreeImageBuffer"); }
                double captureMs = capture.Elapsed.TotalMilliseconds;
                double cpuMs = ThreadCpuMilliseconds() - cpu;
                if (roiPhase != null)
                    log.Report(FormattableString.Invariant($"[HikHardwareROI] Phase={roiPhase} Index={i} FrameId={lastFrame} PixelFormat={frameInfo.enPixelType} FrameOffsetX={frameInfo.nOffsetX} FrameOffsetY={frameInfo.nOffsetY} PayloadBytes={frameInfo.nFrameLen}"));
                samples.Report(new(run, i, setupMs, captureMs, waitMs, convertMs, cpuMs, lastFrame!.Value, width, height,
                    actualExposure, actualGain, format.Channels, rawExportPath, roiPhase, bayerRoute));
            }

            void CaptureHardwareRoi()
            {
                CameraRegion original = ReadRegion();
                if (original.Width != baselineWidth || original.Height != baselineHeight)
                    throw new InvalidOperationException("Camera dimensions changed after opening the capture session.");

                const uint maximumRoiSide = 2048;
                bool halve = original.Width <= maximumRoiSide && original.Height <= maximumRoiSide;
                long? widthPhase = color ? original.Width : null;
                long? heightPhase = color ? original.Height : null;
                uint roiWidth = checked((uint)AlignRoiNodeValue(ReadRoiLimits("Width", "Before"), 1, Math.Min(original.Width, maximumRoiSide),
                    halve ? original.Width / 2 : maximumRoiSide, widthPhase));
                uint roiHeight = checked((uint)AlignRoiNodeValue(ReadRoiLimits("Height", "Before"), 1, Math.Min(original.Height, maximumRoiSide),
                    halve ? original.Height / 2 : maximumRoiSide, heightPhase));
                if (roiWidth == original.Width && roiHeight == original.Height)
                    throw new InvalidOperationException("The camera does not expose a smaller centered ROI with its current geometry.");

                CameraRegion current = original;
                LogRegion("Before", current);
                CompareHardwareRoi(phase => Capture(current.Width, current.Height, roiPhase: phase), Apply, Restore, cancellation);

                void Apply()
                {
                    var switchTime = Stopwatch.StartNew();
                    StopForRoi();
                    SetRoiSize(roiWidth, roiHeight);
                    // The camera's maximum offsets depend on the new dimensions.
                    long x = AlignRoiNodeValue(ReadRoiLimits("OffsetX", "RoiSize"), original.X, original.X + original.Width - roiWidth,
                        original.X + (original.Width - roiWidth) / 2, color ? original.X : null);
                    long y = AlignRoiNodeValue(ReadRoiLimits("OffsetY", "RoiSize"), original.Y, original.Y + original.Height - roiHeight,
                        original.Y + (original.Height - roiHeight) / 2, color ? original.Y : null);
                    FinishRoiSwitch("Roi", new(x, y, roiWidth, roiHeight), switchTime);
                }

                void Restore()
                {
                    var switchTime = Stopwatch.StartNew();
                    StopForRoi();
                    SetRoiSize(original.Width, original.Height);
                    FinishRoiSwitch("Restored", original, switchTime);
                }

                void FinishRoiSwitch(string phase, CameraRegion requested, Stopwatch switchTime)
                {
                    SetIntNode("OffsetX", requested.X);
                    SetIntNode("OffsetY", requested.Y);
                    var actual = ReadRegion();
                    if (actual != requested) throw new InvalidOperationException($"Camera ROI readback differs. Requested {requested}, read {actual}.");
                    VerifyEnum("PixelFormat", (uint)source);
                    Check(camera.MV_CC_StartGrabbing_NET(), "StartGrabbing after changing hardware ROI");
                    grabbing = true;
                    lastFrame = null;
                    current = actual;
                    LogRegion(phase, current, switchTime.Elapsed.TotalMilliseconds);
                }
            }

            CameraRegion ReadRegion()
                => new(GetInt(camera, "OffsetX"), GetInt(camera, "OffsetY"), checked((uint)GetInt(camera, "Width")), checked((uint)GetInt(camera, "Height")));

            MyCamera.MVCC_INTVALUE_EX ReadRoiLimits(string name, string phase)
            {
                var node = ReadIntNode(camera, name);
                log.Report(FormattableString.Invariant($"[HikHardwareROI] Phase={phase} Node={name} Current={node.nCurValue} Min={node.nMin} Max={node.nMax} Increment={node.nInc}"));
                return node;
            }

            void StopForRoi()
            {
                if (!grabbing) return;
                Check(camera.MV_CC_StopGrabbing_NET(), "StopGrabbing before changing hardware ROI");
                grabbing = false;
            }

            void SetRoiSize(uint width, uint height)
            {
                // Move the offsets out of the way before expanding either dimension.
                SetIntNode("OffsetX", ReadIntNode(camera, "OffsetX").nMin);
                SetIntNode("OffsetY", ReadIntNode(camera, "OffsetY").nMin);
                SetIntNode("Width", width);
                SetIntNode("Height", height);
            }

            void SetIntNode(string name, long value)
            {
                if (GetInt(camera, name) != value) Check(camera.MV_CC_SetIntValueEx_NET(name, value), $"Set {name}");
            }

            void LogRegion(string phase, CameraRegion region, double? switchMs = null)
            {
                MyCamera.MVCC_INTVALUE_EX payload = new();
                int code = camera.MV_CC_GetIntValueEx_NET("PayloadSize", ref payload);
                string bytes = code == MyCamera.MV_OK ? payload.nCurValue.ToString(CultureInfo.InvariantCulture) : $"N/A(0x{code:X8})";
                string timing = switchMs is double duration ? FormattableString.Invariant($" SwitchMs={duration:F3}") : string.Empty;
                log.Report(FormattableString.Invariant($"[HikHardwareROI] Phase={phase} X={region.X} Y={region.Y} Width={region.Width} Height={region.Height} PayloadSize={bytes}{timing}"));
            }
        }
        catch (Exception ex)
        {
            log.Report($"Capture: {ex.Message}");
            captureFailure = ex;
        }
        finally
        {
            // Continue closing even if a disconnected device cannot restore a volatile node.
            if (grabbing) Cleanup("StopGrabbing", () => Check(camera.MV_CC_StopGrabbing_NET(), "StopGrabbing"));
            while (restore.TryPop(out var entry)) Cleanup(entry.Name, entry.Restore);
            if (output != IntPtr.Zero) Marshal.FreeHGlobal(output);
            if (expandedBayer != IntPtr.Zero) Marshal.FreeHGlobal(expandedBayer);
            if (opened) Cleanup("CloseDevice", () => Check(camera.MV_CC_CloseDevice_NET(), "CloseDevice"));
            Cleanup("DestroyDevice", () => Check(camera.MV_CC_DestroyDevice_NET(), "DestroyDevice"));
        }
        if (cleanupErrors.Count > 0)
        {
            if (captureFailure != null) cleanupErrors.Insert(0, captureFailure);
            throw new AggregateException("Camera cleanup failed. See the diagnostic report.", cleanupErrors);
        }
        if (captureFailure != null) ExceptionDispatchInfo.Capture(captureFailure).Throw();

        void Cleanup(string name, Action action)
        {
            try { action(); }
            catch (Exception ex)
            {
                string message = $"Cleanup {name}: {ex.Message}";
                cleanupErrors.Add(ex);
                log.Report(message);
            }
        }
        MyCamera.MVCC_ENUMVALUE ReadEnum(string key)
        {
            MyCamera.MVCC_ENUMVALUE value = new();
            Check(camera.MV_CC_GetEnumValue_NET(key, ref value), $"Get {key}");
            return value;
        }
        void SetEnum(string key, uint value, bool saveOriginal = true)
        {
            uint previous = ReadEnum(key).nCurValue;
            if (previous == value) return;
            if (saveOriginal) restore.Push((key, () => Check(camera.MV_CC_SetEnumValue_NET(key, previous), $"Restore {key}")));
            Check(camera.MV_CC_SetEnumValue_NET(key, value), $"Set {key}");
            VerifyEnum(key, value);
        }
        void VerifyEnum(string key, uint requested)
        {
            uint actual = ReadEnum(key).nCurValue;
            if (actual != requested) throw new InvalidOperationException($"{key}: requested={requested}, actual={actual}");
        }
        bool PrepareColorAdc16(MyCamera.MVCC_ENUMVALUE adc, int code, uint originalPixel)
        {
            if (IsAdcUnavailable(code))
            {
                log.Report($"{AdcBitDepth}: unavailable (0x{code:X8}); using the current pixel formats.");
                return false;
            }
            Check(code, $"Get {AdcBitDepth}");
            uint? target = SelectAdc16(adc, value =>
            {
                MyCamera.MVCC_ENUMENTRY entry = new() { nValue = value };
                int result = camera.MV_CC_GetEnumEntrySymbolic_NET(AdcBitDepth, ref entry);
                return (result, result == MyCamera.MV_OK ? Encoding.ASCII.GetString(entry.chSymbolic).TrimEnd('\0') : null);
            });
            if (target == null || target == adc.nCurValue)
            {
                log.Report(target == null ? $"{Adc16Symbol}: unavailable; using the current pixel formats." : $"{Adc16Symbol}: already selected.");
                return false;
            }

            // Changing ADC can change PixelFormat before we explicitly set it.
            restore.Push(($"{AdcBitDepth} and PixelFormat", () => RestoreColorFormat(adc.nCurValue, originalPixel)));
            code = camera.MV_CC_SetEnumValue_NET(AdcBitDepth, target.Value);
            if (IsAdcUnavailable(code))
            {
                VerifyEnum(AdcBitDepth, adc.nCurValue);
                log.Report($"{Adc16Symbol}: write unavailable (0x{code:X8}); using the current pixel formats.");
                return true;
            }
            Check(code, $"Set {AdcBitDepth}");
            VerifyEnum(AdcBitDepth, target.Value);
            log.Report($"{AdcBitDepth}: {Adc16Symbol} selected and verified.");
            return true;
        }
        void RestoreColorFormat(uint originalAdc, uint originalPixel)
        {
            Exception? pixelError = null;
            try { SetEnum("PixelFormat", originalPixel, saveOriginal: false); }
            catch (InvalidOperationException ex) { pixelError = ex; }
            // The prior ADC mode can also change which formats are writable.
            try
            {
                SetEnum(AdcBitDepth, originalAdc, saveOriginal: false);
                SetEnum("PixelFormat", originalPixel, saveOriginal: false);
            }
            catch (InvalidOperationException ex) when (pixelError != null)
            {
                throw new AggregateException(pixelError, ex);
            }
        }
        void ConfigureSoftwareTrigger()
        {
            MyCamera.MVCC_ENUMVALUE selectors = new();
            Check(camera.MV_CC_GetEnumValue_NET("TriggerSelector", ref selectors), "Get TriggerSelector");
            if (selectors.nSupportedNum == 0 || selectors.nSupportValue == null || selectors.nSupportedNum > selectors.nSupportValue.Length)
                throw new InvalidOperationException("MVS returned invalid trigger selectors.");
            uint[] supported = selectors.nSupportValue.Take((int)selectors.nSupportedNum).ToArray();
            // GenICam selector values: FrameStart=0, FrameBurstStart=6.
            uint target = selectors.nCurValue;
            if ((target != 0 && target != 6) || !supported.Contains(target))
            {
                if (supported.Contains(0u)) target = 0;
                else if (supported.Contains(6u)) target = 6;
                else throw new InvalidOperationException("MVS camera has no supported frame trigger selector.");
            }
            // Match production: one software trigger produces one frame, regardless of saved device settings.
            foreach (uint selector in supported)
            {
                SetEnum("TriggerSelector", selector);
                SetEnum("TriggerMode", 0);
            }
            SetEnum("AcquisitionMode", 2);
            SetEnum("TriggerSelector", target);
            MyCamera.MVCC_INTVALUE_EX burst = new();
            int burstCode = camera.MV_CC_GetIntValueEx_NET("AcquisitionBurstFrameCount", ref burst);
            if (burstCode == MyCamera.MV_OK)
            {
                if (burst.nCurValue != 1)
                {
                    long previous = burst.nCurValue;
                    restore.Push(("AcquisitionBurstFrameCount", () => Check(camera.MV_CC_SetIntValueEx_NET("AcquisitionBurstFrameCount", previous), "Restore AcquisitionBurstFrameCount")));
                    Check(camera.MV_CC_SetIntValueEx_NET("AcquisitionBurstFrameCount", 1), "Set AcquisitionBurstFrameCount");
                }
                if (GetInt(camera, "AcquisitionBurstFrameCount") != 1)
                    throw new InvalidOperationException("MVS AcquisitionBurstFrameCount readback is not one.");
            }
            else if (target == 6 || (burstCode != MyCamera.MV_E_SUPPORT && burstCode != MyCamera.MV_E_GC_GENERIC))
                Check(burstCode, "Get AcquisitionBurstFrameCount");
            SetEnum("TriggerSource", 7);
            SetEnum("TriggerMode", 1);
            log.Report("Software trigger configured for this session; one frame per manual capture; original settings restored on close.");
        }
        void SetFloat(string key, float value)
        {
            MyCamera.MVCC_FLOATVALUE old = new();
            Check(camera.MV_CC_GetFloatValue_NET(key, ref old), $"Get {key}");
            Check(camera.MV_CC_SetFloatValue_NET(key, value), $"Set {key}");
            float previous = old.fCurValue;
            restore.Push((key, () => Check(camera.MV_CC_SetFloatValue_NET(key, previous), $"Restore {key}")));
        }
    }

    private static string LogCameraNodes(MyCamera camera, IProgress<string> log, string phase)
    {
        var values = new List<string>();
        foreach (string name in new[] { "Width", "Height", "OffsetX", "OffsetY", "PayloadSize", "DeviceLinkSpeed", "DeviceLinkCurrentThroughput", "GevSCPSPacketSize", "AcquisitionBurstFrameCount" })
        {
            MyCamera.MVCC_INTVALUE_EX value = new();
            int code = camera.MV_CC_GetIntValueEx_NET(name, ref value);
            values.Add($"{name}={(code == 0 ? value.nCurValue.ToString(CultureInfo.InvariantCulture) : $"N/A(0x{code:X8})")}");
        }
        foreach (string name in new[] { "ExposureTime", "Gain", "ResultingFrameRate", "AcquisitionFrameRate", "Gamma", "BlackLevel", "BalanceRatio" })
        {
            MyCamera.MVCC_FLOATVALUE value = new();
            int code = camera.MV_CC_GetFloatValue_NET(name, ref value);
            values.Add($"{name}={(code == 0 ? value.fCurValue.ToString(CultureInfo.InvariantCulture) : $"N/A(0x{code:X8})")}");
        }
        foreach (string name in new[] { "PixelFormat", "ADCBitDepth", "BalanceWhiteAuto", "BalanceRatioSelector", "ExposureAuto", "GainAuto", "AcquisitionMode", "TriggerSelector", "TriggerMode", "TriggerSource" })
        {
            MyCamera.MVCC_ENUMVALUE value = new();
            int code = camera.MV_CC_GetEnumValue_NET(name, ref value);
            var entry = new MyCamera.MVCC_ENUMENTRY { nValue = value.nCurValue };
            string symbolic = code == 0 && camera.MV_CC_GetEnumEntrySymbolic_NET(name, ref entry) == 0
                ? Encoding.ASCII.GetString(entry.chSymbolic).TrimEnd('\0') : $"0x{value.nCurValue:X8}";
            values.Add($"{name}={(code == 0 ? symbolic : $"N/A(0x{code:X8})")}");
        }
        foreach (string name in new[] { "AcquisitionFrameRateEnable", "GammaEnable", "ReverseX", "ReverseY" })
        {
            bool value = false;
            int code = camera.MV_CC_GetBoolValue_NET(name, ref value);
            values.Add($"{name}={(code == 0 ? value.ToString() : $"N/A(0x{code:X8})")}");
        }
        string settings = string.Join("; ", values);
        log.Report($"{phase}: {settings}");
        return settings;
    }

    private static long GetInt(MyCamera camera, string key) => ReadIntNode(camera, key).nCurValue;

    private static MyCamera.MVCC_INTVALUE_EX ReadIntNode(MyCamera camera, string key)
    {
        MyCamera.MVCC_INTVALUE_EX value = new();
        Check(camera.MV_CC_GetIntValueEx_NET(key, ref value), $"Get {key}");
        return value;
    }

    internal static long AlignRoiNodeValue(MyCamera.MVCC_INTVALUE_EX node, long lower, long upper, long preferred, long? phaseReference = null)
    {
        long firstValue = node.nMin;
        long step = node.nInc;
        if (firstValue < 0 || node.nMax < firstValue || step <= 0)
            throw new InvalidOperationException("MVS returned an invalid ROI node range or increment.");

        if (phaseReference is long reference)
        {
            if ((firstValue & 1) != (reference & 1))
            {
                if ((step & 1) == 0) throw new InvalidOperationException("The ROI node cannot preserve the Bayer phase.");
                firstValue = checked(firstValue + step);
            }
            if ((step & 1) != 0) step = checked(step * 2);
        }

        lower = Math.Max(lower, firstValue);
        upper = Math.Min(upper, node.nMax);
        if (lower > upper) throw new InvalidOperationException("No valid setting for the requested ROI node range.");
        long firstIndex = Math.DivRem(lower - firstValue, step, out long remainder) + (remainder == 0 ? 0 : 1);
        long lastIndex = (upper - firstValue) / step;
        if (firstIndex > lastIndex) throw new InvalidOperationException("The requested ROI does not fit the camera increments.");

        long nearest = Math.DivRem(Math.Clamp(preferred, lower, upper) - firstValue, step, out remainder);
        if (remainder > step - remainder) nearest++;
        return firstValue + Math.Clamp(nearest, firstIndex, lastIndex) * step;
    }

    internal static void CompareHardwareRoi(Action<string> capture, Action applyRoi, Action restoreRoi, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        capture("Before");
        cancellation.ThrowIfCancellationRequested();
        Exception? failure = null, restoreFailure = null;
        try
        {
            applyRoi();
            for (int i = 0; i < 3; i++)
            {
                cancellation.ThrowIfCancellationRequested();
                capture("Roi");
            }
        }
        catch (Exception error)
        {
            failure = error;
        }
        finally
        {
            try { restoreRoi(); }
            catch (Exception error) { restoreFailure = error; }
        }
        if (restoreFailure != null)
        {
            if (failure != null) throw new AggregateException("The capture comparison failed and the original camera ROI could not be restored.", failure, restoreFailure);
            throw new InvalidOperationException("The original camera ROI could not be restored.", restoreFailure);
        }
        if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
        cancellation.ThrowIfCancellationRequested();
        capture("Restored");
    }

    private static float SetAndVerifyFloat(MyCamera camera, string key, float requested, float tolerance, CancellationToken cancellation)
    {
        Check(camera.MV_CC_SetFloatValue_NET(key, requested), $"Set {key}");
        var wait = Stopwatch.StartNew();
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            MyCamera.MVCC_FLOATVALUE actual = new();
            Check(camera.MV_CC_GetFloatValue_NET(key, ref actual), $"Read back {key}");
            if (Math.Abs(actual.fCurValue - requested) <= tolerance) return actual.fCurValue;
            if (wait.ElapsedMilliseconds >= 2000)
                throw new TimeoutException($"{key}: requested={requested}, actual={actual.fCurValue}");
            Thread.Sleep(1);
        }
    }

    internal static HikTestFrameFormat SelectFormat(MyCamera.MVCC_ENUMVALUE pixel, uint? pixelBeforeAdc = null)
    {
        if (pixel.nSupportValue == null || pixel.nSupportedNum > pixel.nSupportValue.Length)
            throw new InvalidOperationException("MVS returned invalid pixel formats.");
        var formats = pixel.nSupportValue.Take((int)pixel.nSupportedNum).Select(v => (PixelType)v).ToArray();
        var current = (PixelType)pixel.nCurValue;
        uint initial = pixelBeforeAdc ?? pixel.nCurValue;
        string currentFormat = current.ToString();
        if (IsMonoFormat(initial))
        {
            return new(PixelType.PixelType_Gvsp_Mono16, 1);
        }
        var bayerFormats = new (PixelType Native, PixelType Fallback)[]
        {
            (PixelType.PixelType_Gvsp_BayerGR16, PixelType.PixelType_Gvsp_BayerGR12),
            (PixelType.PixelType_Gvsp_BayerRG16, PixelType.PixelType_Gvsp_BayerRG12),
            (PixelType.PixelType_Gvsp_BayerGB16, PixelType.PixelType_Gvsp_BayerGB12),
            (PixelType.PixelType_Gvsp_BayerBG16, PixelType.PixelType_Gvsp_BayerBG12)
        };
        // An ADC write can implicitly change PixelFormat. Retain a known Bayer phase if
        // the new current format no longer identifies it, using the fresh capability list.
        string phaseFormat = currentFormat.StartsWith("PixelType_Gvsp_Bayer", StringComparison.Ordinal)
            ? currentFormat : ((PixelType)initial).ToString();
        foreach (var (native, fallback) in bayerFormats)
        {
            if (!phaseFormat.StartsWith(native.ToString()[..^2], StringComparison.Ordinal)) continue;
            if (current != native && !formats.Contains(native) && (current == fallback || formats.Contains(fallback)))
                return new(fallback, 3, native);
            // When no advertised fallback is available, let the verified SDK write decide.
            return new(native, 3);
        }
        var bayer16 = bayerFormats.Where(format => formats.Contains(format.Native)).ToArray();
        if (bayer16.Length == 1) return new(bayer16[0].Native, 3);
        if (bayer16.Length == 0)
        {
            var bayer12 = bayerFormats.Where(format => formats.Contains(format.Fallback)).ToArray();
            if (bayer12.Length == 1) return new(bayer12[0].Fallback, 3, bayer12[0].Native);
        }
        throw new InvalidOperationException(EngineLocalization.Get("HikTest_Bayer16Required"));
    }

    internal static uint? SelectAdc16(MyCamera.MVCC_ENUMVALUE adc, Func<uint, (int Code, string? Symbolic)> readSymbolic)
    {
        uint[] supported = adc.nSupportValue ?? [];
        if (adc.nSupportedNum > supported.Length)
            throw new InvalidOperationException("MVS returned invalid ADC bit depths.");
        if (IsAdc16(adc.nCurValue)) return adc.nCurValue;
        for (int i = 0; i < adc.nSupportedNum; i++)
        {
            uint candidate = supported[i];
            if (candidate != adc.nCurValue && IsAdc16(candidate)) return candidate;
        }
        return null;

        bool IsAdc16(uint value)
        {
            var (code, symbolic) = readSymbolic(value);
            if (IsAdcUnavailable(code)) return false;
            Check(code, $"Get {AdcBitDepth} symbolic entry {value}");
            return string.Equals(symbolic, Adc16Symbol, StringComparison.Ordinal);
        }
    }

    private static bool IsAdcUnavailable(int code) => code is MyCamera.MV_E_SUPPORT or MyCamera.MV_E_GC_ACCESS or NodeNotFound;

    private static bool IsMonoFormat(uint value) => ((PixelType)value).ToString().StartsWith("PixelType_Gvsp_Mono", StringComparison.Ordinal);

    internal static void ExpandBayer12To16(ReadOnlySpan<ushort> source, Span<ushort> destination)
    {
        if (source.Length != destination.Length) throw new ArgumentException("Bayer12 and Bayer16 buffers must have the same sample count.");
        for (int i = 0; i < source.Length; i++) destination[i] = (ushort)((source[i] & 0x0FFF) << 4);
    }

    internal static int OutputLength(uint width, uint height, uint channels)
    {
        if (width == 0 || height == 0) throw new InvalidOperationException("Empty image dimensions.");
        if (channels is not (1 or 3)) throw new ArgumentOutOfRangeException(nameof(channels));
        return checked((int)(checked((long)width * height * channels * 2)));
    }

    private static void EnsureSdk()
    {
        lock (enumerationLock)
        {
            if (sdkInitialized) return;
            if (!Environment.Is64BitProcess) throw new InvalidOperationException("MVS capture test requires x64.");
            // MVS also serves native cvCamera sessions. Keep its process-wide runtime alive when this window closes.
            Check(MyCamera.MV_CC_Initialize_NET(), "Initialize MVS SDK");
            sdkInitialized = true;
        }
    }

    private static void Check(int code, string operation)
    {
        if (code != 0) throw new InvalidOperationException($"{operation}: 0x{code:X8}");
    }

    private static double ThreadCpuMilliseconds()
    {
        return GetThreadTimes(GetCurrentThread(), out _, out _, out long kernel, out long user) ? (kernel + user) / 10000d : double.NaN;
    }
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentThread();
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetThreadTimes(IntPtr thread, out long creation, out long exit, out long kernel, out long user);
}
