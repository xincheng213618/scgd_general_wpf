package com.colorvision.xcviewer;

import android.app.Activity;
import android.view.View;
import android.widget.Button;
import android.widget.TextView;
import android.widget.Toast;

import com.google.android.material.appbar.MaterialToolbar;
import com.google.android.material.progressindicator.LinearProgressIndicator;

/** Renders the direct monitor and the actions that belong to its page. */
final class OperationsLiveMonitorView {
    private final Activity activity;
    private final ThemeManager themeManager;
    private final OperationsDashboardUi dashboard;
    private final MaterialToolbar title;
    private final LinearProgressIndicator progress;
    private final TextView status;
    private final TextView details;
    private final String backLabel;
    private final Runnable cancelFlow;
    private final Runnable returnFromDetail;

    OperationsLiveMonitorView(Activity activity, ThemeManager themeManager,
            OperationsDashboardUi dashboard, MaterialToolbar title,
            LinearProgressIndicator progress, TextView status, TextView details,
            String backLabel, Runnable cancelFlow, Runnable returnFromDetail) {
        this.activity = activity;
        this.themeManager = themeManager;
        this.dashboard = dashboard;
        this.title = title;
        this.progress = progress;
        this.status = status;
        this.details = details;
        this.backLabel = backLabel;
        this.cancelFlow = cancelFlow;
        this.returnFromDetail = returnFromDetail;
    }

    void open(int deviceAttentionBaseline) {
        title.setTitle(deviceAttentionBaseline > 0
                ? "设备恢复观察" : activity.getString(R.string.operations_live_monitor_title));
        status.setText(deviceAttentionBaseline > 0
                ? "正在建立设备恢复观察…" : activity.getString(R.string.operations_live_monitor_loading));
        details.setText(R.string.operations_live_monitor_details);
    }

    void showRefreshing(boolean firstSample) {
        progress.setVisibility(View.VISIBLE);
        status.setText(firstSample
                ? "正在采集第一份有界运行快照…"
                : "正在立即刷新持续观察…");
    }

    void showSnapshot(String summaryStatus, String overview) {
        progress.setVisibility(View.GONE);
        status.setText(summaryStatus);
        details.setText(overview);
    }

    void showError(Exception failure, boolean autoRefresh) {
        progress.setVisibility(View.GONE);
        status.setText(autoRefresh
                ? R.string.operations_live_monitor_retrying
                : R.string.operations_live_monitor_failed);
        details.setText(activity.getString(
                R.string.operations_live_monitor_failure_details,
                OperationsErrorPresentation.readable(failure)));
    }

    void showAutoRefreshChanged(boolean enabled, String overview) {
        status.setText(enabled
                ? "自动观察已恢复 · 正在刷新"
                : "自动观察已暂停 · 当前快照保留");
        details.setText(overview);
    }

    void showInsufficientSamples() {
        Toast.makeText(activity, "至少需要两个观察样本", Toast.LENGTH_SHORT).show();
    }

    boolean isClosing() {
        return activity.isFinishing() || activity.isDestroyed();
    }

    void render(OperationsLiveMonitorControlsPresentation.ViewModel controls,
            OperationsLiveMonitorPresentation.ViewModel snapshot, boolean cancelAvailable,
            boolean cancelling, boolean canShare,
            OperationsLiveMonitorControlsContent.Handler controlActions, Runnable shareReport) {
        dashboard.clear();
        dashboard.addDashboardSection("观察控制");
        dashboard.addContent(OperationsLiveMonitorControlsContent.create(
                activity, themeManager, controls, controlActions));

        if (snapshot != null) {
            dashboard.addDashboardSection("实时状态");
            dashboard.addContent(OperationsLiveMonitorContent.create(activity, themeManager, snapshot));
        } else {
            dashboard.addDashboardInfoCard("正在读取第一份脱敏聚合快照；观察控制已经可用。");
        }

        if (cancelAvailable || cancelling) {
            dashboard.addDashboardSection("检测控制");
            Button cancel = dashboard.dashboardDestructiveButton(
                    cancelling ? "正在取消检测…" : "取消当前检测", view -> cancelFlow.run());
            cancel.setEnabled(controls.refreshEnabled);
            dashboard.addDashboardWideAction(cancel);
        }

        Button share = dashboard.dashboardTonalButton("分享脱敏趋势", view -> shareReport.run());
        share.setEnabled(canShare);
        Button back = dashboard.dashboardButton(backLabel, view -> returnFromDetail.run());
        dashboard.addDashboardTaskGroup(
                "记录与离开",
                canShare
                        ? "只分享本次手机内存中的脱敏聚合趋势；离开本页即清空。"
                        : "至少采集 2 个样本后可分享；离开本页会清空本次内存趋势。",
                share, back);
    }
}
