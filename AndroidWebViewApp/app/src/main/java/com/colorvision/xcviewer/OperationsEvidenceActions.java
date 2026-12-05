package com.colorvision.xcviewer;

import android.os.Handler;
import android.os.Looper;

import org.json.JSONObject;

import java.io.File;
import java.util.concurrent.Executor;

final class OperationsEvidenceActions {
    private final AppPreferences preferences;
    private final Executor requests;
    private final OperationsEvidenceStore evidence;
    private final OperationsEvidenceView view;
    private final Host host;
    private final Handler main = new Handler(Looper.getMainLooper());

    OperationsEvidenceActions(AppPreferences preferences, Executor requests,
            OperationsEvidenceStore evidence, OperationsEvidenceView view, Host host) {
        this.preferences = preferences;
        this.requests = requests;
        this.evidence = evidence;
        this.view = view;
        this.host = host;
    }

    void confirmCreateDiagnostic() {
        Scope scope = capture();
        if (scope != null) {
            host.confirm("生成并分享诊断包",
                    "确认后电脑端立即生成脱敏 ZIP，手机会校验 SHA-256 并打开系统分享面板，不再等待电脑端共签。"
                            + "包内只含有界运行状态、脱敏事件、白名单服务健康和去标识审计，"
                            + "不含凭据、用户名、机器名、设备 ID、用户文档、数据库或图像。"
                            + "仅本申请设备可在 24 小时内下载。",
                    "取消", "确认生成", () -> createDiagnostic(scope));
        }
    }

    void confirmDownloadDiagnostic(String jobId) {
        Scope scope = capture();
        if (jobId.isEmpty()) {
            view.feedback("诊断作业标识无效");
        } else if (scope != null) {
            confirmDiagnosticShare(() -> downloadDiagnostic(scope, jobId));
        }
    }

    void confirmDiagnosticShare(Runnable onConfirmed) {
        host.confirm("下载安全诊断包",
                "仅下载当前设备已明确确认生成的脱敏 ZIP。下载内容会先校验 SHA-256，再交给你选择的应用。"
                        + "请核对接收应用和分享对象。",
                "取消", "下载并分享", onConfirmed);
    }

    void confirmCreateSnapshot() {
        Scope scope = capture();
        if (scope != null) {
            host.confirm("采集并预览主窗口快照",
                    "确认后会先显示或还原 ColorVision 主窗口，再立即采集一张 JPEG。手机校验后会打开预览。"
                            + "快照仅包含 ColorVision 主窗口，可能包含当前可见的检测数据。"
                            + "仅本申请设备可在 5 分钟内读取一次，读取后电脑端立即销毁。",
                    "取消", "确认采集", () -> createSnapshot(scope));
        }
    }

    void confirmDownloadSnapshot(String jobId) {
        Scope scope = capture();
        if (jobId.isEmpty()) {
            view.feedback("快照作业标识无效");
        } else if (scope != null) {
            host.confirm("读取一次主窗口快照",
                    "将下载当前设备已明确确认采集的 ColorVision 主窗口 JPEG。"
                            + "SHA-256 校验通过后，电脑端证据立即销毁。"
                            + "应用先在本机预览，只有你再次点击分享才会交给其他应用。",
                    "取消", "下载并预览", () -> downloadSnapshot(scope, jobId));
        }
    }

    void readAndShareSummary() {
        Scope scope = capture();
        if (scope == null) {
            return;
        }
        run(scope, "正在生成安全诊断摘要…", () -> {
            String report = OperationsDiagnosticSummary.shareText(
                    diagnosticsData(scope, "/ops/v1/diagnostics/connection"),
                    diagnosticsData(scope, OperationsCapabilitySummary.PATH_RECENT_EVENTS),
                    diagnosticsData(scope, OperationsCapabilitySummary.PATH_SERVICE_HEALTH),
                    diagnosticsData(scope, OperationsCapabilitySummary.PATH_PERFORMANCE),
                    diagnosticsData(scope, "/ops/v1/flow/runtime"),
                    diagnosticsData(scope, "/ops/v1/devices/health"),
                    diagnosticsData(scope, OperationsCapabilitySummary.PATH_MESSAGE_CHANNEL));
            main.post(() -> {
                if (owns(scope)) {
                    view.showSummary(report);
                }
            });
        });
    }

