using ColorVision.Algorithms;
using ColorVision.Core;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.Algorithms.Evidence;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media.Imaging;

namespace ProjectARVRPro.AlgorithmEvidence;

public partial class AlgorithmEvidenceWindow
{
    private readonly HashSet<ProjectARVRReuslt> _skipped = [];
    private readonly HashSet<string> _skippedFiles = new(StringComparer.OrdinalIgnoreCase);
    private int SkippedCount => _sources.Count(source => source.IsMissing);

    private void SelectRow(int index)
    {
        _index = index;
        _current = _sources[index];
        _syncing = true;
        try
        {
            SourcesList.SelectedIndex = index;
            if (SourcesList.IsLoaded) SourcesList.ScrollIntoView(_current);
        }
        finally { _syncing = false; }
        var record = _current.Record;
        string details = record == null
            ? DisplayText.Format($"自选图像 {index + 1} / {_sources.Length}\n文件：{_current.Name}")
            : DisplayText.Format($"记录 {index + 1} / {_sources.Length}  ·  ID：{record.Id}  ·  批次：{record.BatchId}\nSN：{record.SN}  ·  {record.CreateTime:yyyy-MM-dd HH:mm:ss}\n流程：{record.Model}");
        SourceDetails.Text = _current.IsError ? DisplayText.Format($"历史异常：{_current.Reason}") + "\n" + details : details;
        SourceDetails.ScrollToHome();
        ImageCaption.Text = _current.Name;
        ImageCaption.ToolTip = _current.Name;
    }

