using ColorVision.Common.Utilities;
using ColorVision.Engine.Services.Devices.Spectrum.Dao;
using ColorVision.Engine.Services.Devices.Spectrum.Views;
using ColorVision.Engine.Templates;
using ColorVision.Engine.Templates.Flow;
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.OpticCenter;
using ProjectARVRPro.Exports;
using ProjectARVRPro.Exports.Lux;
using ProjectARVRPro.ImageExport;
using ProjectARVRPro.Services;
using System.IO;
using System.Globalization;
using System.Net.Sockets;
using System.Diagnostics;
using System.Windows.Threading;
using ColorVision.UI.Controls;

namespace ProjectARVRPro;

public partial class ARVRWindow
{
    private readonly CancellationTokenSource _luxLifetime = new();
    private volatile LuxCommandSession? _luxSession;
    private ProcessMeta? _luxFlowMeta;
    private TemplateModel<FlowParam>? _luxFlowTemplate;

    internal bool IsJsonVidRunning { get => Volatile.Read(ref field); private set => Volatile.Write(ref field, value); }

    internal async Task<(bool Busy, ObjectiveTestItem? Result)> MeasureVidForJsonAsync(string serialNumber)
    {
        Dispatcher.VerifyAccess();
        bool waitingForSwitch = _switchPgAcknowledgement.IsAwaiting(SocketControl.Current.Stream);
        if (_isDisposed || IsTestExecutionBusy || waitingForSwitch)
            return (true, null);

        IsJsonVidRunning = true;
        try
        {
            if (flowEngine?.IsRunning == true) return (true, null);
            UpdateTestButtonState();
            var export = VidFocusImageExport.Capture(ViewResultManager.Config, serialNumber);
            var (succeeded, item) = await LuxDeviceMeasurements.MeasureVidResultAsync(_luxLifetime.Token, export);
            return (false, succeeded ? item : null);
        }
        finally
        {
            IsJsonVidRunning = false;
            UpdateTestButtonState();
        }
    }

    internal string? HandleLuxRequest(NetworkStream stream, LuxCommandSession session)
    {
        Dispatcher.VerifyAccess();
        LuxRequest request = session.Request;
        if (request.SocketCode == "00")
        {
            // A station may handshake while another measurement is finishing. Never reset that run.
            if (!IsTestExecutionBusy) ProjectConfig.SN = request.SerialNumber;
            return request.ResponsePrefix;
        }
        if (_isDisposed || IsTestExecutionBusy)
        {
            log.Info($"测试忙碌，忽略 LUX SocketCode={request.SocketCode}");
            return null; // The original protocol has no BUSY response.
        }

        _luxSession = session;
        if (flowEngine?.IsRunning == true)
        {
            _luxSession = null;
            return null;
        }
        ClearSocketSwitchSession();
        session.FlowGroup = ProcessManager.ActiveGroup?.Name;
        SocketControl.Current.Stream = stream;
        ProjectConfig.SN = request.SerialNumber;
        UpdateTestButtonState();
        if (request.SocketCode is "01" or "31") _ = ExecuteLuxDeviceRequestAsync(session);
        else _ = StartLuxFlowAsync(session);
        return null;
    }

    private async Task StartLuxFlowAsync(LuxCommandSession session)
    {
        try
        {
            _luxFlowMeta = ProcessManager.FindProcessMetaBySocketCode(session.Request.SocketCode);
            // Bind even a failed white-frame attempt to this SN before resolving or starting its template.
            if (_luxFlowMeta?.Process is WhiteFrameChromaticAberrationProcess)
                EnsureTestSession(session.Request.SerialNumber);
            _luxFlowTemplate = _luxFlowMeta?.FindFlowTemplate();
            if (_luxFlowMeta == null || _luxFlowTemplate == null)
            {
                log.Error($"未找到 LUX SocketCode={session.Request.SocketCode} 对应的流程或模板");
                if (_luxFlowMeta?.Process is WhiteFrameChromaticAberrationProcess)
                {
                    await CompleteLuxFlowAsync("Failed", "白框色差流程模板缺失。");
                    return;
                }
                session.Complete(session.Request.ResponsePrefix);
                ReleaseLuxSession(session);
                return;
            }

            // LUX 同一 SN 的多条测量命令共用检测会话，结果累计到同一份 C_ 报表，各命令独立回包。
            // 这是 LUX 的业务约定，性能优化须保留会话边界与结果累计行为。
            ProjectConfig.SN = session.Request.SerialNumber;
            CurrentTestType = ProcessMetas.IndexOf(_luxFlowMeta);
            ProjectConfig.SelectTemplate(_luxFlowTemplate);
            await RunLuxTemplateAsync();
        }
        catch (Exception ex)
        {
            log.Error("启动 LUX 流程失败", ex);
            if (ReferenceEquals(_luxSession, session))
                await CompleteLuxFlowAsync("Failed", ex.Message);
        }
    }

