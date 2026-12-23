using ColorVision.Common.MVVM;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.PhyCameras;
using ColorVision.UI;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Windows.Threading;

namespace ColorVision.Notifications;

internal sealed class NotificationCenter : ViewModelBase, IDisposable
{
    private readonly HashSet<NotificationKey> read = [];
    private readonly HashSet<NotificationKey> dismissed = [];
    private readonly ConfigHandler config;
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
    public string? SaveError { get; private set => SetProperty(ref field, value); }
    public RelayCommand OpenCommand { get; }
    public RelayCommand DismissCommand { get; }
    public RelayCommand MuteCommand { get; }
    public RelayCommand ClearAllCommand { get; }

    internal NotificationCenter(ObservableCollection<PhyCamera> cameras, ConfigHandler config)
    {
        this.cameras = cameras;
        this.config = config;
        OpenCommand = new RelayCommand(parameter =>
        {
            if (FindCurrent(parameter) is not { } current) return;
            if (read.Add(current.Key)) Refresh();
            if (current.License is { } license) license.ShowDetails();
            else cameras.FirstOrDefault(camera => camera.DetectedUsbVersion == 2 &&
                string.Equals(camera.Code, current.CameraCode, StringComparison.OrdinalIgnoreCase))?.ShowInManager();
        });
        DismissCommand = new RelayCommand(parameter =>
        {
            if (parameter is CameraNotification item && dismissed.Add(item.Key)) Refresh();
        });
        MuteCommand = new RelayCommand(parameter =>
        {
            if (FindCurrent(parameter) is not { MuteText: not null } item) return;
            if (config.GetRequiredService<NotificationConfig>().TryMute(item.Key, config)) Refresh();
            else SaveError = NotificationText.SaveFailed;
        });
        ClearAllCommand = new RelayCommand(_ =>
        {
            foreach (var item in Items) dismissed.Add(item.Key);
            Refresh();
        }, _ => Items.Count != 0);

        // A workstation can run across the expiry time with the panel closed.
        timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMinutes(1) };
        timer.Tick += OnTick;
        cameras.CollectionChanged += OnDirectoryChanged;
        config.ConfigsReloaded += OnConfigReloaded;
        Refresh();
        timer.Start();
    }

    private CameraNotification? FindCurrent(object parameter)
    {
        if (disposed || parameter is not CameraNotification item) return null;
        // A click on an old card must never act on a renewal or a more urgent stage.
        Refresh();
        return Items.FirstOrDefault(entry => entry.Key == item.Key);
    }

    private void OnTick(object sender, EventArgs e) => Refresh();

    private void OnDirectoryChanged(object sender, NotifyCollectionChangedEventArgs e) => QueueRefresh();

    private void OnConfigReloaded(object sender, EventArgs e) => QueueRefresh();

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
            .Select(license => CameraNotification.ForLicense(license, now))
            .ToDictionary(item => item.Key);
        foreach (var camera in cameras)
        {
            if (camera.DetectedUsbVersion != 2 || string.IsNullOrWhiteSpace(camera.Code)) continue;
            var item = CameraNotification.ForUsb2(camera);
            active.TryAdd(item.Key, item);
        }
        read.IntersectWith(active.Keys);
        dismissed.IntersectWith(active.Keys);
        var preferences = config.GetRequiredService<NotificationConfig>();
        var items = active.Where(pair => !dismissed.Contains(pair.Key) &&
                (pair.Value.MuteText == null || !preferences.IsMuted(pair.Key)))
            .Select(pair => pair.Value with { IsUnread = !read.Contains(pair.Key) }).ToArray();
        if (Items.SequenceEqual(items)) return;
        SaveError = null;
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
        config.ConfigsReloaded -= OnConfigReloaded;
        foreach (var camera in observed) camera.PropertyChanged -= OnCameraChanged;
        observed.Clear();
    }
}
