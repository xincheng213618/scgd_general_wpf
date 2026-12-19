using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.SMU;
using ColorVision.Engine.Services.Devices.SMU.Configs;
using ColorVision.Engine.Services.Devices.SMU.Local;
using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.Themes;
using cvColorVision;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ST.Library.UI.NodeEditor;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows;
using Channel = ColorVision.Engine.Services.Devices.SMU.Dao.SMUChannelType;
using FlowEngineLib;
using FlowEngineLib.Base;
using FlowEngineLib.End;
using ST.Library.UI.NodeContainer;
using SqlSugar;

namespace ColorVision.UI.Tests;

public sealed class LocalSmuAdvancedTests
{
    [Theory]
    [InlineData(true, 3.2, 100, 6, 0.1)]
    [InlineData(false, 350, 3.2, 1, 6)]
    public void Keithley2604BPulseSuggestionChangesRangesWithoutChangingTheRequestedOutput(bool voltageSource, double peak,
        double limit, double sourceRange, double measureRange)
    {
        var settings = new LocalSmuSettings { Waveform = SmuWaveform.Pulse, IsSourceV = voltageSource,
            SourceValue = peak, Limit = limit, FilterCount = 0, PulseWidth = 0.76, PulsePeriod = 16.67,
            PulseMeasureDelay = 0.3, Nplc = 0.01 };

        settings.ApplyKeithley2604BPulseSettings();

        Assert.Equal(sourceRange, settings.SourceRange);
        Assert.Equal(measureRange, settings.MeasureRange);
        Assert.Equal(peak, settings.SourceValue);
        Assert.Equal(limit, settings.Limit);
        Assert.Equal(0.76, settings.PulseWidth);
        Assert.Equal(16.67, settings.PulsePeriod);
        Assert.Equal(0.3, settings.PulseMeasureDelay);
        Assert.Equal(SmuAutoZero.Off, settings.AutoZero);
        Assert.Equal(1, settings.FilterCount);
        settings.Validate(Pss_Type.Keithley_2600, true);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PulseKeepsDualReadingsAndPersistsOnlyInstrumentTimestamps(bool timestampExportAvailable)
    {
        var native = new FakeNative { Timestamps = timestampExportAvailable ? [0, 0.01667, 0.03334] : null };
        await using var session = new LocalSmuSession(native);
        var settings = new LocalSmuSettings { Waveform = SmuWaveform.Pulse, Points = 3,
            PulseWidth = 0.76, PulsePeriod = 16.67, PulseMeasureDelay = 0.3,
            SourceRange = 6, MeasureRange = 0.01, AutoZero = SmuAutoZero.Off };
        var connection = Connection();
        await session.OpenAsync(connection);
        var result = await session.CaptureAdvancedAsync(connection, settings, true);

        Assert.True(native.TimestampsRequested);
        Assert.Equal(new double[] { 5, 5, 5 }, result.Voltages);
        Assert.Equal(new double[] { 10, 10, 10 }, result.Currents);
        var stored = LocalSmuResultService.CreateScan(result, "test");
        var history = new ColorVision.Engine.Services.Devices.SMU.Views.ViewResultSMU(stored);
        if (timestampExportAvailable)
            Assert.Equal(16.67, history.SMUDatas[1].RelativeTimestampMilliseconds!.Value, 9);
        else
            Assert.Null(history.SMUDatas[1].RelativeTimestampMilliseconds);
        Assert.Equal(timestampExportAvailable, JObject.Parse(stored.LocalDetails!).ContainsKey(nameof(LocalSmuDetails.RelativeTimestampsSeconds)));
    }

    // Protect the versioned native ABI and the existing mixed-unit storage boundary.
    [Fact]
    public async Task AdvancedResultsRetainNativeOhmsAndConvertCurrentExactlyOnce()
    {
        Assert.Equal(176, Marshal.SizeOf<SmuNativeSettings>());
        Assert.Equal(88, Marshal.OffsetOf<SmuNativeSettings>(nameof(SmuNativeSettings.SourceRange)).ToInt32());
        var native = new FakeNative();
        await using var session = new LocalSmuSession(native);
        var connection = Connection(); await session.OpenAsync(connection);
        var settings = new LocalSmuSettings { IsSourceV = false, SourceValue = 10, Limit = 5,
            Measurement = SmuMeasurement.Resistance, Sweep = SmuSweep.List, Values = "10,20,10", CloseOutput = false };
        var result = await session.CaptureAdvancedAsync(connection, settings, true);
        Assert.Equal(new[] { connection.Nplc }, native.AppliedNplc);
        Assert.Equal(new double[] { 10, 10, 10 }, result.Currents);
        Assert.Equal(new double?[] { 501, 502, null }, result.Details!.Resistance);
        var response = LocalSmuResultService.Response(result, 0);
        Assert.Equal(new double[] { .01, .01, .01 }, response["IList"]!.ToObject<double[]>());
        Assert.Equal(new double[] { .01, .02, .01 }, response["ScanList"]!.ToObject<double[]>());
        Assert.Equal(new double[] { .05, .05, .05 }, response["Power"]!.ToObject<double[]>());
        Assert.Equal(new double[] { .01, .01, .01 }, JsonConvert.DeserializeObject<double[]>(LocalSmuResultService.CreateScan(result,"test").IResult!));
        var restored = JsonConvert.DeserializeObject<LocalSmuDetails>(LocalSmuResultService.CreateScan(result,"test").LocalDetails!)!;
        Assert.Equal(settings.Measurement, restored.Settings.Measurement);
        Assert.Equal(result.Details.Resistance, restored.Resistance);
        var view=LocalSmuResultService.CreateView(result,"test",0);
        Assert.Equal(501,view.SMUDatas[0].Resistance);
        Assert.Null(view.SMUDatas[2].Resistance);
        Assert.Empty(native.ClosedChannels);
        var interop = SmuNativeSettings.From(settings,3);
        Assert.Equal(5,interop.Limit); Assert.Equal(0.01,interop.Nplc);
    }

    [Fact]
    public async Task SourceOnlyDoesNotProduceInventedMeasurementsOrResults()
    {
        var native = new FakeNative(); await using var session = new LocalSmuSession(native);
        var connection = Connection(); await session.OpenAsync(connection);
        var result = await session.CaptureAdvancedAsync(connection,new() { Operation=SmuOperation.SourceOnly,CloseOutput=false },true);
        Assert.False(result.HasMeasurements); Assert.Empty(result.Voltages);Assert.Empty(result.Currents);
        Assert.Equal(0,LocalSmuResultService.Save(result,"test", null));
        Assert.False(LocalSmuResultService.Response(result,0).Value<bool>("HasMeasurements"));
    }

    [Fact]
    public void LegacyDatabaseQueriesDoNotRequireNewColumns()
    {
        using var db=new SqlSugarClient(new ConnectionConfig { ConnectionString="Server=127.0.0.1;Database=offline;User ID=offline;Password=offline;",DbType=DbType.MySql,IsAutoCloseConnection=true });
        Assert.DoesNotContain("local_details",db.Queryable<ColorVision.Engine.Services.Devices.SMU.Dao.SMUResultModel>().ToSql().Key,StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("local_details",db.Queryable<ColorVision.Engine.Services.Devices.SMU.Dao.SmuScanModel>().ToSql().Key,StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("local_details",db.Insertable(new ColorVision.Engine.Services.Devices.SMU.Dao.SMUResultModel { LocalDetails="{}" }).ToSql().Key,StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("local_details",db.Insertable(new ColorVision.Engine.Services.Devices.SMU.Dao.SmuScanModel { LocalDetails="{}" }).ToSql().Key,StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AdvancedCancellationKeepsHandleUntilSdkReturnsAndCannotBypassFlowOwner()
    {
        var native=new FakeNative { Block=true };await using var session=new LocalSmuSession(native);
        var connection=Connection();await session.OpenAsync(connection);
        object owner=new(); using var lease=await session.AcquireFlowLeaseAsync(owner,()=>false);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>session.CaptureAdvancedAsync(connection,new(),true));
        lease.ConfigureChannel(Channel.A,true);
        using var cancellation=new CancellationTokenSource();
        var settings=new LocalSmuSettings { CloseOutput=false };
        var task=session.CaptureAdvancedAsync(connection,settings,true,cancellation.Token,owner);
        await native.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        settings.SourceValue=99;cancellation.Cancel();
        Assert.False(task.IsCompleted);Assert.Empty(native.ClosedChannels);Assert.Equal(0,native.Closes);
        native.Release.TrySetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>task);
        Assert.Equal(1,native.Source);Assert.Contains(Channel.A,native.ClosedChannels);Assert.Equal(1,native.Closes);
    }

    [Fact]
    public async Task InvalidModesAndOldDllAreRejectedBeforeMeasurement()
    {
        var native=new FakeNative { Family=0 };await using var session=new LocalSmuSession(native);
        var connection=Connection();await session.OpenAsync(connection);
        await Assert.ThrowsAsync<NotSupportedException>(()=>session.CaptureAdvancedAsync(connection,new(),true));
        Assert.Equal(0,native.Captures);Assert.Empty(native.ClosedChannels);
        var log=new LocalSmuSettings { Sweep=SmuSweep.Logarithmic,Start=-1,Stop=-100,Points=3 };
        Assert.Equal(new double[]{-1,-10,-100},log.SourceValues(),new DoubleComparer());
        log.Stop=1;Assert.Throws<ArgumentException>(()=>log.SourceValues());
        Assert.Throws<ArgumentException>(()=>new LocalSmuSettings { Channel=Channel.B }.ValidateFamily(1));
        Assert.Throws<ArgumentException>(()=>new LocalSmuSettings { OhmsMode=SmuOhmsMode.Auto }.ValidateFamily(4));
        Assert.Throws<ArgumentException>(()=>new LocalSmuSettings { Waveform=SmuWaveform.Pulse }.ValidateFamily(4));
    }

    [Fact]
    public async Task FailedChannelSelectionLeavesTheSessionReadyAndKeepsExistingOutput()
    {
        var native = new FakeNative();
        await using var session = new LocalSmuSession(native);
        var connection = Connection();
        await session.OpenAsync(connection);
        await session.CaptureAdvancedAsync(connection, new() { Channel = Channel.A, CloseOutput = false }, true);
        native.RejectedChannel = Channel.B;

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => session.CaptureAdvancedAsync(
            connection, new() { Channel = Channel.B, CloseOutput = false }, true));
        Assert.Contains("选择源表通道", failure.Message);
        Assert.Equal(DeviceStatusType.Opened, session.Status);
        Assert.Equal(1, native.Captures);
        Assert.Empty(native.ClosedChannels);

        native.RejectedChannel = null;
        await session.CaptureAdvancedAsync(connection, new() { Channel = Channel.B, CloseOutput = false }, true);
        Assert.Equal(2, native.Captures);
        Assert.Equal(DeviceStatusType.Opened, session.Status);
        await session.CloseAsync();
        Assert.Equal(new[] { Channel.A, Channel.B }, native.ClosedChannels.OrderBy(channel => channel));
    }

    [Fact]
    public async Task CaptureAndOutputCleanupFailuresAreBothReported()
    {
        var native = new FakeNative { Fail = true, FailCloseOutput = true };
        await using var session = new LocalSmuSession(native);
        var connection = Connection();
        await session.OpenAsync(connection);
        try
        {
            var failure = await Assert.ThrowsAsync<AggregateException>(() => session.CaptureAdvancedAsync(connection, new(), true));
            Assert.Equal(2, failure.InnerExceptions.Count);
            Assert.Contains("synthetic capture failure", failure.InnerExceptions[0].Message);
            Assert.Contains("关闭源表输出", failure.InnerExceptions[1].Message);
            Assert.Equal(DeviceStatusType.Unknown, session.Status);
        }
        finally
        {
            native.FailCloseOutput = false;
        }
    }

    [Fact]
    public async Task HighImpedanceCloseDoesNotRunMeasurementAndRestoresLegacyReadBoundary()
    {
        var native=new FakeNative();await using var session=new LocalSmuSession(native);
        var connection=Connection();await session.OpenAsync(connection);
        var settings=new LocalSmuSettings { OffMode=SmuOffMode.HighImpedance };
        await session.CloseAdvancedOutputAsync(settings,CancellationToken.None,null);
        Assert.Equal(0,native.Captures);Assert.Equal(SmuOffMode.HighImpedance,native.OffMode);Assert.Contains(Channel.A,native.ClosedChannels);
        await session.CaptureAdvancedAsync(connection,settings,true);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>session.CaptureAsync(connection,new(){LimitValue=10},false,false,true,read:true));
    }

    [Theory]
    [InlineData(SmuWaveform.DC)]
    [InlineData(SmuWaveform.Pulse)]
    public async Task AdvancedReconnectNeverReplaysFailedMeasurementsOrPulses(SmuWaveform waveform)
    {
        var native = new FakeNative();
        await using var session = new LocalSmuSession(native);
        var connection = Connection();
        var settings = new LocalSmuSettings { Waveform = waveform, CloseOutput = false,
            SourceRange = 6, MeasureRange = 0.1, AutoZero = SmuAutoZero.Off };
        await session.OpenAsync(connection);
        await session.CaptureAdvancedAsync(connection, settings, true);
        native.Fail = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.CaptureAdvancedAsync(
            connection with { BaudRate = 115200 }, settings, true));
        Assert.Equal(2, native.Opens);
        Assert.Equal(1, native.Closes);
        Assert.Equal(2, native.Captures);
        Assert.Equal(2, native.ClosedChannels.Count);
        await session.CloseAdvancedOutputAsync(settings, CancellationToken.None, null);
        Assert.Equal(2, native.Opens);
    }

    [Theory]
    [InlineData(false,false)]
    [InlineData(true,false)]
    [InlineData(false,true)]
    public async Task AdvancedNodeRunsItsOwnModesAndClosesAtWholeFlowEnd(bool sourceOnly,bool fails)
    {
        var native=new FakeNative { Fail=fails };var session=new LocalSmuSession(native);
        var dictionaries=new List<ResourceDictionary>();
        var managerField=typeof(ServiceManager).GetField("_instance",BindingFlags.Static|BindingFlags.NonPublic)!;
        object? previousManager=null;IConfigService? previousConfig=null;
        DeviceSMU? device=null;CVNodeContainer? container=null;FlowEngineControl? control=null;ProbeEnd? end=null;RuntimeTestStartNode? start=null;
        try
        {
            var run = await WpfTestHost.Invoke(() =>
            {
                previousManager=managerField.GetValue(null);previousConfig=ConfigService.Instance;
                TestEnvironment.SetConfig(new ConfigHandler { IsAutoSave=false });
                foreach(string uri in ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase))
                { var d=new ResourceDictionary { Source=new Uri(uri,UriKind.RelativeOrAbsolute) };dictionaries.Add(d);Application.Current.Resources.MergedDictionaries.Add(d); }
                var manager=(ServiceManager)RuntimeHelpers.GetUninitializedObject(typeof(ServiceManager));manager.DeviceServices=[];managerField.SetValue(null,manager);
                device=new DeviceSMU(new(){Id=1,Code="advanced-smu-flow-"+Guid.NewGuid(),Value=JsonConvert.SerializeObject(new ConfigSMU{DevName="synthetic-"+Guid.NewGuid(),DevType=Pss_Type.Keithley_2600})},session);
                manager.DeviceServices.Add(device);
                var node=new LocalSmuNode { DeviceCode=device.Code,CloseOutputOnFinish=true,LocalSettings=new()
                { Operation=sourceOnly?SmuOperation.SourceOnly:SmuOperation.SourceMeasure,Measurement=SmuMeasurement.Resistance,
                    Sweep=sourceOnly?SmuSweep.Fixed:SmuSweep.List,Values="1,2,3",CloseOutput=true } };
                container=new CVNodeContainer();start=new RuntimeTestStartNode();end=new ProbeEnd();
                foreach(var item in new STNode[]{start,node,end}){item.Create();container.Nodes.Add(item);}
                Assert.Equal(ConnectionStatus.Connected,start.m_op_start.ConnectOption(node.GetAllInputOptions()[0],false));
                Assert.Equal(ConnectionStatus.Connected,node.GetAllOutputOptions()[0].ConnectOption(end.m_in_start,false));
                control=new FlowEngineControl(container,false,new FlowNodeManager()){PersistResults=false};
                return control.StartAsync(start.NodeName, "advanced-smu-flow");
            });
            Assert.True(run.Started);
            var result = await run.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(fails?FlowStatus.Failed:FlowStatus.Completed,result.Status);
            Assert.Equal(1,native.Captures);Assert.False(native.RequestedCloseOutput);
            Assert.Equal(new[]{Channel.A},native.ClosedChannels);Assert.Equal(0,start!.PublishCount);
            if(fails)Assert.Equal(0,end!.Calls);
            else
            {
                Assert.Equal(1,end!.Calls);Assert.Equal(!sourceOnly,end.HasPoint);
                Assert.Equal(!sourceOnly,end.HasScan);
                Assert.Equal(sourceOnly?1:3,end.Capture!.Details!.SourceValues.Length);
            }
        }
        finally
        {
            WpfTestHost.Invoke(()=>
            {
                control?.Dispose();container?.Dispose();device?.Dispose();
                if(device!=null)DisplayConfigManager.Instance.Configs.TryRemove(device.Code,out _);
                managerField.SetValue(null,previousManager);foreach(var d in dictionaries)Application.Current.Resources.MergedDictionaries.Remove(d);
                if(previousConfig!=null)TestEnvironment.SetConfig(previousConfig);
            });
            await session.DisposeAsync();
        }
    }

