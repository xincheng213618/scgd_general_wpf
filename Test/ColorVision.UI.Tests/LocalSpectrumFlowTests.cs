using ColorVision.Engine.Services.Devices.Spectrum.Configs;
using ColorVision.Engine.Services.Devices.Spectrum.Local;
using cvColorVision;
using FlowEngineLib;
using FlowEngineLib.Base;
using FlowEngineLib.Node.Spectrum;
using System.IO;
using System.Text;

namespace ColorVision.UI.Tests;

public sealed class LocalSpectrumFlowTests
{
    [Fact]
    public void StandaloneIntegrationSearchUsesTheOpenSessionWithoutDarkOrMeasurement()
    {
        var native = new CancelableDarkNative();
        using var session = new LocalSpectrumSession(native, adaptiveDarkStore: new(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))));
        var config = new ConfigSpectrum { SN = "Synthetic", BeginIntegralTime = 12.5f, IsShutterEnable = false };
        Assert.Throws<InvalidOperationException>(() => session.CalculateIntegrationTime(config, CancellationToken.None));
        session.Open(config);
        Assert.Equal(42.25f, session.CalculateIntegrationTime(config, CancellationToken.None));
        Assert.Equal(12.5f, config.BeginIntegralTime);
        Assert.Equal(0, native.DarkCalls);
        Assert.False(native.Measured);

        using var stop = new CancellationTokenSource();
        native.AfterSearch = stop.Cancel;
        Assert.Throws<OperationCanceledException>(() => session.CalculateIntegrationTime(config, stop.Token));
        native.AfterSearch = null;
        native.SearchResult = float.NaN;
        Assert.Throws<InvalidOperationException>(() => session.CalculateIntegrationTime(config, CancellationToken.None));
    }

    [Fact]
    public void CanceledDarkCalibrationDoesNotStartOrReplaceThePreviousDarkData()
    {
        var native = new CancelableDarkNative();
        string darkDirectory = Path.Combine(Path.GetTempPath(), $"spectrum-flow-{Guid.NewGuid():N}");
        using var session = new LocalSpectrumSession(native, adaptiveDarkStore: new(darkDirectory));
        var config = new ConfigSpectrum { SN = "Synthetic", IsShutterEnable = false };
        var parameters = new LocalSpectrumParameters();
        session.Open(config);
        session.Dark(parameters, config);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Assert.Throws<OperationCanceledException>(() => session.Dark(parameters, config, cancellationToken: canceled.Token));
        Assert.Equal(1, native.DarkCalls);

        using var inFlight = new CancellationTokenSource();
        native.AfterDark = inFlight.Cancel;
        Assert.Throws<OperationCanceledException>(() => session.Dark(parameters, config, cancellationToken: inFlight.Token));
        Assert.Equal(2, native.DarkCalls);
        // Observe what reaches the next light capture, including sample-count validation.
        config.WavelengthFile = Path.GetTempFileName();
        config.MaguideFile = Path.GetTempFileName();
        try
        {
            using (var wave = new BinaryWriter(File.Create(config.WavelengthFile)))
            {
                wave.Write(24UL);
                wave.Write(380d);
                wave.Write(780d);
            }
            using (var magnitude = new BinaryWriter(File.Create(config.MaguideFile)))
            {
                magnitude.Write(56UL);
                magnitude.Write(4f);
                magnitude.Write(683);
                magnitude.Write(2UL);
                magnitude.Write(380d);
                magnitude.Write(780d);
                magnitude.Write(1d);
                magnitude.Write(1d);
            }
            session.Capture(parameters, config);
            Assert.Equal(1, native.AppliedDark);
            Assert.Equal(2, native.DarkCalls);
            session.Close();
            session.Open(config);
            session.Capture(parameters, config);
            Assert.Equal(1, native.AppliedDark);
        }
        finally
        {
            File.Delete(config.WavelengthFile);
            File.Delete(config.MaguideFile);
            foreach (string file in Directory.EnumerateFiles(darkDirectory)) File.Delete(file);
            Directory.Delete(darkDirectory);
        }
    }

    // Keep the historical SMU mA request contract separate from the native EQE A input.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LegacyEqeUsesUpstreamOrCustomVIAndConvertsCurrentExactlyOnce(bool custom)
    {
        StaTest.Run(() =>
        {
            var action = new CVStartCFC();
            using var resources = action.RuntimeResources;
            var upstream = new SMUResultData(SMUChannelType.B, 4.5, 25, 123, 200);
            action.Data["SMUResult"] = upstream;
            var node = new EqeProbe();
            node.Create();
            node.IsCustomVI = custom;
            node.Voltage = 3.25f;
            node.Current = 12.5f;
            var data = node.Build(action);
            Assert.Equal(custom ? 3.25 : 4.5, data.SMUData.V);
            Assert.Equal(custom ? 12.5 : 25, data.SMUData.I);
            var parameters = LocalSpectrumFlowExecution.ReadLegacyParameters(new CVMQTTRequest("sp", "sp", "EQE.GetData", "eqe", data, "", 1));
            parameters.Validate();
            Assert.True(parameters.Eqe);
            Assert.Equal(custom ? 3.25f : 4.5f, parameters.Voltage);
            Assert.Equal(custom ? .0125 : .025, parameters.Current);
            Assert.Equal(123, parameters.SMUData!.MasterId);
            Assert.Equal(25, upstream.I);
            Assert.Equal(4.5, upstream.V);
            Assert.NotSame(upstream, parameters.SMUData);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LegacyEqeWithoutSourceRequiresExplicitCustomVI(bool custom)
    {
        StaTest.Run(() =>
        {
            var action = new CVStartCFC();
            using var resources = action.RuntimeResources;
            var node = new EqeProbe();
            node.Create();
            node.IsCustomVI = custom;
            node.Voltage = 5;
            node.Current = 10;
            var request = new CVMQTTRequest("sp", "sp", "EQE.GetData", "eqe", node.Build(action), "", 1);
            if (custom)
            {
                var parameters = LocalSpectrumFlowExecution.ReadLegacyParameters(request);
                parameters.Validate();
                Assert.Equal(.01, parameters.Current);
                Assert.Equal(0, parameters.SMUData!.MasterId);
            }
            else Assert.Contains("上游源表", Assert.Throws<InvalidOperationException>(() => LocalSpectrumFlowExecution.ReadLegacyParameters(request)).Message);
        });
    }

    private sealed class EqeProbe : SpectrumEQENode
    {
        public override bool RequiresRemoteService => false;
        internal SpectrumEQEParamData Build(CVStartCFC action) => (SpectrumEQEParamData)getBaseEventData(action);
    }

    private sealed class CancelableDarkNative : ILocalSpectrumNative
    {
        public int DarkCalls { get; private set; }
        public float AppliedDark { get; private set; }
        public Action? AfterDark { get; set; }
        public Action? AfterSearch { get; set; }
        public float SearchResult { get; set; } = 42.25f;
        public bool Measured { get; private set; }

        public int CaptureRaw(IntPtr handle, float time, int average, float[] data, out int sampleCount)
        {
            data[0] = ++DarkCalls;
            sampleCount = DarkCalls == 1 ? 2 : 1;
            AfterDark?.Invoke();
            return 1;
        }

        public IntPtr Create(int type, Spectrometer.Emission_CallBack callback) => new(1);
        public int Init(IntPtr handle, int port, int baud, string? gaolitongUsbSerial) => 1;
        public int SerialNumber(IntPtr handle, StringBuilder serial) { serial.Append("Synthetic"); return 1; }
        public int Close(IntPtr handle) => 1;
        public int Release(IntPtr handle) => 1;
        public int LoadWavelength(IntPtr handle, string path) => 1;
        public int LoadMagnitude(IntPtr handle, string path) => 1;
        public int Configure(IntPtr handle, SetEmissionSP100Config config) => 1;
        public int ConfigureSmoothing(IntPtr handle, SpectrumSmoothingMethod method, int filterWidth) => 1;
        public int AutoTime(IntPtr handle, ref float time, ConfigSpectrum config, CancellationToken cancellationToken)
        {
            Assert.Equal(config.BeginIntegralTime, time);
            time = SearchResult;
            AfterSearch?.Invoke();
            return 1;
        }
        public LocalSpectrumCapture Capture(IntPtr handle, LocalSpectrumParameters parameters, GetDataConfig settings, float[] dark)
        {
            Measured = true;
            AppliedDark = dark[0];
            return new LocalSpectrumCapture();
        }
    }
}