    private async Task RunLuxTemplateAsync()
    {
        LuxCommandSession? session = _luxSession;
        if (session == null || _luxFlowTemplate == null || _luxFlowMeta == null) return;
        bool started = await TryRunTemplate(_luxFlowTemplate, _luxFlowMeta, cancellationToken: _luxLifetime.Token);
        if (!started && ReferenceEquals(_luxSession, session))
            await CompleteLuxFlowAsync("Failed", CurrentFlowResult?.Msg);
    }

    private async Task CompleteLuxFlowAsync(string? eventName, string? parameters)
    {
        LuxCommandSession? session = _luxSession;
        if (session == null) return;
        bool wasExportPending = IsResultExportPending;
        IsResultExportPending = true;
        try
        {
            if (PrepareLuxFlowReport(eventName, _luxFlowMeta?.Process, ObjectiveTestResult))
            {
                try
                {
                    var options = CustomTestResultExportOptions.Capture(ViewResultManager.Config, useResultDirectory: true);
                    var request = session.Request;
                    var csvLog = new LuxCsvWriteContext(request.SerialNumber, CurrentFlowResult?.BatchId,
                        request.MachineNo, session.FlowGroup, request.SocketCode);
                    if (!await ExportCustomerReportAsync(options, request.SerialNumber, DateTime.Now, ObjectiveTestResultRecordId, csvLog))
                    {
                        string path = Path.Combine(options.CsvDirectory, Tool.SanitizeFileName($"C_{request.SerialNumber}.csv"));
                        LuxDeviceReportWriter.Write(path, stagingPath => ObjectiveTestResultCsvExporter.WriteCsv(ObjectiveTestResult, stagingPath), csvLog);
                    }
                }
                catch (Exception ex) { log.Error("LUX CSV 导出失败", ex); }
            }
            FinalizeObjectiveTestResultRecord();
            session.CompleteFlow(_luxFlowMeta?.Process ?? _currentFlowProcess, CurrentFlowResult, eventName, parameters);
        }
        catch (Exception ex) { log.Error("LUX 流程回包失败", ex); }
        finally { IsResultExportPending = wasExportPending; ReleaseLuxSession(session); }
    }

    internal static bool PrepareLuxFlowReport(string? eventName, IProcess? process, ObjectiveTestResult result)
    {
        if (eventName == "Completed") return true;
        if (process is not WhiteFrameChromaticAberrationProcess whiteFrame) return false;
        whiteFrame.RecordUnavailable(result);
        return true;
    }