    private sealed class ProbeEnd : CVEndNode
    {
        internal bool HasPoint,HasScan;internal int Calls;internal LocalSmuCapture? Capture;
        protected override void DoNodeEnded(CVStartCFC action)
        {
            // End nodes also receive finish/reset notifications; count only downstream execution.
            if (action.IsRunning)
            {
                Calls++;
                HasPoint=action.Data.ContainsKey("SMUResult");HasScan=action.Data.ContainsKey("LocalSmuScan");
                action.Data.TryGetValue("LocalSmuScan",out var scan);action.Data.TryGetValue("LocalSmu",out var point);
                Capture=scan as LocalSmuCapture??point as LocalSmuCapture;
            }
            base.DoNodeEnded(action);
        }
    }

    private sealed class DoubleComparer : IEqualityComparer<double>
    {
        public bool Equals(double x,double y)=>Math.Abs(x-y)<Math.Abs(y)*1e-12;
        public int GetHashCode(double obj)=>0;
    }
    private static LocalSmuConnection Connection()=>new(false,"synthetic-"+Guid.NewGuid(),Pss_Type.Keithley_2600,0,false,false);
    private sealed class FakeNative : ILocalSmuNative
    {
        internal int Family=4,Captures,Opens,Closes;internal bool Block,Fail,RequestedCloseOutput;internal double Source;internal SmuOffMode OffMode;
        internal Channel? RejectedChannel;
        internal bool FailCloseOutput;
        internal bool TimestampsRequested;
        internal double[]? Timestamps;
        internal List<Channel>ClosedChannels=[];private Channel channel;
        internal readonly List<double> AppliedNplc = [];
        internal TaskCompletionSource Started=new(TaskCreationOptions.RunContinuationsAsynchronously),Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Open(LocalSmuConnection c){Opens++;return 0;}
        public int GetIdn(int h,StringBuilder text,ref int length){text.Append("KEITHLEY INSTRUMENTS INC.,MODEL 2602B,offline,1");return 1;}
        public int GetLocalFamily(int h)=>Family;
        public int CloseAdvancedOutput(int h,int ch,int mode){OffMode=(SmuOffMode)mode;ClosedChannels.Add((Channel)ch);return 1;}
        public int SetWiring(int h,bool wire,bool front)=>1;
        public int SetDelay(int h,double delay)=>1;
        public int SetNplc(int h,double nplc,Pss_Type type){AppliedNplc.Add(nplc);return 1;}
        public int SetChannel(int h, bool a)
        {
            Channel selected = a ? Channel.A : Channel.B;
            if (selected == RejectedChannel) return -1;
            channel = selected;
            return 1;
        }
        public int SetSource(int h,bool voltage)=>1;
        public double[]? ExecuteAdvanced(int h,LocalSmuSettings s,double[] sources,double[] limits,double[] v,double[] i,double[] r,int[] status,bool includeTimestamps)
        {
            TimestampsRequested = includeTimestamps;
            Captures++;Source=s.SourceValue;RequestedCloseOutput=s.CloseOutput;Started.TrySetResult();if(Block)Release.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            if(Fail)throw new InvalidOperationException("synthetic capture failure");
            for(int n=0;n<v.Length;n++){v[n]=5;i[n]=.01;r[n]=n==2?9.91e37:501+n;status[n]=0;}
            return includeTimestamps ? Timestamps : null;
        }
        public int Measure(int h,LocalSmuParameters p,bool step,ref double v,ref double i)=>throw new NotSupportedException();
        public int Read(int h,ref double v,ref double i)=>throw new NotSupportedException();
        public int Sweep(int h,LocalSmuParameters p,double[]v,double[]i)=>throw new NotSupportedException();
        public int CloseOutput(int h)
        {
            if (FailCloseOutput) return -1;
            ClosedChannels.Add(channel);
            return 1;
        }
        public int Close(int h){Closes++;return 1;}
    }
}
