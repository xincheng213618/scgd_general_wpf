using ColorVision.UI.LogImp.Controls;
using ColorVision.UI.LogImp.Models;
using log4net.Appender;
using log4net.Core;
using System.ComponentModel;
using System.Windows.Threading;

namespace ColorVision.UI.LogImp
{
    public sealed class LogViewerAppender : AppenderSkeleton, IDisposable
    {
        private const int MaximumReusableBatchCapacity = 16 * 1024;
        private readonly LogViewerControl _logViewer;
        private List<LogEntry> _buffer = new();
        private List<LogEntry>? _spareBuffer;
        private readonly object _lock = new();
        private readonly System.Timers.Timer _flushTimer;
        private readonly PropertyChangedEventHandler _configChangedHandler;
        private readonly LogViewConfig _viewConfig;
        private bool _isClosed;
        private bool _flushQueued;
        private bool _reverseLastState;

        public LogViewerAppender(LogViewerControl logViewer) : this(logViewer, new RealtimeLogViewConfig())
        {
        }

        public LogViewerAppender(LogViewerControl logViewer, LogViewConfig viewConfig)
        {
            _logViewer = logViewer ?? throw new ArgumentNullException(nameof(logViewer));
            _viewConfig = viewConfig ?? throw new ArgumentNullException(nameof(viewConfig));
            _logViewer.MaxEntries = _viewConfig.MaxEntries;

            _flushTimer = new System.Timers.Timer(GetFlushIntervalMs()) { AutoReset = true };
            _flushTimer.Elapsed += (_, _) => QueueFlush(force: false);
            _flushTimer.Start();

            _configChangedHandler = (_, e) =>
            {
                if (e.PropertyName == nameof(LogViewConfig.LogFlushIntervalMs))
                {
                    _flushTimer.Interval = GetFlushIntervalMs();
                }
                else if (e.PropertyName == nameof(LogViewConfig.MaxEntries))
                {
                    _logViewer.Dispatcher.BeginInvoke(() => _logViewer.MaxEntries = _viewConfig.MaxEntries, DispatcherPriority.Background);
                }
            };
            _viewConfig.PropertyChanged += _configChangedHandler;
        }

        public bool IgnoreAutoRefresh { get; set; }
        public bool AutoRefresh { get; set; } = true;

        protected override void Append(LoggingEvent loggingEvent)
        {
            if (!AutoRefresh || (!IgnoreAutoRefresh && !_viewConfig.AutoRefresh))
            {
                return;
            }

            var renderedMessage = RenderLoggingEvent(loggingEvent);
            if (string.IsNullOrEmpty(renderedMessage))
            {
                return;
            }

            LogEntry entry = LogEntryParser.FromText(renderedMessage);
            lock (_lock)
            {
                _buffer.Add(entry);
                _reverseLastState = _viewConfig.LogReserve;
            }
        }

        private void QueueFlush(bool force)
        {
            lock (_lock)
            {
                if (_buffer.Count == 0 || _flushQueued || (!force && _isClosed))
                {
                    return;
                }

                _flushQueued = true;
            }

            try
            {
                _logViewer.Dispatcher.BeginInvoke(ProcessPendingFlush, DispatcherPriority.Background);
            }
            catch
            {
                lock (_lock)
                {
                    _flushQueued = false;
                }
            }
        }

        private void ProcessPendingFlush()
        {
            List<LogEntry> pendingEntries;
            bool reverse;
            lock (_lock)
            {
                if (_buffer.Count == 0)
                {
                    _flushQueued = false;
                    return;
                }

                pendingEntries = _buffer;
                _buffer = _spareBuffer ?? new List<LogEntry>();
                _spareBuffer = null;
                reverse = _reverseLastState;
            }

            try
            {
                _logViewer.AppendEntries(pendingEntries, reverse, _viewConfig.AutoScrollToEnd);
            }
            catch
            {
                // Logging must never block or crash the UI surface.
            }

            bool reuseBatch = pendingEntries.Capacity <= MaximumReusableBatchCapacity;
            if (reuseBatch) pendingEntries.Clear();

            bool queueAgain;
            lock (_lock)
            {
                if (reuseBatch) _spareBuffer = pendingEntries;
                _flushQueued = false;
                queueAgain = _buffer.Count > 0;
            }

            if (queueAgain)
            {
                // Closing during publication leaves the last batch for this flush to queue.
                QueueFlush(force: true);
            }
        }

        protected override void OnClose()
        {
            lock (_lock)
            {
                if (_isClosed) return;
                _isClosed = true;
            }

            base.OnClose();
            _viewConfig.PropertyChanged -= _configChangedHandler;
            _flushTimer.Stop();
            _flushTimer.Dispose();
            QueueFlush(force: true);
        }

        public void Dispose()
        {
            Close();
            GC.SuppressFinalize(this);
        }

        private int GetFlushIntervalMs()
        {
            return _viewConfig.LogFlushIntervalMs > 0
                ? _viewConfig.LogFlushIntervalMs
                : LogConstants.DefaultFlushIntervalMs;
        }
    }
}
