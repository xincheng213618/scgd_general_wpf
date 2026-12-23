using ColorVision.Common.MVVM;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.PhyCameras;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Windows.Threading;

namespace ColorVision.Notifications;

internal sealed record CameraNotification(string CameraCode, string? CameraLabel, string Serial,
    CameraLicenseExpiry? License, string? ActionText, bool IsUnread = true)
{
    public bool IsExpired => License?.IsExpired == true;
    public string Title => License?.Title ?? NotificationText.Usb2Title;
    public string Description => License == null ? NotificationText.Usb2Advice : NotificationText.Expiry(License.ExpiryDate);
}

internal sealed class NotificationCenter : ViewModelBase, IDisposable
{
    // A renewal or a transition from expiring to expired is a new message.
    private readonly record struct Key(string Code, DateTime? Expiry, bool Expired)
    {
        public Key(CameraNotification item) : this(item.CameraCode.ToUpperInvariant(), item.License?.ExpiryDate, item.IsExpired) { }
    }

    private readonly HashSet<Key> read = [];
    private readonly HashSet<Key> dismissed = [];
    private readonly ObservableCollection<PhyCamera> cameras;
    private readonly DispatcherTimer timer;
    private readonly List<PhyCamera> observed = [];
    private int refreshPending;
    private bool disposed;

    public IReadOnlyList<CameraNotification> Items { get; private set; } = [];
    public int UnreadCount => Items.Count(item => item.IsUnread);
    public string Badge => UnreadCount > 99 ? "99+" : UnreadCount.ToString(System.Globalization.CultureInfo.CurrentCulture);
    public string BellText => UnreadCount == 0 ? NotificationText.Title : NotificationText.Unread(UnreadCount);
    public string TotalCount => NotificationText.TotalCount(Items.Count);
    public RelayCommand OpenCommand { get; }
    public RelayCommand DismissCommand { get; }
    public RelayCommand ClearAllCommand { get; }

    internal NotificationCenter(ObservableCollection<PhyCamera> cameras)
    {
        this.cameras = cameras;
        OpenCommand = new RelayCommand(parameter =>
        {
            if (parameter is not CameraNotification item) return;
            Refresh();
            var key = new Key(item);
            var current = Items.FirstOrDefault(entry => new Key(entry) == key);
            if (current == null) return;
            if (read.Add(key)) Refresh();
            if (current.License is { } license) license.ShowDetails();
            else cameras.FirstOrDefault(camera => camera.DetectedUsbVersion == 2 &&
                string.Equals(camera.Code, current.CameraCode, StringComparison.OrdinalIgnoreCase))?.ShowInManager();
        });
        DismissCommand = new RelayCommand(parameter =>
        {
            if (parameter is CameraNotification item && dismissed.Add(new Key(item))) Refresh();
        });
        ClearAllCommand = new RelayCommand(_ =>
        {
            foreach (var item in Items) dismissed.Add(new Key(item));
            Refresh();
        }, _ => Items.Count != 0);

        // A workstation can run across the expiry time with the panel closed.
        timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMinutes(1) };
        timer.Tick += OnTick;
        cameras.CollectionChanged += OnDirectoryChanged;
        Refresh();
        timer.Start();
    }

    private void OnTick(object sender, EventArgs e) => Refresh();

    private void OnDirectoryChanged(object sender, NotifyCollectionChangedEventArgs e) => QueueRefresh();

    private void OnCameraChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PhyCamera.CameraLicenseModel) or nameof(PhyCamera.DetectedUsbVersion)
            or nameof(PhyCamera.DetectedCameraId)) QueueRefresh();
    }

    private void QueueRefresh()
    {
        // Directory reloads and imports can replace many cameras or licenses in one batch.
        if (Interlocked.Exchange(ref refreshPending, 1) != 0) return;
        timer.Dispatcher.InvokeAsync(() =>
        {
            Interlocked.Exchange(ref refreshPending, 0);
            Refresh();
        }, DispatcherPriority.DataBind);
    }

    internal void Refresh()
    {
        if (disposed) return;
        if (!observed.SequenceEqual(cameras))
        {
            foreach (var camera in observed) camera.PropertyChanged -= OnCameraChanged;
            observed.Clear();
            observed.AddRange(cameras);
            foreach (var camera in observed) camera.PropertyChanged += OnCameraChanged;
        }

        DateTime now = DateTime.Now;
        var active = cameras.Select(camera => CameraLicenseExpiry.GetReminder(camera, now))
            .OfType<CameraLicenseExpiry>()
            .OrderByDescending(license => license.IsExpired)
            .ThenBy(license => license.ExpiryDate)
            .DistinctBy(license => license.CameraCode, StringComparer.OrdinalIgnoreCase)
            .Select(license => new CameraNotification(license.CameraCode!, license.CameraModel, license.CameraCode!, license, NotificationText.Details))
            .ToDictionary(item => new Key(item));
        foreach (var camera in cameras)
        {
            if (camera.DetectedUsbVersion != 2 || string.IsNullOrWhiteSpace(camera.Code)) continue;
            var item = new CameraNotification(camera.Code, camera.Name, camera.DetectedCameraId ?? camera.Code,
                null, camera.CanShowInManager ? NotificationText.ShowCamera : null);
            active.TryAdd(new Key(item), item);
        }
        read.IntersectWith(active.Keys);
        dismissed.IntersectWith(active.Keys);
        var items = active.Where(pair => !dismissed.Contains(pair.Key))
            .Select(pair => pair.Value with { IsUnread = !read.Contains(pair.Key) }).ToArray();
        if (Items.SequenceEqual(items)) return;
        Items = items;
        OnPropertyChanged(nameof(Items));
        OnPropertyChanged(nameof(UnreadCount));
        OnPropertyChanged(nameof(Badge));
        OnPropertyChanged(nameof(BellText));
        OnPropertyChanged(nameof(TotalCount));
        ClearAllCommand.RaiseCanExecuteChanged();
    }

    public void Dispose()
    {
        disposed = true;
        timer.Stop();
        cameras.CollectionChanged -= OnDirectoryChanged;
        foreach (var camera in observed) camera.PropertyChanged -= OnCameraChanged;
        observed.Clear();
    }
}
