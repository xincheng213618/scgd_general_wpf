using ColorVision.Database;
using ColorVision.Engine.FlowProcessing;
using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.Engine.Services.Devices.Spectrum;
using ColorVision.Engine.Services.Devices.Spectrum.Configs;
using ColorVision.Engine.Services.Devices.Spectrum.Local;
using cvColorVision;
using FlowEngineLib;
using FlowEngineLib.Base;
using FlowEngineLib.End;
using FlowEngineLib.Node.Spectrum;
using FlowEngineLib.Start;
using ST.Library.UI.NodeContainer;
using ST.Library.UI.NodeEditor;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;

namespace ColorVision.UI.Tests;

public sealed class LocalSpectrumFlowTests
{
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PersistedFlowCannotUseADifferentDatabasesDevice(bool replacementDevice)
    {
        MySqlConnectedEndpoint original = new(_ => false, () => throw new InvalidOperationException("No DB access is needed during binding."));
        MySqlConnectedEndpoint replacement = new(_ => true, () => throw new InvalidOperationException("No DB access is needed during binding."));
        var action = new CVStartCFC("spectrum-ownership") { PersistResults = true };
        using var resources = action.RuntimeResources;
        new FlowMeasurementBatch(action.SerialNumber, 12, "offline-test", 0, original).Bind(resources);

        var device = (DeviceSpectrum)RuntimeHelpers.GetUninitializedObject(typeof(DeviceSpectrum));
        device.Config = new ConfigSpectrum { Code = "same-spectrum" };
        device.SysResourceModel = new() { Id = 18, Code = device.Config.Code };
        device.ResultDatabaseEndpoint = replacementDevice ? replacement : original;
        typeof(DeviceSpectrum).GetField("<SpectrumBackend>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(device, new SpectrumBackendState(true));
        using var execution = new LocalSpectrumFlowExecution(device, new LocalSpectrumParameters(), "GetData", true, 0, "node");
        if (replacementDevice) Assert.Contains("结果库不一致", Assert.Throws<InvalidOperationException>(() => execution.Bind(action)).Message);
        else execution.Bind(action);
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
            Assert.Equal(custom ? .0125f : .025f, parameters.Current);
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
                Assert.Equal(.01f, parameters.Current);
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SpectrumForwardingCompletesThroughLocalExecutionWithoutPublishing(bool fail)
    {
        StaTest.Run(() =>
        {
            var previousPredicate = FlowLocalExecution.CanExecuteLocally;
            var previousFactory = FlowLocalExecution.CreateForNode;
            try
            {
                FlowLocalExecution.CanExecuteLocally = node => node is SpectrumNode;
                int completed = 0, disposed = 0;
                FlowLocalExecution.CreateForNode = (_, request) =>
                {
                    var parameters = Assert.IsType<SpectrumParamData>(request.Data);
                    Assert.Equal(42, parameters.IntegralTime);
                    Assert.Equal(3, parameters.NumberOfAverage);
                    return new FakeExecution(fail, () => completed++, () => disposed++);
                };
                using var container = new CVNodeContainer();
                var start = new RuntimeTestStartNode();
                var spectrum = new SpectrumNode();
                var end = new CVEndNode();
                foreach (var node in new STNode[] { start, spectrum, end }) { node.Create(); container.Nodes.Add(node); }
                spectrum.Temp = 42;
                spectrum.AveNum = 3;
                Assert.Equal(ConnectionStatus.Connected, start.m_op_start.ConnectOption(spectrum.GetAllInputOptions()[0], false));
                Assert.Equal(ConnectionStatus.Connected, spectrum.GetAllOutputOptions()[0].ConnectOption(end.m_in_start, false));
                using var control = new FlowEngineControl(container, false, new FlowNodeManager()) { PersistResults = false };
                Assert.False(spectrum.RequiresRemoteService);
                var run = control.StartReadyRun(start.NodeName, "local-spectrum-no-db");
                var result = run.Completion.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
                Assert.Equal(fail ? FlowStatus.Failed : FlowStatus.Completed, result.Status);
                Assert.Equal(0, start.PublishCount);
                Assert.Equal(fail ? 0 : 1, completed);
                Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref disposed) == 1, TimeSpan.FromSeconds(5)));
            }
            finally { FlowLocalExecution.CanExecuteLocally = previousPredicate; FlowLocalExecution.CreateForNode = previousFactory; }
        });
    }

    [Fact]
    public void DisconnectedMqttStartAcceptsForwardedSpectrumAndRejectsRemoteSpectrum()
    {
        StaTest.Run(() =>
        {
            var previous = FlowLocalExecution.CanExecuteLocally;
            try
            {
                bool local = true;
                FlowLocalExecution.CanExecuteLocally = node => node is SpectrumNode && local;
                using var editor = new STNodeEditor();
                using var control = new FlowEngineControl(editor, false, new FlowNodeManager());
                var start = new OfflineStart { NodeName = "offline-spectrum" };
                var node = new SpectrumNode();
                var end = new CVEndNode();
                start.Create(); node.Create(); end.Create();
                editor.Nodes.Add(start); editor.Nodes.Add(node); editor.Nodes.Add(end);
                Assert.Equal(ConnectionStatus.Connected, start.m_op_start.ConnectOption(node.GetAllInputOptions()[0]));
                Assert.Equal(ConnectionStatus.Connected, node.GetAllOutputOptions()[0].ConnectOption(end.m_in_start));
                Assert.True(control.CanStartNode(start.NodeName));
                local = false;
                Assert.False(control.CanStartNode(start.NodeName));
            }
            finally { FlowLocalExecution.CanExecuteLocally = previous; }
        });
    }

    [Fact]
    public void LocalSpectrumNodeHasFlowPortsAndStoresDeviceAndParameters()
    {
        StaTest.Run(() =>
        {
            var node = new LocalSpectrumNode { DeviceCode = "LOCAL.SP", IntegralTime = 250, NumberOfAverage = 5, AutoConnect = false };
            node.Create();
            Assert.Single(node.GetAllInputOptions());
            Assert.Single(node.GetAllOutputOptions());
            string saved = System.Text.Encoding.UTF8.GetString(node.GetSaveData());
            Assert.Contains("LOCAL.SP", saved);
            Assert.Contains(nameof(LocalSpectrumNode.IntegralTime), saved);
            Assert.Contains(nameof(LocalSpectrumNode.AutoConnect), saved);
        });
    }

    private sealed class OfflineStart : MQTTStartNode
    {
        public override Task<bool> EnsureReadyAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
        public override void DoPublishStatus(string message) { }
    }
    private sealed class FakeExecution(bool fail, Action complete, Action dispose) : FlowLocalExecution
    {
        public override void Execute() { if (fail) throw new InvalidOperationException("synthetic native error"); }
        public override object Complete(CVStartCFC action) { Assert.False(action.PersistResults); complete(); return new { MasterId = 0, MasterResultType = 300 }; }
        public override void Dispose() => dispose();
    }

    private sealed class CancelableDarkNative : ILocalSpectrumNative
    {
        public int DarkCalls { get; private set; }
        public float AppliedDark { get; private set; }
        public Action? AfterDark { get; set; }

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
        public int AutoTime(IntPtr handle, ref float time, ConfigSpectrum config, CancellationToken cancellationToken) => throw new NotSupportedException();
        public LocalSpectrumCapture Capture(IntPtr handle, LocalSpectrumParameters parameters, GetDataConfig settings, float[] dark)
        {
            AppliedDark = dark[0];
            return new LocalSpectrumCapture();
        }
    }
}
