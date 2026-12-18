namespace ST.Library.UI.NodeEditor;

/// <summary>A node with paired input/output ports whose count is stored in the graph.</summary>
public interface ISTNodeHub
{
    /// <summary>Keep an empty pair for new connections after restoring the saved wiring.</summary>
    bool KeepSparePair => true;
}
