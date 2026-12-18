using Conoscope.ApplicationServices.Export;
using Conoscope.Core;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Strings = Conoscope.Properties.Resources;

namespace Conoscope.Presentation;

public partial class ConoscopeExportProgressWindow : Window
{
    private readonly IReadOnlyList<ConoscopeExportJob> jobs;
    private readonly CancellationTokenSource cancellation;
    private bool finished;
    private readonly TaskCompletionSource dismissed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool restoreOwnerInput;

    internal ConoscopeExportProgressWindow(IReadOnlyList<ConoscopeExportJob> jobs, CancellationTokenSource cancellation)
    {
        this.jobs = jobs;
        this.cancellation = cancellation;
        InitializeComponent();
        ColorVision.Themes.ThemeManagerExtensions.ApplyCaption(this);
        StatusText.Text = Strings.ExportRunning;
    }

    // The batch owns the image from submission. Only slow batches need a WPF window.
    internal static async Task<Exception?> ExecuteAsync(ConoscopeExportSource source, IReadOnlyList<ConoscopeExportJob> jobs, Window? owner)
    {
        using CancellationTokenSource cancellation = new();
        ConoscopeExportProgressWindow? dialog = null;
        ConoscopeBatchProgress latest = default;
        bool ownerClosed = false;
        void OwnerClosed(object? sender, EventArgs e)
        {
            ownerClosed = true;
            cancellation.Cancel();
        }

        async Task<ConoscopeBatchResult> RunAsync()
        {
            var progress = new Progress<ConoscopeBatchProgress>(update =>
            {
                latest = update;
                dialog?.Report(update);
            });
            var result = await ConoscopeExportBatch.RunAsync(source, jobs, cancellation.Token, progress);
            dialog?.Finish(result);
            return result;
        }

        if (owner != null) owner.Closed += OwnerClosed;
        var work = RunAsync();
        try
        {
            await Task.WhenAny(work, Task.Delay(1500));
            if (!work.IsCompleted && !ownerClosed)
            {
                dialog = new(jobs, cancellation);
                dialog.Report(latest);
                await dialog.ShowProgressAsync(owner);
            }
            var result = await work;
            if (result.Error != null && dialog == null && !ownerClosed)
            {
                string message = CompositeFormatCache.Format(Strings.MsgExportFailed, result.Error.Message);
                if (jobs.Count > 1) message += Environment.NewLine + Completed(result.CompletedFiles, jobs.Count);
                MessageBox.Show(owner, message, Strings.TitleError, MessageBoxButton.OK, MessageBoxImage.Error);
            }
            return result.Error;
        }
        finally
        {
            if (owner != null) owner.Closed -= OwnerClosed;
            if (!work.IsCompleted)
            {
                cancellation.Cancel();
                await work;
            }
        }
    }

    private static string Completed(int count, int total) => CompositeFormatCache.Format(Strings.ExportFilesCompleted, count, total);

    // WPF can close an owned window without unwinding ShowDialog's nested frame.
    // Wait for Closed instead and block only the originating workspace.
    internal async Task ShowProgressAsync(Window? owner)
    {
        Owner = owner;
        if (owner?.IsEnabled == true)
        {
            restoreOwnerInput = true;
            owner.SetCurrentValue(IsEnabledProperty, false);
        }
        try
        {
            Show();
            await dismissed.Task;
        }
        finally
        {
            if (restoreOwnerInput && owner?.IsLoaded == true)
            {
                // Two batches may have started during the quiet period.
                var next = owner.OwnedWindows.OfType<ConoscopeExportProgressWindow>().FirstOrDefault(w => w != this);
                if (next != null) next.restoreOwnerInput = true;
                else owner.SetCurrentValue(IsEnabledProperty, true);
            }
        }
    }

    private void Report(ConoscopeBatchProgress update)
    {
        if (finished || dismissed.Task.IsCompleted || cancellation.IsCancellationRequested) return;
        FileText.Text = jobs[update.FileIndex].Path;
        ExportProgress.IsIndeterminate = update.Samples == null;
        if (update.Samples is { } samples)
        {
            ExportProgress.Value = samples.TotalSamples == 0 ? 0 : 100.0 * samples.CompletedSamples / samples.TotalSamples;
            ProgressText.Text = CompositeFormatCache.Format(Strings.ExportProgressFormat,
                update.FileIndex + 1, jobs.Count, samples.CompletedSamples, samples.TotalSamples);
        }
        else
        {
            ExportProgress.Value = 0;
            ProgressText.Text = Completed(update.FileIndex, jobs.Count);
        }
    }

    internal void Finish(ConoscopeBatchResult result)
    {
        finished = true;
        if (dismissed.Task.IsCompleted) return;
        ExportProgress.IsIndeterminate = false;
        ProgressText.Text = Completed(result.CompletedFiles, jobs.Count);
        if (result.Error == null && result.CompletedFiles == jobs.Count)
        {
            ExportProgress.Value = 100;
            StatusText.Text = Strings.ExportCompleted;
            if (IsVisible) Close();
            return;
        }

        StatusText.Text = result.Error == null ? Strings.ExportCancelled : Strings.TitleError;
        if (result.Error != null) FileText.Text = jobs[result.CompletedFiles].Path + Environment.NewLine + result.Error.Message;
        CancelButton.Content = Strings.BtnClose;
        CancelButton.IsEnabled = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!finished)
        {
            e.Cancel = true;
            cancellation.Cancel();
            StatusText.Text = Strings.ExportCancelling;
            CancelButton.IsEnabled = false;
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        dismissed.TrySetResult();
        if (!finished) cancellation.Cancel();
        base.OnClosed(e);
    }
}
