using ColorVision.Common.Utilities;
using ColorVision.Engine.Services.Devices.Spectrum.Dao;
using ColorVision.UI.Sorts;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace ColorVision.Engine.Services.Devices.Spectrum.Views;

public partial class ViewSpectrum
{
    private HistoryDetails? _historyDetails;

    private sealed class HistoryRows : ObservableCollection<ViewResultSpectrum>, ISortableCollection
    {
        bool ISortableCollection.TrySortBy(Func<object, object?> keySelector, IComparer<object?> keyComparer)
        {
            Replace(Items.OrderBy(keySelector.Invoke, keyComparer).ToArray());
            return true;
        }

        internal void Replace(IReadOnlyList<ViewResultSpectrum> rows)
        {
            CheckReentrancy();
            Items.Clear();
            foreach (var row in rows) Items.Add(row);
            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }
    }

    private void StopHistoryDetails()
    {
        _historyDetails?.Dispose();
        _historyDetails = null;
        if (HistoryStatus != null) HistoryStatus.Text = string.Empty;
    }

    private void HistoryRow_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is ListViewItem { Content: ViewResultSpectrum row } item) RequestHistoryRow(row, item);
    }

    private void RequestHistoryRow(ViewResultSpectrum row, ListViewItem? container = null)
    {
        if (row.NeedsHistoryDetails && row.HistoryDetailError == null)
            _ = _historyDetails?.Request(row, container);
    }

    private async void CopySpectrum(object sender, ExecutedRoutedEventArgs e)
    {
        if (listView1.SelectedItem is ViewResultSpectrum row && await EnsureHistoryDetailsAsync([row])
            && ReferenceEquals(listView1.SelectedItem, row))
            ListViewUtils.Copy(sender, e);
    }

    internal async Task<bool> EnsureHistoryDetailsAsync(IReadOnlyList<ViewResultSpectrum> rows)
    {
        if (_isDisposed) return false;
        var details = _historyDetails;
        if (!rows.Any(row => row.NeedsHistoryDetails)) return true;
        if (details == null)
        {
            HistoryStatus.Text = EngineLocalization.Get(HistorySourceChanged);
            return false;
        }
        bool[] completed = await Task.WhenAll(rows.Where(row => row.NeedsHistoryDetails).Select(row => details.Request(row)));
        return ReferenceEquals(details, _historyDetails) && completed.All(success => success)
            && (rows.Count == 1 ? ViewResults.Contains(rows[0]) : ViewResults.ToHashSet().IsSupersetOf(rows));
    }

    // Own one result set independently of the modal dialog. A row is requested by the
    // virtualized list, selection or an explicit operation. Coalesce requests from one layout.
    private sealed class HistoryDetails(ViewSpectrum view, HistoryTarget target, double? minimumLuminance,
        IReadOnlyList<ViewResultSpectrum> rows) : IDisposable
    {
        // Limit each bulk operation. A viewport normally requests only a handful of IDs.
        private const int BatchSize = 128;
        private static readonly log4net.ILog Log = log4net.LogManager.GetLogger(typeof(HistoryDetails));
        private readonly HashSet<ViewResultSpectrum> _members = new(rows);
        private sealed class RequestState(ListViewItem? container) : TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)
        {
            internal ListViewItem? Container { get; set; } = container;
        }

        private readonly Dictionary<ViewResultSpectrum, RequestState> _requests = [];
        private readonly Queue<ViewResultSpectrum> _queue = new();
        private readonly CancellationTokenSource _lifetime = new();
        private bool _running;
        private int _requested;
        private int _completed;
        private int _failed;

        internal void Remove(ViewResultSpectrum row)
        {
            _members.Remove(row);
            if (_requests.Remove(row, out var request))
            {
                _requested--;
                request.TrySetResult(false);
            }
        }

        public void Dispose()
        {
            _lifetime.Cancel();
            _lifetime.Dispose();
            foreach (var request in _requests.Values) request.TrySetResult(false);
            _requests.Clear();
            _queue.Clear();
        }

        internal Task<bool> Request(ViewResultSpectrum row, ListViewItem? container = null)
        {
            if (!_members.Contains(row)) return Task.FromResult(false);
            if (_requests.TryGetValue(row, out var pending))
            {
                if (pending.Container != null) pending.Container = container;
                return pending.Task;
            }
            var request = new RequestState(container);
            _requests.Add(row, request);
            _queue.Enqueue(row);
            _requested++;
            if (!_running) _ = ProcessAsync(_lifetime.Token);
            return request.Task;
        }

        private async Task ProcessAsync(CancellationToken token)
        {
            _running = true;
            try
            {
                while (_queue.Count > 0)
                {
                    await Dispatcher.Yield(DispatcherPriority.Background);
                    if (token.IsCancellationRequested) return;
                    var batch = new List<ViewResultSpectrum>(BatchSize);
                    while (batch.Count < BatchSize && _queue.TryDequeue(out var row))
                    {
                        if (!_requests.TryGetValue(row, out var request)) continue;
                        // A rapid scroll can discard the container before this layout is committed.
                        // Explicit requests (selection, export, comparison) have no container.
                        if (request.Container is { } item && (!item.IsLoaded || !item.IsVisible || !ReferenceEquals(item.Content, row)))
                        {
                            _requests.Remove(row);
                            _requested--;
                            request.TrySetResult(false);
                            continue;
                        }
                        batch.Add(row);
                    }
                    if (batch.Count == 0) continue;
                    if (!view.OwnsHistoryTarget(target)) throw new InvalidOperationException(EngineLocalization.Get(HistorySourceChanged));

                    var read = Task.Run(() => ReadAsync(batch, token), token);
                    // Avoid flashing the progress label on every small scroll.
                    if (_completed == 0 && _requested <= BatchSize)
                        await Task.WhenAny(read, Task.Delay(250, token));
                    if (!token.IsCancellationRequested && !read.IsCompleted)
                        view.HistoryStatus.Text = EngineLocalization.Format($"正在加载光谱 {_completed}/{_requested}");
                    var loaded = await read;
                    if (token.IsCancellationRequested) return;
                    if (!view.OwnsHistoryTarget(target)) throw new InvalidOperationException(EngineLocalization.Get(HistorySourceChanged));

                    bool draw = false;
                    foreach (var row in batch)
                    {
                        if (!_requests.TryGetValue(row, out var request)) continue;
                        if (loaded.TryGetValue(row.Id, out var detail))
                        {
                            row.ApplyHistoryDetails(detail);
                            draw |= ReferenceEquals(row, view.listView1.SelectedItem);
                        }
                        else
                        {
                            _failed++;
                            row.SetHistoryDetailError(EngineLocalization.Format($"光谱 #{row.Id} 加载失败，请重新查询。"));
                        }
                        _requests.Remove(row);
                        _completed++;
                        request.TrySetResult(!row.NeedsHistoryDetails);
                    }
                    if (draw) view.DrawPlot();
                }
                view.HistoryStatus.Text = _failed == 0 ? string.Empty : EngineLocalization.Format($"有 {_failed} 条光谱加载失败，请重新查询。");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error)
            {
                if (token.IsCancellationRequested) return;
                Log.Error("Could not read spectrum history details.", error);
                view.HistoryStatus.Text = !view.OwnsHistoryTarget(target) ? EngineLocalization.Get(HistorySourceChanged)
                    : EngineLocalization.Get("光谱明细加载失败，请重新查询。");
                foreach (var (row, request) in _requests.ToArray())
                {
                    row.SetHistoryDetailError(view.HistoryStatus.Text);
                    request.TrySetResult(false);
                }
                _requests.Clear();
                _queue.Clear();
            }
            finally
            {
                _running = false;
                _completed = _requested = _failed = 0;
            }
        }

        private async Task<Dictionary<int, ViewResultSpectrum>> ReadAsync(List<ViewResultSpectrum> batch, CancellationToken token)
        {
            if (!target.Endpoint.IsCurrent) throw new InvalidOperationException(EngineLocalization.Get(HistorySourceChanged));
            var clock = Stopwatch.StartNew();
            var ids = batch.Select(row => row.Id).ToArray();
            using var db = target.Endpoint.CreateDbClient();
            token.ThrowIfCancellationRequested();
            var records = await db.Queryable<SpectumResultEntity>().Where(item => ids.Contains(item.Id)).ToListAsync(token);
            var stored = records.ToDictionary(item => item.Id);
            var loaded = new Dictionary<int, ViewResultSpectrum>(batch.Count);
            foreach (var row in batch)
            {
                token.ThrowIfCancellationRequested();
                if (!stored.TryGetValue(row.Id, out var entity) || entity.DeviceCode != row.AcquisitionDeviceCode
                    || entity.DataType != row.AcquisitionFluxMode || entity.CreateDate != row.CreateTime || entity.BatchId != row.BatchID)
                {
                    Log.WarnFormat("Spectrum history record changed or disappeared. Id={0}", row.Id);
                    continue;
                }
                try
                {
                    long started = clock.ElapsedMilliseconds;
                    loaded.Add(row.Id, new ViewResultSpectrum(entity, minimumLuminance, target.GetFileRoots(entity.DeviceCode)));
                    long elapsed = clock.ElapsedMilliseconds - started;
                    if (elapsed >= 500) Log.WarnFormat("Slow spectrum history record. Id={0}, Duration={1}ms", row.Id, elapsed);
                }
                catch (Exception error)
                {
                    Log.Warn($"Spectrum history record #{row.Id} could not be loaded.", error);
                }
            }
            if (clock.ElapsedMilliseconds >= 1000)
                Log.WarnFormat("Slow spectrum history batch. Count={0}, FirstId={1}, Duration={2}ms", ids.Length, ids[0], clock.ElapsedMilliseconds);
            return loaded;
        }
    }
}
