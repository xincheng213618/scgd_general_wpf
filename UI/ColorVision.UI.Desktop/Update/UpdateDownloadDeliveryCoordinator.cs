using log4net;

namespace ColorVision.Update;

/// <summary>Coalesces receipt delivery by source and tracks packages only during their current delivery attempt.</summary>
internal sealed class UpdateDownloadDeliveryCoordinator(
    Func<Uri, IReadOnlySet<Guid>, Action<Guid>, Task> sendPending, TimeProvider? timeProvider = null)
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(UpdateDownloadDeliveryCoordinator));
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly Dictionary<Uri, FlushRequest> _requests = new();

    private sealed class FlushRequest
    {
        public bool RequestedAgain { get; set; }
        public Dictionary<Guid, ReceiptDelivery> Deliveries { get; } = new();
    }

    private sealed class ReceiptDelivery(IReadOnlyList<string> packagePaths)
    {
        public IReadOnlyList<string> PackagePaths { get; } = packagePaths;
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal void RequestFlush(Uri endpoint, Guid eventId = default, IReadOnlyList<string>? packagePaths = null)
    {
        FlushRequest request;
        lock (_gate)
        {
            if (_requests.TryGetValue(endpoint, out FlushRequest? active))
            {
                if (packagePaths != null)
                    active.Deliveries.Add(eventId, new ReceiptDelivery(packagePaths));
                active.RequestedAgain = true;
                return;
            }

            request = new FlushRequest();
            if (packagePaths != null)
                request.Deliveries.Add(eventId, new ReceiptDelivery(packagePaths));
            _requests.Add(endpoint, request);
        }
        _ = Task.Run(() => FlushAsync(endpoint, request));
    }

    internal async Task WaitForPackageDeliveriesAsync(IEnumerable<string> packagePaths, TimeSpan gracePeriod,
        CancellationToken cancellationToken = default)
    {
        HashSet<string> selected = packagePaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        Task[] pending;
        lock (_gate)
        {
            pending = _requests.Values.SelectMany(request => request.Deliveries.Values)
                .Where(delivery => delivery.PackagePaths.Any(selected.Contains))
                .Select(delivery => delivery.Completion.Task)
                .ToArray();
        }

        if (pending.Length == 0)
            return;

        try
        {
            await Task.WhenAll(pending).WaitAsync(gracePeriod, _clock, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Delivery may continue in the background. Unacknowledged receipts remain on disk.
        }
    }

    private async Task FlushAsync(Uri endpoint, FlushRequest request)
    {
        while (true)
        {
            HashSet<Guid> startedDeliveries;
            lock (_gate)
            {
                startedDeliveries = request.Deliveries.Keys.ToHashSet();
                request.RequestedAgain = false;
            }

            void Acknowledge(Guid eventId)
            {
                lock (_gate)
                    CompleteDelivery(request, eventId);
            }

            try
            {
                await sendPending(endpoint, startedDeliveries, Acknowledge).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Debug("Update download history delivery deferred.", ex);
            }

            lock (_gate)
            {
                foreach (Guid eventId in startedDeliveries)
                    CompleteDelivery(request, eventId);

                if (!request.RequestedAgain)
                {
                    _requests.Remove(endpoint);
                    return;
                }
            }
        }
    }

    private static void CompleteDelivery(FlushRequest request, Guid eventId)
    {
        if (request.Deliveries.Remove(eventId, out ReceiptDelivery? delivery))
            delivery.Completion.TrySetResult();
    }
}