    private static JSONObject diagnosticsData(Scope scope, String path) throws Exception {
        JSONObject data = scope.target.get(path).optJSONObject("data");
        if (data == null) {
            throw new IllegalStateException("incomplete_diagnostic_response");
        }
        return data;
    }

    private void createDiagnostic(Scope scope) {
        run(scope, "正在生成并校验脱敏诊断包…", () -> {
            JSONObject job = OperationsDirectJobProtocol.createAndApprove(scope.target,
                    "ops.diagnostics.bundle.create", "现场支持诊断", new JSONObject(),
                    "diagnostic_bundle_job_missing", "已配对手机明确确认生成脱敏诊断包");
            String jobId = completedJobId(job, "diagnostic_bundle_not_completed");
            main.post(() -> downloadDiagnostic(scope, jobId));
        });
    }

    private void createSnapshot(Scope scope) {
        run(scope, "正在采集主窗口安全快照…", () -> {
            scope.target.post("/ops/v1/actions/window/show", new JSONObject());
            JSONObject job = OperationsDirectJobProtocol.createAndApprove(scope.target,
                    "ops.window.snapshot.capture", "现场远程调试主窗口取证", new JSONObject(),
                    "window_snapshot_job_missing", "已配对手机明确确认采集单次主窗口快照");
            String jobId = completedJobId(job, "window_snapshot_not_completed");
            main.post(() -> downloadSnapshot(scope, jobId));
        });
    }

    private void downloadDiagnostic(Scope scope, String jobId) {
        run(scope, "正在下载并校验安全诊断包…", () -> {
            File file = evidence.readDiagnostic(scope.binding.direct, jobId);
            main.post(() -> {
                if (owns(scope)) {
                    view.showVerifiedDiagnostic(file, evidence.diagnosticUri(file));
                } else {
                    file.delete();
                }
            });
        });
    }

    private void downloadSnapshot(Scope scope, String jobId) {
        run(scope, "正在读取并校验一次性主窗口快照…", () -> {
            OperationsEvidenceStore.Snapshot snapshot = evidence.readSnapshot(scope.target, jobId);
            main.post(() -> {
                if (owns(scope)) {
                    view.showSnapshot(snapshot, false, true, "返回作业与审批", host::openJobs);
                } else {
                    snapshot.discard();
                }
            });
        });
    }

    private void run(Scope scope, String status, Work work) {
        if (!owns(scope)) {
            return;
        }
        view.showProgress(status);
        requests.execute(() -> {
            try {
                if (scope.target.isCurrent()) {
                    work.run();
                }
            } catch (Exception failure) {
                main.post(() -> {
                    if (owns(scope)) {
                        host.showError(failure);
                    }
                });
            }
        });
    }

    private static String completedJobId(JSONObject job, String error) {
        String id = job.optString("jobId", "");
        if (!"completed".equals(job.optString("status", "")) || id.isEmpty()) {
            throw new IllegalStateException(error);
        }
        return id;
    }

    private Scope capture() {
        OperationsForegroundConnectionController.Binding binding = host.binding();
        if (binding == null) {
            return null;
        }
        return new Scope(binding, host.pageGeneration(), new OperationsDirectJobProtocol.Target(
                preferences, binding.direct, binding.hostId, binding.revision));
    }

    private boolean owns(Scope scope) {
        return scope.target.isCurrent() && host.owns(scope.binding, scope.pageGeneration);
    }

    interface Host {
        OperationsForegroundConnectionController.Binding binding();
        int pageGeneration();
        boolean owns(OperationsForegroundConnectionController.Binding binding, int pageGeneration);
        void confirm(String heading, String body, String cancel, String accept, Runnable confirmed);
        void showError(Exception failure);
        void openJobs();
    }

    private interface Work {
        void run() throws Exception;
    }

    private static final class Scope {
        final OperationsForegroundConnectionController.Binding binding;
        final int pageGeneration;
        final OperationsDirectJobProtocol.Target target;

        Scope(OperationsForegroundConnectionController.Binding binding, int pageGeneration,
                OperationsDirectJobProtocol.Target target) {
            this.binding = binding;
            this.pageGeneration = pageGeneration;
            this.target = target;
        }
    }
}
