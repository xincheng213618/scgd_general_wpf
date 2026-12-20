using MQTTMessageLib;
using System.Collections.Generic;

namespace ColorVision.Engine.Services.RC
{
    /// <summary>
    /// Delivers each RC update once and keeps the directory for terminals created later.
    /// </summary>
    internal sealed class PendingServiceUpdateBuffer
    {
        private readonly object _lock = new();
        private Dictionary<CVServiceType, List<MQTTNodeService>>? _services;
        private bool _servicesPending;
        private List<MQTTNodeServiceStatus>? _statuses;

        public Dictionary<CVServiceType, List<MQTTNodeService>>? CurrentServices
        {
            get { lock (_lock) return _services; }
        }

        public void StoreServices(Dictionary<CVServiceType, List<MQTTNodeService>> services)
        {
            lock (_lock)
            {
                _services = services;
                _servicesPending = true;
            }
        }

        public void StoreStatuses(List<MQTTNodeServiceStatus> statuses)
        {
            lock (_lock)
            {
                _statuses = statuses;
            }
        }

        public PendingServiceUpdates Take()
        {
            lock (_lock)
            {
                PendingServiceUpdates updates = new(_servicesPending ? _services : null, _statuses);
                _servicesPending = false;
                _statuses = null;
                return updates;
            }
        }

        public void Clear()
        {
            lock (_lock)
            {
                _services = null;
                _servicesPending = false;
                _statuses = null;
            }
        }
    }

    internal readonly record struct PendingServiceUpdates(
        Dictionary<CVServiceType, List<MQTTNodeService>>? Services,
        List<MQTTNodeServiceStatus>? Statuses);
}