    private async Task ExecuteLuxDeviceRequestAsync(LuxCommandSession session)
    {
        // Keep this command's settings when another station handshakes during measurement.
        string directory = ViewResultManager.Config.CsvSavePath;
        var request = session.Request;
        string operation = session.Request.SocketCode == "31" ? "光通量测量" : ProjectConfig.LuxVidMode switch
        {
            LuxVidMeasurementMode.GetPosition => "VID 获取位置",
            LuxVidMeasurementMode.FineFocus => "VID 微聚焦",
            _ => "VID 自动聚焦"
        };
        var elapsed = Stopwatch.StartNew();
        bool succeeded = false;
        string? failure = null;
        string completionEvent = "Failed";
        string stage = operation;
        void UpdateStatus() => ExecutionStatus.Status = FlowExecutionStatusInfo.Running(operation, stage, elapsed.ElapsedMilliseconds, 0);
        void BeginSave()
        {
            stage = "正在保存结果";
            UpdateStatus();
        }
        UpdateStatus();
        var progress = new DispatcherTimer(TimeSpan.FromMilliseconds(ExecutionStatusRefreshIntervalMs), DispatcherPriority.Background,
            (_, _) => UpdateStatus(), Dispatcher);
        try
        {
            log.Info($"LUX 设备测量开始: SocketCode={session.Request.SocketCode}, SN={session.Request.SerialNumber}");
            if (session.Request.SocketCode == "01")
            {
                var export = VidFocusImageExport.Capture(ViewResultManager.Config, session.Request.SerialNumber);
                (succeeded, var item) = await LuxDeviceMeasurements.MeasureVidResultAsync(_luxLifetime.Token, export);
                string row = FormattableString.Invariant($"2pixel_linePair,{item.Name},{item.Value:R},{item.Unit},{item.LowLimit},{item.UpLimit},{(succeeded && item.TestResult ? "pass" : "fail")}");
                BeginSave();
                var csvLog = new LuxCsvWriteContext(request.SerialNumber, null, request.MachineNo, session.FlowGroup, request.SocketCode);
                await LuxDeviceReportWriter.WriteAsync(Path.Combine(directory, Tool.SanitizeFileName($"B_{session.Request.SerialNumber}.csv")),
                    path => File.WriteAllLines(path, [ProjectARVRResultCsvExporter.Header, row]), csvLog, _luxLifetime.Token);
                session.Complete(session.Request.MeasurementResponse(item.Value.ToString("R", CultureInfo.InvariantCulture)));
            }
            else
            {
                var measurement = await LuxDeviceMeasurements.MeasureFluxAsync(_luxLifetime.Token);
                if (measurement is { Succeeded: true, Result: not null }) BeginSave();
                succeeded = await CompleteLuxFluxMeasurementAsync(session, directory, measurement, _luxLifetime.Token);
            }
            completionEvent = succeeded ? "Completed" : "Failed";
            if (!succeeded) failure = "设备测量失败，请查看设备日志。";
        }
        catch (OperationCanceledException) when (_luxLifetime.IsCancellationRequested) { completionEvent = "Canceled"; }
        catch (Exception ex)
        {
            failure = ex.Message;
            log.Error("LUX 设备测量失败", ex);
            try { session.Complete(session.Request.MeasurementResponse(0)); }
            catch (Exception sendError) { log.Error("LUX 设备回包失败", sendError); }
        }
        finally
        {
            progress.Stop();
            elapsed.Stop();
            if (!_isDisposed)
                ExecutionStatus.Status = FlowExecutionStatusInfo.Finished(operation, completionEvent, failure, elapsed.ElapsedMilliseconds);
            ReleaseLuxSession(session);
        }
    }

    internal static async Task<bool> CompleteLuxFluxMeasurementAsync(LuxCommandSession session, string directory,
        (bool Succeeded, SpectumResultEntity? Result) measurement, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var request = session.Request;
        if (!measurement.Succeeded || measurement.Result is not { } spectrum)
        {
            session.Complete(request.MeasurementResponse(measurement.Succeeded ? null : 0f));
            return false;
        }

        var context = new LuxCsvWriteContext(request.SerialNumber, spectrum.BatchId, request.MachineNo, session.FlowGroup, request.SocketCode);
        await LuxDeviceReportWriter.WriteAsync(Path.Combine(directory, Tool.SanitizeFileName($"D_{request.SerialNumber}.csv")),
            path => LuxFluxCsvExporter.Export(path, spectrum, new ViewResultSpectrum(spectrum)), context, cancellationToken);
        session.Complete(request.MeasurementResponse(spectrum.LuminousFlux));
        return true;
    }

    private void ReleaseLuxSession(LuxCommandSession session)
    {
        if (!ReferenceEquals(_luxSession, session)) return;
        _luxSession = null;
        _luxFlowMeta = null;
        _luxFlowTemplate = null;
        UpdateTestButtonState();
    }
}
