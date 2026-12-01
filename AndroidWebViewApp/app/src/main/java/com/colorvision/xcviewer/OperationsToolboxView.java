package com.colorvision.xcviewer;

import android.app.Activity;
import android.view.View;
import android.widget.Button;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;

import com.google.android.material.appbar.MaterialToolbar;
import com.google.android.material.progressindicator.LinearProgressIndicator;

/** Keeps the shared Toolbox search field mounted while computer evidence changes. */
final class OperationsToolboxView {
    private final Activity activity;
    private final ThemeManager themeManager;
    private final OperationsDashboardUi dashboard;
    private final MaterialToolbar toolbar;
    private final TextView status;
    private final TextView details;
    private final LinearProgressIndicator progress;
    private final ScrollView scroll;
    private final LinearLayout actions;
    private Button recentRemoteTask;
    private OperationsToolboxContent.Content content;

    OperationsToolboxView(Activity activity, ThemeManager themeManager,
            OperationsDashboardUi dashboard, MaterialToolbar toolbar, TextView status,
            TextView details, LinearProgressIndicator progress, ScrollView scroll, LinearLayout actions) {
        this.activity = activity;
        this.themeManager = themeManager;
        this.dashboard = dashboard;
        this.toolbar = toolbar;
        this.status = status;
        this.details = details;
        this.progress = progress;
        this.scroll = scroll;
        this.actions = actions;
    }

    void open(OperationsToolboxContent.ActionHandler select, Runnable openRecentRemoteTask) {
        finishRefresh();
        toolbar.setTitle("运维工具");
        dashboard.clear();
        if (openRecentRemoteTask != null) {
            recentRemoteTask = dashboard.dashboardButton(
                    "最近远程请求", view -> openRecentRemoteTask.run());
            recentRemoteTask.setVisibility(View.GONE);
            dashboard.addDashboardWideAction(recentRemoteTask);
        }
        content = OperationsToolboxContent.addTo(activity, themeManager, actions, select,
                offset -> actions.post(() -> scroll.smoothScrollTo(0, actions.getTop() + offset)));
    }

    boolean isClosing() {
        return activity.isFinishing() || activity.isDestroyed();
    }

    void render(String label, String summary, OperationsToolboxPresentation.ViewModel model,
            boolean hasRecentRemoteTask) {
        status.setText(label);
        details.setText(summary);
        if (recentRemoteTask != null) {
            recentRemoteTask.setVisibility(hasRecentRemoteTask ? View.VISIBLE : View.GONE);
        }
        content.update(model);
    }

    void showRefresh(boolean usesRelay) {
        progress.setVisibility(View.VISIBLE);
        status.setText(usesRelay ? "正在核验电脑签名能力…" : "正在核对电脑能力…");
    }

    void finishRefresh() {
        progress.setVisibility(View.GONE);
    }
}
