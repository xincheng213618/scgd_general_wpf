using ColorVision.Themes;
using ColorVision.UI;
using ColorVision.UI.Desktop.Download;
using log4net;
using System;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace ColorVision.Engine.Services.Devices.Spectrum.Tools;

public partial class SpectrumDriverToolWindow : Window
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(SpectrumDriverToolWindow));
    private readonly SpectrumDriverToolPackage _package = new(Environments.DirToolPackageCache);
    private readonly CancellationTokenSource _lifetime = new();
    private bool _busy;

    public SpectrumDriverToolWindow()
    {
        InitializeComponent();
        this.ApplyCaption();
        UpdateCacheStatus(null);
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e) => await RunAsync(RefreshCacheAsync);
    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RunAsync(RefreshCacheAsync);
    private async void Open_Click(object sender, RoutedEventArgs e) => await RunAsync(OpenToolAsync);
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_Closed(object? sender, EventArgs e)
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    private async Task<string?> RefreshCacheAsync(CancellationToken cancellationToken)
    {
        string? path = await Task.Run(_package.FindCachedPath, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        UpdateCacheStatus(path);
        return path;
    }

    private void UpdateCacheStatus(string? path)
    {
        StatusText.Text = EngineLocalization.Get(path == null ? "SpectrumDriverToolMissing" : "SpectrumDriverToolCached");
        OpenButton.Content = EngineLocalization.Get(path == null ? "SpectrumDriverToolDownloadOpen" : "Open");
    }

    private async Task OpenToolAsync(CancellationToken cancellationToken)
    {
        string? path = await RefreshCacheAsync(cancellationToken);
        if (path == null)
        {
            OperationText.Text = EngineLocalization.Get("SpectrumDriverToolDownloading");
            path = await DownloadAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
        }

        using FileStream? verified = await Task.Run(() => _package.OpenVerified(path), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        UpdateCacheStatus(verified?.Name);
        if (verified == null) throw new InvalidDataException(EngineLocalization.Get("SpectrumDriverToolInvalid"));

        OperationText.Text = string.Empty;
        if (MessageBox.Show(this, EngineLocalization.Get("SpectrumDriverToolWarning"), Title,
                MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK)
            return;

        using Process? tool = Process.Start(new ProcessStartInfo(verified.Name)
        {
            UseShellExecute = true,
            WorkingDirectory = _package.CacheDirectory,
        });
    }

    private async Task<string> DownloadAsync(CancellationToken cancellationToken)
    {
        Aria2cDownloadManager downloads = Aria2cDownloadManager.GetInstance();
        DownloadTask task = downloads.Tasks.FirstOrDefault(candidate => (candidate.IsDownloading || candidate.IsPaused)
            && candidate.Url == SpectrumDriverToolPackage.DownloadUrl && candidate.ExpectedSha256 == SpectrumDriverToolPackage.Sha256
            && _package.OwnsPath(candidate.SavePath))
            ?? downloads.AddVerifiedDownload(SpectrumDriverToolPackage.DownloadUrl, _package.CacheDirectory,
                fileName: SpectrumDriverToolPackage.FileName, expectedSha256: SpectrumDriverToolPackage.Sha256);

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void ReadStatus()
        {
            if (task.IsCompleted) completion.TrySetResult(true);
            else if (task.Status is DownloadStatus.Failed or DownloadStatus.Deleted or DownloadStatus.FileDeleted)
                completion.TrySetResult(false);
        }

        void OnTaskChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(DownloadTask.Status)) ReadStatus();
        }

        void OnTasksChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (e.OldItems?.Contains(task) == true) completion.TrySetResult(false);
        }

        task.PropertyChanged += OnTaskChanged;
        downloads.Tasks.CollectionChanged += OnTasksChanged;
        try
        {
            ReadStatus();
            DownloadWindow.ShowInstance();
            if (!await completion.Task.WaitAsync(TimeSpan.FromMinutes(30), cancellationToken))
                throw new IOException(task.ErrorMessage ?? EngineLocalization.Get("SpectrumDriverToolDownloadFailed"));
            return task.SavePath;
        }
        finally
        {
            task.PropertyChanged -= OnTaskChanged;
            downloads.Tasks.CollectionChanged -= OnTasksChanged;
        }
    }

    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        if (_busy) return;
        CancellationToken cancellationToken = _lifetime.Token;
        SetBusy(true);
        OperationText.Text = string.Empty;
        try
        {
            await action(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { }
        catch (Exception ex)
        {
            Log.Error("Spectrometer driver tool operation failed.", ex);
            if (!cancellationToken.IsCancellationRequested)
                OperationText.Text = string.Format(EngineLocalization.Get("SpectrumDriverToolOpenFailed"), ex.Message);
        }
        finally
        {
            if (!cancellationToken.IsCancellationRequested) SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        RefreshButton.IsEnabled = OpenButton.IsEnabled = !busy;
        OperationProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ReleasePage_Click(object sender, RoutedEventArgs e)
    {
        try { using Process? browser = Process.Start(new ProcessStartInfo(SpectrumDriverToolPackage.ReleasePage) { UseShellExecute = true }); }
        catch (Win32Exception ex) { MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Error); }
    }
}
