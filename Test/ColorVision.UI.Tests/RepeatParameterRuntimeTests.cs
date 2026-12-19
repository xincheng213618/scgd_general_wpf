using FlowEngineLib;
using FlowEngineLib.Base;
using FlowEngineLib.Repeat;
using ST.Library.UI.NodeEditor;

namespace ColorVision.UI.Tests;

public sealed class RepeatParameterRuntimeTests
{
    [Fact]
    public void ArraysResolveInOrderWithoutChangingDefaultsAndOnlyFinalOutputEscapes()
    {
        var body = CreateNode(3);
        var after = new FlowRepeatRegionTests.ProbeNode();
        after.Create();
        body.Output.ConnectOption(after.Input, false);
        body.SetRepeatParameterValues(new Dictionary<string, double[]>
        {
            ["Exposure"] = new double[] { 100, 150, 90 },
            ["Average"] = new double[] { 1, 2, 4 }
        });
        var action = CreateAction();
        try
        {
            body.Input.ReceiveData(action);
            Assert.Equal(new[] { (100d, 1d), (150d, 2d), (90d, 4d) }, body.Received);
            Assert.Equal(350, body.Exposure);
            Assert.Equal(5, body.Average);
            Assert.Equal(1, after.Count);
            Assert.Equal(STNodeGroupState.Completed, ((ISTNodeGroupMember)body).GroupState);
        }
        finally { action.RuntimeResources.Dispose(); }
    }

    public static IEnumerable<object[]> InvalidSequences()
    {
        yield return new object[] { "Exposure", new double[] { 10 }, false };
        yield return new object[] { "Exposure", new double[] { 10, double.NaN }, false };
        yield return new object[] { "Exposure", new double[] { double.PositiveInfinity, 10 }, false };
        yield return new object[] { "Exposure", new double[] { 10, 0 }, false };
        yield return new object[] { "Average", new double[] { 1, 1.5 }, false };
        yield return new object[] { "Average", new double[] { 1, 257 }, false };
        yield return new object[] { "Unsupported", new double[] { 1, 2 }, false };
        yield return new object[] { "Exposure", new double[] { 10, 20 }, true };
    }

    [Theory]
    [MemberData(nameof(InvalidSequences))]
    public void InvalidArraysFailBeforeDeviceWorkAndNotifyCompletion(string key, double[] values, bool unavailable)
    {
        var node = CreateNode(2);
        using var start = new RuntimeTestStartNode();
        start.Create();
        node.Unavailable = unavailable;
        node.SetRepeatParameterValues(new Dictionary<string, double[]> { [key] = values });
        Assert.False(FlowRepeatRegion.TryValidate(new[] { node }, out string error));
        Assert.False(string.IsNullOrWhiteSpace(error));
        var action = CreateAction();
        action.SetStartNode(start);
        node.Input.ReceiveData(action);
        Assert.Empty(node.Received);
        Assert.Equal(FlowStatus.Failed, action.FlowStatus);
        Assert.True(action.Completion.IsCompletedSuccessfully);
        var result = action.Completion.GetAwaiter().GetResult();
        Assert.Equal(FlowStatus.Failed, result.Status);
        Assert.False(action.TryFinish());
        Assert.Same(result, action.TerminalResult);
        Assert.True(action.RuntimeResources.IsDisposed);
    }

    private static ParameterProbeNode CreateNode(int count)
    {
        var node = new ParameterProbeNode();
        node.Create();
        node.SetRepeatRegion(Guid.NewGuid().ToString(), count, 1);
        return node;
    }

    private static CVStartCFC CreateAction()
    {
        var action = new CVStartCFC("repeat-parameters") { FlowStatus = FlowStatus.Runing };
        action.Data["value"] = 0;
        return action;
    }

    [STNode("Tests")]
    public sealed class ParameterProbeNode : CVCommonNode, IRepeatParameterNode
    {
        public STNodeOption Input { get; private set; } = null!;
        public STNodeOption Output { get; private set; } = null!;
        public double Exposure { get; set; } = 350;
        public int Average { get; set; } = 5;
        public bool Unavailable { get; set; }
        public bool Manual { get; set; }
        public List<(double Exposure, double Average)> Received { get; } = new();
        public Queue<CVStartCFC> Pending { get; } = new();

        public ParameterProbeNode() : base("Parameter probe", "ParameterProbe", "ParameterProbe") { }

        public IReadOnlyList<RepeatParameterDefinition> GetRepeatParameters() => new[]
        {
            new RepeatParameterDefinition("Exposure", "曝光时间", "ms", Exposure, minimum: 1, maximum: 10000,
                unavailableReason: Unavailable ? "当前设备不支持设置曝光。" : null),
            new RepeatParameterDefinition("Average", "平均次数", "", Average, isInteger: true, minimum: 1, maximum: 256)
        };

        protected override void OnCreate()
        {
            base.OnCreate();
            Input = InputOptions.Add("IN", typeof(CVStartCFC), true);
            Output = OutputOptions.Add("OUT", typeof(CVStartCFC), false);
            Input.DataTransfer += (_, args) =>
            {
                if (args.TargetOption.Data is not CVStartCFC received || !received.IsRunning) return;
                var action = new CVStartCFC(received);
                Received.Add((ResolveRepeatParameter(action, "Exposure", Exposure), ResolveRepeatParameter(action, "Average", Average)));
                if (Manual) Pending.Enqueue(action);
                else Output.TransferData(action);
            };
        }
    }
}
