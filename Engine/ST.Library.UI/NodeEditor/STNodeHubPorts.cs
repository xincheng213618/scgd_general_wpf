using System;

namespace ST.Library.UI.NodeEditor;

/// <summary>Paired hub ports shared by relay nodes and specialized execution nodes.</summary>
public sealed class STNodeHubPorts
{
    private readonly STNode node;
    private readonly bool single;
    private readonly string inputText;
    private readonly string outputText;
    private readonly STNodeOptionEventHandler inputTransfer;
    private readonly STNodeOptionEventHandler inputConnected;
    private readonly STNodeOptionEventHandler inputDisconnected;
    private readonly STNodeOptionEventHandler outputConnected;
    private readonly STNodeOptionEventHandler outputDisconnected;

    private bool KeepSparePair => node is not ISTNodeHub { KeepSparePair: false };

    public STNodeHubPorts(STNode node, bool single, string inputText, string outputText,
        STNodeOptionEventHandler inputTransfer, STNodeOptionEventHandler inputConnected = null,
        STNodeOptionEventHandler inputDisconnected = null, STNodeOptionEventHandler outputConnected = null,
        STNodeOptionEventHandler outputDisconnected = null)
    {
        this.node = node;
        this.single = single;
        this.inputText = inputText;
        this.outputText = outputText;
        this.inputTransfer = inputTransfer;
        this.inputConnected = inputConnected ?? InputConnected;
        this.inputDisconnected = inputDisconnected ?? InputDisconnected;
        this.outputConnected = outputConnected ?? OutputConnected;
        this.outputDisconnected = outputDisconnected ?? OutputDisconnected;
        Add();
    }

    private void Add()
    {
        var input = new STNodeHubOption(inputText, typeof(object), single);
        var output = new STNodeHubOption(outputText, typeof(object), false);
        node.InputOptions.Add(input);
        node.OutputOptions.Add(output);
        input.Connected += inputConnected;
        input.DisConnected += inputDisconnected;
        input.DataTransfer += inputTransfer;
        output.Connected += outputConnected;
        output.DisConnected += outputDisconnected;
        if (node.EndCap != null) node.RefreshEndCapSize();
        else node.SetFixedSize(node.Width, node.TitleHeight + node.InputOptionsCount * 20);
    }

    public void RestoreCount(int count)
    {
        while (node.InputOptionsCount < count) Add();
    }

    // Saved connections use the original port indices. Trim only after all edges have been restored.
    public void TrimUnusedTrailingPairs()
    {
        if (node.HasArchivedPorts) return;
        for (int i = node.InputOptionsCount - 1; i > 0; i--)
        {
            if (node.InputOptions[i].ConnectionCount != 0 || node.OutputOptions[i].ConnectionCount != 0) break;
            Remove(i);
        }
    }

    public void InputConnected(object sender, STNodeOptionEventArgs e)
    {
        var input = (STNodeOption)sender;
        int index = node.InputOptions.IndexOf(input);
        var output = node.OutputOptions[index];
        bool newPair = input.DataType == typeof(object);
        if (newPair)
            input.DataType = e.TargetOption.DataType;
        output.DataType = input.DataType;
        // Undo and redo can restore an already typed option before raising Connected.
        EnsureSpare();
        if (!newPair)
            output.TransferData(e.TargetOption.Data);
    }

    public void OutputConnected(object sender, STNodeOptionEventArgs e)
    {
        var output = (STNodeOption)sender;
        int index = node.OutputOptions.IndexOf(output);
        if (output.DataType == typeof(object))
            output.DataType = e.TargetOption.DataType;
        node.InputOptions[index].DataType = output.DataType;
        EnsureSpare();
    }

    private void EnsureSpare()
    {
        if (!KeepSparePair) return;
        foreach (STNodeOption input in node.InputOptions)
            if (input.DataType == typeof(object)) return;
        Add();
    }

    public void InputDisconnected(object sender, STNodeOptionEventArgs e)
    {
        var input = (STNodeOption)sender;
        int index = node.InputOptions.IndexOf(input);
        ReleaseIfUnused(index);
    }

    public void OutputDisconnected(object sender, STNodeOptionEventArgs e)
    {
        var output = (STNodeOption)sender;
        int index = node.OutputOptions.IndexOf(output);
        ReleaseIfUnused(index);
    }

    private void ReleaseIfUnused(int index)
    {
        var input = node.InputOptions[index];
        var output = node.OutputOptions[index];
        if (input.ConnectionCount != 0 || output.ConnectionCount != 0) return;
        if (KeepSparePair && !node.HasArchivedPorts)
        {
            Remove(index);
            return;
        }

        // Keep fixed ports in place for rewiring and undo, including channels in older graphs.
        input.Data = output.Data = null;
        input.DataType = output.DataType = typeof(object);
    }

    private void Remove(int index)
    {
        node.InputOptions.RemoveAt(index);
        node.OutputOptions.RemoveAt(index);
        node.Owner?.BuildLinePath();
        if (node.EndCap != null) node.RefreshEndCapSize();
        else node.SetFixedSize(node.Width, node.Height - 20);
    }

    public void TransferData(object sender, STNodeOptionEventArgs e)
    {
        int index = node.InputOptions.IndexOf((STNodeOption)sender);
        node.OutputOptions[index].TransferData(e.Status == ConnectionStatus.Connected ? e.Data : null);
    }
}
