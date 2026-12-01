package com.colorvision.xcviewer;

import android.text.TextUtils;
import android.view.View;
import android.widget.Button;
import android.widget.TextView;

import com.google.android.material.progressindicator.LinearProgressIndicator;

import java.text.SimpleDateFormat;
import java.util.Date;
import java.util.Locale;

final class OperationsRemoteTaskView {
    private final TextView status;
    private final TextView details;
    private final LinearProgressIndicator progress;
    private final Button snapshot;
    private final Button checkReceipt;
    private final Button localDiagnostic;
    private final Button downloadDiagnostic;

    static OperationsRemoteTaskView attach(OperationsActivityLayout layout, OperationsDashboardUi dashboard,
            boolean recentlyOpened, boolean diagnostic, String backLabel, Actions actions) {
        layout.title.setTitle(recentlyOpened ? "最近远程请求" : "远程请求");
        dashboard.clear();
        Button snapshot = dashboard.dashboardPrimaryButton("打开加密快照", view -> actions.openSnapshot());
        dashboard.addDashboardWideAction(snapshot);
        Button checkReceipt = dashboard.dashboardButton("查询回执", view -> actions.checkReceipt());
        dashboard.addDashboardWideAction(checkReceipt);
        Button localDiagnostic = null;
        Button downloadDiagnostic = null;
        if (diagnostic) {
            localDiagnostic = dashboard.dashboardPrimaryButton("查看现场作业", view -> actions.readLocalDiagnostic());
            dashboard.addDashboardWideAction(localDiagnostic);
            downloadDiagnostic = dashboard.dashboardPrimaryButton(
                    "下载并分享安全诊断包", view -> actions.downloadDiagnostic());
            dashboard.addDashboardWideAction(downloadDiagnostic);
        }
        dashboard.addDashboardWideAction(dashboard.dashboardButton(backLabel, view -> actions.back()));
        return new OperationsRemoteTaskView(layout.state, layout.details, layout.progress,
                snapshot, checkReceipt, localDiagnostic, downloadDiagnostic);
    }

    OperationsRemoteTaskView(TextView status, TextView details, LinearProgressIndicator progress,
            Button snapshot, Button checkReceipt, Button localDiagnostic, Button downloadDiagnostic) {
        this.status = status;
        this.details = details;
        this.progress = progress;
        this.snapshot = snapshot;
        this.checkReceipt = checkReceipt;
        this.localDiagnostic = localDiagnostic;
        this.downloadDiagnostic = downloadDiagnostic;
        status.setAccessibilityLiveRegion(View.ACCESSIBILITY_LIVE_REGION_POLITE);
    }

    boolean render(OperationsRemoteTaskController.Page page) {
        progress.setIndeterminate(true);
        progress.setVisibility(page.submitting || page.reading || page.downloading
                || page.readingLocalDiagnostic ? View.VISIBLE : View.GONE);
        OperationsRemoteTaskPresentation.Presentation presentation =
                OperationsRemoteTaskPresentation.create(
                        page.capabilityId, page.receipt.status, page.formattedResult,
                        page.pollingEnded);
        setTextIfChanged(status, statusLabel(page, presentation));
        setTextIfChanged(details, detailsText(page, presentation));

        snapshot.setVisibility(page.snapshot != null ? View.VISIBLE : View.GONE);
        snapshot.setEnabled(!page.downloading);
        checkReceipt.setVisibility(page.task != null ? View.VISIBLE : View.GONE);
        boolean canRead = !page.manualRead && !page.downloading && !page.readingLocalDiagnostic;
        checkReceipt.setEnabled(canRead);
        if (localDiagnostic != null) {
            boolean completed = page.isCompletedDiagnostic();
            localDiagnostic.setVisibility(completed ? View.VISIBLE : View.GONE);
            localDiagnostic.setEnabled(canRead);
            downloadDiagnostic.setVisibility(completed && page.localDiagnosticJob != null
                    && page.localDiagnosticJob.isBundleAvailable() ? View.VISIBLE : View.GONE);
            downloadDiagnostic.setEnabled(canRead);
        }
        return presentation.clearFlowCancelAvailability;
    }

    void detach() {
        status.setAccessibilityLiveRegion(View.ACCESSIBILITY_LIVE_REGION_NONE);
    }

    private static String statusLabel(OperationsRemoteTaskController.Page page,
            OperationsRemoteTaskPresentation.Presentation presentation) {
        if (page.submitting) {
            return "正在签名并提交远程请求…";
        }
        if (page.downloading) {
            return page.isDiagnostic() ? "正在下载并校验安全诊断包…" : "正在读取并校验加密快照…";
        }
        if (page.task == null) {
            return page.submissionOutcomeUnknown ? "提交结果待确认" : "远程请求未提交";
        }
        return presentation.state;
    }

    private static String detailsText(OperationsRemoteTaskController.Page page,
            OperationsRemoteTaskPresentation.Presentation presentation) {
        StringBuilder summary = new StringBuilder(
                OperationsRemoteTaskPresentation.operationLabel(page.capabilityId));
        if (page.task != null && page.task.submittedAtMilliseconds > 0L) {
            summary.append("\n本机提交 · ").append(formatTime(page.task.submittedAtMilliseconds));
        }
        if (page.receipt.signedAt > 0L) {
            summary.append("\n电脑回执 · ").append(formatTime(page.receipt.signedAt * 1_000L));
        }
        if (page.task != null) {
            summary.append("\n\n").append(presentation.details);
            if (page.reading && !page.manualRead && !page.receipt.stopsPolling()) {
                summary.append("\n正在自动查询回执。");
            }
        } else if (page.submissionOutcomeUnknown) {
            summary.append("\n\n中继未返回可查询的编号。请先核对电脑状态，再决定是否重新发起。");
        }
        if (page.error != null && !page.submissionOutcomeUnknown) {
            summary.append("\n\n");
            if (page.task != null) {
                summary.append("本次读取未完成。");
            }
            summary.append(OperationsErrorPresentation.readable(page.error));
        }
        if (page.isCompletedDiagnostic()) {
            if (page.readingLocalDiagnostic) {
                summary.append("\n\n正在通过现场直连读取本次作业…");
            } else if (!page.localDiagnosticError.isEmpty()) {
                summary.append("\n\n").append(page.localDiagnosticError);
            } else if (page.localDiagnosticJob != null) {
                summary.append("\n\n").append(localDiagnosticBundleLabel(page.localDiagnosticJob.bundleState));
            }
        }
        return summary.toString();
    }

    private static String localDiagnosticBundleLabel(String bundleState) {
        switch (bundleState) {
            case "available":
                return "已通过现场直连核对本次作业，诊断包可下载。";
            case "expired":
                return "本次诊断包已过期。需要诊断包时可重新提交申请。";
            case "missing":
                return "本次现场作业的诊断包已不在电脑上。";
            case "not_ready":
                return "本次现场作业的诊断包暂不可下载。可稍后再查看。";
            default:
                return "电脑暂无法提供本次诊断包。可稍后再查看。";
        }
    }

    private static String formatTime(long milliseconds) {
        return new SimpleDateFormat("MM-dd HH:mm:ss", Locale.getDefault())
                .format(new Date(milliseconds));
    }

    private static void setTextIfChanged(TextView view, String value) {
        if (!TextUtils.equals(view.getText(), value)) {
            view.setText(value);
        }
    }

    interface Actions {
        void openSnapshot();

        void checkReceipt();

        void readLocalDiagnostic();

        void downloadDiagnostic();

        void back();
    }
}
