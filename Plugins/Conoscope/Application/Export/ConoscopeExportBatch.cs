using Conoscope.Core;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Conoscope.ApplicationServices.Export;

internal readonly record struct ConoscopeBatchProgress(int FileIndex, ConoscopeExportProgress? Samples);
internal readonly record struct ConoscopeBatchResult(int CompletedFiles, Exception? Error);

internal static class ConoscopeExportBatch
{
    // Ownership transfers on submission. Even a pre-cancelled batch must enter the
    // worker to release its retained Mat headers, independent of the UI dispatcher.
    internal static Task<ConoscopeBatchResult> RunAsync(ConoscopeExportSource source, IReadOnlyList<ConoscopeExportJob> jobs,
        CancellationToken token, IProgress<ConoscopeBatchProgress> progress) => Task.Run(() =>
    {
        using (source)
        {
            int completed = 0;
            try
            {
                foreach (var job in jobs)
                {
                    token.ThrowIfCancellationRequested();
                    progress.Report(new(completed, null));
                    var context = source.Context.ForExecution(token, new FileProgress(completed, progress));
                    job.Export(job.Path, context);
                    completed++;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) { return new ConoscopeBatchResult(completed, error); }
            return new ConoscopeBatchResult(completed, null);
        }
    }, CancellationToken.None);

    private sealed class FileProgress(int index, IProgress<ConoscopeBatchProgress> progress) : IProgress<ConoscopeExportProgress>
    {
        public void Report(ConoscopeExportProgress value) => progress.Report(new(index, value));
    }
}
