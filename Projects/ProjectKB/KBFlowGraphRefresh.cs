namespace ProjectKB;

// Flow graph loading and refresh requests are owned by the window dispatcher.
internal sealed class KBFlowGraphRefresh
{
    private TaskCompletionSource? _pending;

    internal Task RequestAsync(bool runInProgress, Action loadSelectedGraph)
    {
        if (runInProgress)
            return (_pending ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

        var pending = _pending;
        _pending = null;
        try
        {
            loadSelectedGraph();
            pending?.SetResult();
            return Task.CompletedTask;
        }
        catch (Exception ex)
        {
            pending?.SetException(ex);
            return pending?.Task ?? Task.FromException(ex);
        }
    }

    internal void ApplyPending(bool runInProgress, Action loadSelectedGraph)
    {
        if (!runInProgress && _pending != null)
            _ = RequestAsync(false, loadSelectedGraph);
    }

    internal void Close()
    {
        _pending?.SetResult();
        _pending = null;
    }
}
