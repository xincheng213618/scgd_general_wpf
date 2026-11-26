using ColorVision.Engine.FlowProcessing.Editor;
using FlowEngineLib.Base;
using ST.Library.UI.NodeEditor;

namespace ColorVision.UI.Tests;

public sealed class SugiyamaLayoutTests
{
    [Fact]
    public void AutoLayoutReducesPortCrossingsAndReordersMergeInputs()
    {
        StaTest.Run(() =>
        {
            LayoutNode start = new("Start", 3);
            LayoutNode first = new("First capture", 6);
            LayoutNode second = new("Second capture", 6);
            LayoutNode upper = new("Upper analysis", 6);
            LayoutNode lower = new("Lower analysis", 6);
            LayoutNode merge = new("LogicalAND", 3);
            LayoutNode end = new("End", 2);
            LayoutNode disconnected = new("Disconnected", 2) { Left = 17, Top = 25 };
            foreach (LayoutNode node in new[] { start, first, second, upper, lower, merge, end, disconnected })
                node.Create();

            ConnectionInfo[] connections =
            [
                Connect(second, 5, lower, 4),
                Connect(start, 0, first, 0),
                Connect(start, 1, second, 0),
                Connect(merge, 0, end, 0),
                Connect(second, 0, upper, 2),
                new() { Output = second.DataOut, Input = upper.DataIn },
                Connect(first, 5, upper, 5),
                Connect(lower, 0, merge, 0),
                new() { Output = first.DataOut, Input = lower.DataIn },
                Connect(first, 0, lower, 2),
                Connect(upper, 0, merge, 1),
            ];

            new SugiyamaLayout(connections, 40, 35, 220, 80).Execute(start);

            // The crossing-reduction swaps reverse the capture order produced by the barycenter sweeps.
            Assert.True(second.Top < first.Top);
            Assert.True(upper.Top < lower.Top);
            Assert.Equal(new[] { merge.Inputs[1], merge.Inputs[0], merge.Inputs[2], merge.DataIn }, merge.GetAllInputOptions());
            Assert.Equal((17, 25), (disconnected.Left, disconnected.Top));
        });
    }

    private static ConnectionInfo Connect(LayoutNode from, int output, LayoutNode to, int input)
        => new() { Output = from.Outputs[output], Input = to.Inputs[input] };

    private sealed class LayoutNode(string title, int portCount) : STNode
    {
        internal List<STNodeOption> Inputs { get; } = [];
        internal List<STNodeOption> Outputs { get; } = [];
        internal STNodeOption DataIn { get; private set; } = null!;
        internal STNodeOption DataOut { get; private set; } = null!;

        protected override void OnCreate()
        {
            base.OnCreate();
            Title = title;
            for (int port = 0; port < portCount; port++)
            {
                Inputs.Add(InputOptions.Add(port == 0 ? "IN" : $"IN_LOOP{port}", typeof(CVStartCFC), false));
                Outputs.Add(OutputOptions.Add(port == 0 ? "OUT" : $"OUT_LOOP{port}", typeof(CVStartCFC), false));
            }

            DataIn = InputOptions.Add("VALUE_IN", typeof(float), false);
            DataOut = OutputOptions.Add("VALUE_OUT", typeof(float), false);
        }
    }
}