    private void ShowPlaceholder(string message, bool loading = false)
    {
        EmptyPreview.Visibility = Visibility.Visible;
        PreviewHint.Text = message;
        ShowAllButton.Visibility = !loading && _history.Length > 0 && (SourceFilter.SelectedIndex != 1 || _sources.Length != _history.Length)
            ? Visibility.Visible : Visibility.Collapsed;
        OpenLocalButton.Visibility = loading ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ImageCleared(object? sender, EventArgs e)
    {
        if (_file == null || _closed) return;
        _file = null;
        SourcesList.SelectedIndex = -1;
        ClearResults();
        ShowPlaceholder(DisplayText.Get("请选择一条记录或打开本地图像。"));
        UpdateActions();
    }

    private void ClearSource()
    {
        _file = null;
        _current = null;
        _index = -1;
        ClearResults();
        EvidenceImage.Clear();
        SourceDetails.Clear();
        ImageCaption.Text = "";
        ImageCaption.ToolTip = null;
    }

    private void ShowMissing(int index)
    {
        ClearSource();
        SelectRow(index);
        ShowPlaceholder(IsLocalSelection ? DisplayText.Get("原图不存在") : DisplayText.Get("这条记录的原图和备用原图均不可用。"));
        StatusText.Text = DisplayText.Format($"当前图像不可用。已跳过缺图 {SkippedCount} 条。");
    }

    // Return false only for a missing source. A decode failure stays inspectable and never blocks the batch.
    private async Task<bool> LoadAsync(int index, CancellationToken token, bool verifying = false)
    {
        EvidenceSource source = _sources[index];
        IReadOnlyList<ResultImageFileCandidate> candidates = source.Record is { } record
            ? ArvrEvidenceImages.GetSources(record, static _ => true)
            : [new(source.LocalPath!, ResultImageFileKind.Original)];
        List<string> errors = [];
        foreach (var candidate in candidates)
        {
            var file = await Task.Run(() => EvidenceFile.Find(candidate.FilePath), token);
            token.ThrowIfCancellationRequested();
            if (file == null) continue;
            bool reuse = _file == file && HasImage;
            if (!reuse) ClearSource();
            else ClearResults();
            SelectRow(index);
            if (!reuse)
            {
                ShowPlaceholder(DisplayText.Get("正在读取原图…"), loading: true);
                if (!verifying) StatusText.Text = DisplayText.Get("正在读取原图…");
                try
                {
                    if (!EvidenceImage.TryOpenImage(file.Path)) throw new InvalidDataException(DisplayText.Get("不支持此图像格式。"));
                    await EvidenceImage.ImageOpenCompletion.WaitAsync(token);
                    token.ThrowIfCancellationRequested();
                    if (Path.GetExtension(file.Path).Equals(".cvraw", StringComparison.OrdinalIgnoreCase)
                        && await Task.Run(() => EvidenceFile.Find(file.Path), token) != file)
                        throw new IOException(DisplayText.Get("原图已变化，请重新验证。"));
                    token.ThrowIfCancellationRequested();
                    using ImageFrameLease? probe = EvidenceImage.EditorContext.ProcessingContext.AcquireImageFrame();
                    if (probe == null || !string.Equals(file.Path, EvidenceImage.Config.FilePath, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException(DisplayText.Get("图像没有可用的算法像素缓冲。"));
                }
                catch (Exception ex)
                {
                    token.ThrowIfCancellationRequested();
                    errors.Add($"{Path.GetFileName(file.Path)} · {ex.Message}");
                    continue;
                }
                _file = file;
                _imageRevision = EvidenceImage.ImageRevision;
            }
            EmptyPreview.Visibility = Visibility.Collapsed;
            if (EvidenceImage.ViewBitmapSource is BitmapSource bitmap)
            {
                SourceDetails.Text += $"\n{bitmap.PixelWidth} × {bitmap.PixelHeight} px  ·  {bitmap.Format}";
                ImageCaption.Text = $"{Path.GetFileName(file.Path)}   ·   {bitmap.PixelWidth} × {bitmap.PixelHeight}";
            }
            SourceDetails.Text += DisplayText.Format($"\n来源：{file.Path}");
            if (file.CacheVersion.HasValue) SourceDetails.Text += "\n" + DisplayText.Get("当前为缓存图像，磁盘文件缺失或版本不符，无法上传。");
            ImageCaption.ToolTip = file.Path;
            if (source.VerifiedFile != file) source.ClearVerification();
            if (!verifying)
            {
                if (source.Results.Count > 0) PresentResults(source);
                else StatusText.Text = DisplayText.Format($"原图已加载，尚未计算。已跳过缺图 {SkippedCount} 条。");
            }
            return true;
        }
        token.ThrowIfCancellationRequested();
        if (errors.Count != 0)
        {
            ClearSource();
            SelectRow(index);
            ShowPlaceholder(DisplayText.Get("读取失败"));
            RecordFailure(source, string.Join(Environment.NewLine, errors), verifying);
            return true;
        }
        if (source.Record != null) _skipped.Add(source.Record);
        else _skippedFiles.Add(source.LocalPath!);
        source.SetFailure(DisplayText.Get("原图不存在"), missing: true);
        return false;
    }

    private void RecordFailure(EvidenceSource source, string error, bool verifying)
    {
        source.SetFailure(error, missing: false, file: _file);
        SourceDetails.Text = error + Environment.NewLine + SourceDetails.Text;
        StatusText.Text = DisplayText.Get("图像验证失败，可继续下一张。");
        if (!verifying) return;
        _reports.Add(JsonSerializer.SerializeToElement(new
        {
            SourceKind = source.Record == null ? "SelectedFile" : "History", RecordId = source.Record?.Id,
            ImagePath = _file?.Path ?? source.LocalPath ?? source.Record?.FileName, Error = error
        }));
    }

    private void ClearReviews()
    {
        foreach (var source in _history.Concat(_local))
            if (!source.IsMissing) source.ClearVerification();
        ClearResults();
    }

    private void InvalidateResults()
    {
        foreach (var source in _history.Concat(_local)) source.InvalidateComparison();
        ClearResults();
        UpdateActions();
        if (HasImage) StatusText.Text = DisplayText.Get("验证设置已更改，请重新验证。");
    }

    private async void Run_Click(object sender, RoutedEventArgs e) => await RunCurrentAsync();
    private async void Batch_Click(object sender, RoutedEventArgs e) => await RunBatchAsync();
    internal Task RunCurrentAsync() => RunAsync(batch: false);
    internal Task RunBatchAsync() => RunAsync(batch: true);

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        _validation?.Cancel();
        StopButton.IsEnabled = false;
        StatusText.Text = DisplayText.Get("正在停止，等待当前调用结束…");
    }

    private async Task RunAsync(bool batch)
    {
        if (!CanFilter || _browse != null || _sources.Length == 0 || !batch && _index < 0) return;
        using CancellationTokenSource request = new();
        CancellationToken token = request.Token;
        _validation = request;
        int done = 0, rejected = 0, missing = 0;
        int start = batch ? 0 : _index;
        int total = batch ? _sources.Length : 1;
        UpdateActions();
        BatchProgress.Visibility = batch ? Visibility.Visible : Visibility.Collapsed;
        BatchProgress.Maximum = total;
        BatchProgress.Value = 0;
        try
        {
            // Freeze the selected adapters and parameter values once for the entire filtered list.
            ImageEvidenceAlgorithm[] algorithms = Choices.Where(choice => choice.Selected).Select(choice => SnapshotAlgorithm(choice.Algorithm)).ToArray();
            if (algorithms.Length == 0) { StatusText.Text = DisplayText.Get("请至少勾选一个算法。"); return; }
            for (int index = start; index < start + total; index++)
            {
                token.ThrowIfCancellationRequested();
                EvidenceSource source = _sources[index];
                StatusText.Text = batch ? DisplayText.Format($"正在验证 {done + 1}/{total}  ·  {source.Name}  ·  异常 {rejected}  ·  缺图 {missing}")
                    : DisplayText.Get("正在同图比对…");
                if (!await LoadAsync(index, token, verifying: true))
                {
                    missing++;
                    if (!batch || _current == source) ShowMissing(index);
                }
                else
                {
                    if (_file != null) await CompareAsync(source, _file, algorithms, token);
                    if (source.HasVerificationError) rejected++;
                }
                BatchProgress.Value = ++done;
            }
            if (_current?.Results.Count > 0) PresentResults(_current);
            if (batch) StatusText.Text = DisplayText.Format($"已处理 {done}/{total} 条，全部算法接受 {done - rejected - missing} 条，异常 {rejected} 条，缺图 {missing} 条。");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (_closed) return;
            if (!HasImage)
            {
                EvidenceImage.Clear();
                ShowPlaceholder(DisplayText.Get("验证已停止"));
            }
            else if (_current?.Results.Count > 0) PresentResults(_current);
            StatusText.Text = DisplayText.Format($"已停止，处理 {done}/{total} 条，异常 {rejected} 条，缺图 {missing} 条。");
        }
        catch (Exception ex)
        {
            if (!_closed) StatusText.Text = ex.Message;
        }
        finally
        {
            _validation = null;
            if (!_closed)
            {
                BatchProgress.Visibility = Visibility.Collapsed;
                if (ReviewListChanged())
                {
                    string summary = StatusText.Text;
                    await ResetAsync();
                    if (batch && !_closed && _browse == null) StatusText.Text = summary;
                }
                else if (Filter == EvidenceFilter.VerificationError)
                {
                    _syncing = true;
                    try { RefreshIssueOptions(); }
                    finally { _syncing = false; }
                }
                RefreshCounts();
                UpdateActions();
            }
        }
    }

    private async Task CompareAsync(EvidenceSource source, EvidenceFile file, ImageEvidenceAlgorithm[] algorithms, CancellationToken token)
    {
        ImageEvidenceComparison? comparison = null;
        try
        {
            comparison = await ImageEvidenceRunner.CompareAsync(EvidenceImage.EditorContext.ProcessingContext, algorithms, token);
            token.ThrowIfCancellationRequested();
            if (!HasImage || !EvidenceImage.IsCurrentImageRevision(comparison.SourceRevision))
                throw new InvalidOperationException(DisplayText.Get("原图已变化，请重新验证。"));

            var record = source.Record;
            _reports.Add(JsonSerializer.SerializeToElement(new
            {
                SourceKind = record == null ? "SelectedFile" : "History", RecordId = record?.Id, SN = record?.SN, Model = record?.Model, BatchId = record?.BatchId,
                ImagePath = file.Path, comparison.Width, comparison.Height, comparison.PixelFormat, VerifiedAt = DateTimeOffset.Now,
                Results = comparison.Observations
            }, JsonOptions));
            source.SetResults(file, comparison.Observations);
        }
        catch (Exception ex) when (!token.IsCancellationRequested) { RecordFailure(source, ex.Message, verifying: true); }
        finally
        {
            if (comparison != null)
                foreach (var item in comparison.Observations) item.Result.Dispose();
        }
    }
}
