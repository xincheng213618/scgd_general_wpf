using ColorVision.Algorithms;
using ColorVision.Common.MVVM;
using ColorVision.FileIO;
using ColorVision.ImageEditor.Algorithms.Evidence;
using FlowEngineLib;
using System.IO;

namespace ProjectARVRPro.AlgorithmEvidence;

internal enum EvidenceFilter { All, ExecutionError, InspectionNg, VerificationError }

// The list is a projection of the supplied query, never a second database query or a directory scan.
internal sealed class EvidenceSource : ViewModelBase
{
    public ProjectARVRReuslt? Record { get; }
    public string? LocalPath { get; }
    public string Name { get; }
    public string Subtitle { get; }
    public string HistoryStatus { get; }
    public string Reason { get; }
    public bool IsError { get; }
    public bool IsNg { get; }
    public bool HasReason => Reason.Length != 0;
    public bool HasVerificationError => FailedAlgorithms.Count != 0;
    // An empty ID denotes failure before the runner could return individual observations.
    public IReadOnlyList<string> FailedAlgorithms { get; private set; } = [];
    public bool IsMissing { get; private set; }
    public string Verification { get; private set; } = "";
    public string VerificationDetails { get; private set; } = "";
    public EvidenceFile? VerifiedFile { get; private set; }
    public IReadOnlyList<ImageEvidenceObservation> Results { get; private set; } = [];

    public EvidenceSource(ProjectARVRReuslt record)
    {
        Record = record;
        Name = !string.IsNullOrWhiteSpace(record.Model) ? record.Model
            : !string.IsNullOrWhiteSpace(record.ProcessTypeFullName) ? record.ProcessTypeFullName.Split('.').Last()
            : DisplayText.Get("未命名流程");
        Subtitle = $"#{record.Id}  ·  {record.CreateTime:MM-dd HH:mm:ss}  ·  {record.SN}";
        IsError = ArvrEvidenceImages.HasExecutionError(record);
        IsNg = record.FlowStatus == FlowStatus.Completed && !record.Result;
        HistoryStatus = record.FlowStatus switch
        {
            FlowStatus.OverTime => DisplayText.Get("超时"),
            FlowStatus.Failed when IsError => DisplayText.Get("报错"),
            FlowStatus.Canceled or FlowStatus.Failed => DisplayText.Get("已取消"),
            FlowStatus.Completed => IsNg ? "NG" : "OK",
            _ => record.FlowStatus.ToString()
        };
        Reason = IsError ? string.IsNullOrWhiteSpace(record.Msg) ? DisplayText.Get("该记录未保存具体原因。") : record.Msg : "";
    }

    public EvidenceSource(string path)
    {
        LocalPath = path;
        Name = Path.GetFileName(path);
        Subtitle = Path.GetDirectoryName(path) ?? "";
        HistoryStatus = Reason = "";
    }

    public bool Matches(EvidenceFilter filter, string? failedAlgorithm) => filter switch
    {
        EvidenceFilter.ExecutionError => IsError,
        EvidenceFilter.InspectionNg => IsNg,
        EvidenceFilter.VerificationError => HasVerificationError && (failedAlgorithm == null || FailedAlgorithms.Contains(failedAlgorithm)),
        _ => true
    };

    public bool Contains(string term)
    {
        bool Has(string? value) => value?.Contains(term, StringComparison.OrdinalIgnoreCase) == true;
        return Has(Name) || Has(Subtitle) || Has(HistoryStatus) || Has(Record?.Msg) || Has(Record?.Code) || Has(Record?.ProcessTypeFullName)
            || Has(Path.GetFileName(Record?.FileName)) || Has(Path.GetFileName(Record?.SavedSourceImageFileName))
            || Has(Record?.BatchId.ToString());
    }

    public void SetFailure(string message, bool missing, EvidenceFile? file = null)
    {
        VerifiedFile = file;
        Results = [];
        IsMissing = missing;
        FailedAlgorithms = missing ? [] : [string.Empty];
        Verification = file != null ? DisplayText.Get("验证失败") : DisplayText.Get(missing ? "缺图" : "读取失败");
        VerificationDetails = message;
        OnPropertyChanged(string.Empty);
    }

    public void InvalidateComparison()
    {
        // Keep the last outcome as a filter for retries, but never draw it with different settings.
        if (Results.Count == 0) return;
        Results = [];
        Verification = DisplayText.Format($"上次 {Verification}");
        OnPropertyChanged(nameof(Verification));
    }

    public void ClearVerification()
    {
        if (Verification.Length == 0) return;
        VerifiedFile = null;
        Results = [];
        IsMissing = false;
        FailedAlgorithms = [];
        Verification = VerificationDetails = "";
        OnPropertyChanged(string.Empty);
    }

    public void SetResults(EvidenceFile file, IReadOnlyList<ImageEvidenceObservation> observations)
    {
        // Keep only neutral, non-owning data for revisiting a row. RGB previews can own full-size pixel buffers.
        Results = observations.Select(item => item with
        {
            Result = new AlgorithmResult
            {
                AlgorithmId = item.Result.AlgorithmId, AlgorithmVersion = item.Result.AlgorithmVersion,
                InvocationId = item.Result.InvocationId, Status = item.Result.Status, Diagnostics = item.Result.Diagnostics,
                Failures = item.Result.Failures, Artifacts = item.Result.Artifacts.Where(a => a is not IDisposable).ToArray()
            }
        }).ToArray();
        VerifiedFile = file;
        IsMissing = false;
        FailedAlgorithms = observations.Where(item => item.Result.Status != AlgorithmResultStatus.Succeeded).Select(item => item.AlgorithmId).ToArray();
        int accepted = observations.Count - FailedAlgorithms.Count;
        Verification = DisplayText.Format($"接受 {accepted}/{observations.Count}");
        VerificationDetails = string.Join(Environment.NewLine, observations.Select(item =>
            $"{item.AlgorithmName}  {item.Result.Failures.FirstOrDefault()?.Message ?? item.Result.Status.ToString()}"));
        OnPropertyChanged(string.Empty);
    }
}

internal sealed record EvidenceFile(string Path, long Length, long? LastWriteTicks, long? CacheVersion = null)
{
    public static EvidenceFile? Find(string path)
    {
        try
        {
            // CVRawOpen reads a matching cache entry first, even when an older disk file exists.
            FileInfo file = new(path);
            if (CVFileReadCache.GetCachedVersion(path) is { } cache &&
                (cache.DiskLastWriteTimeUtc == null || !file.Exists || file.Length != cache.Length || file.LastWriteTimeUtc != cache.DiskLastWriteTimeUtc))
                return new(path, cache.Length, null, cache.Version);
            if (file.Exists) return new(path, file.Length, file.LastWriteTimeUtc.Ticks);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        return null;
    }
}
