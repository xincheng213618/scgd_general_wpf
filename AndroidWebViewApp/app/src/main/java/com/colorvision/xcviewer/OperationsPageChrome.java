package com.colorvision.xcviewer;

import android.content.Context;
import android.view.View;
import android.widget.LinearLayout;

import static com.colorvision.xcviewer.OperationsCapabilitySummary.PATH_AUDIT;
import static com.colorvision.xcviewer.OperationsCapabilitySummary.PATH_FAILURE_EVIDENCE;
import static com.colorvision.xcviewer.OperationsCapabilitySummary.PATH_PERFORMANCE;
import static com.colorvision.xcviewer.OperationsCapabilitySummary.PATH_RECENT_EVENTS;
import static com.colorvision.xcviewer.OperationsCapabilitySummary.PATH_SERVICE_HEALTH;

final class OperationsPageChrome {
    private final Context context;
    private final OperationsActivityLayout layout;
    private final AppPreferences preferences;

    OperationsPageChrome(Context context, OperationsActivityLayout layout, AppPreferences preferences) {
        this.context = context;
        this.layout = layout;
        this.preferences = preferences;
    }

    void updateDetails(String destination, String detailPath, boolean summary, boolean relay) {
        boolean structured = OperationsDestinationState.CAPABILITY_DETAIL.equals(destination)
                && (PATH_SERVICE_HEALTH.equals(detailPath) || PATH_RECENT_EVENTS.equals(detailPath)
                        || PATH_FAILURE_EVIDENCE.equals(detailPath) || PATH_PERFORMANCE.equals(detailPath)
                        || PATH_AUDIT.equals(detailPath));
        boolean overview = OperationsDestinationState.OVERVIEW.equals(destination) && summary;
        boolean hide = structured || (overview && !relay) || OperationsDestinationState.TRIAGE.equals(destination)
                || OperationsDestinationState.TOOLS.equals(destination)
                || OperationsDestinationState.CONNECTIONS.equals(destination);
        layout.detailsCard.setVisibility(hide ? View.GONE : View.VISIBLE);

        boolean twoColumns = overview && AppResponsiveLayout.usesTwoColumnGrid(
                context.getResources().getConfiguration().screenWidthDp,
                context.getResources().getConfiguration().fontScale, 2);
        layout.dashboardSummaryCards.setOrientation(twoColumns ? LinearLayout.HORIZONTAL : LinearLayout.VERTICAL);
        if (twoColumns) {
            layout.dashboardStateColumn.setLayoutParams(new LinearLayout.LayoutParams(
                    0, LinearLayout.LayoutParams.MATCH_PARENT, 1));
            LinearLayout.LayoutParams params = new LinearLayout.LayoutParams(
                    0, LinearLayout.LayoutParams.MATCH_PARENT, 1);
            params.setMargins(dp(8), 0, 0, 0);
            layout.detailsCard.setLayoutParams(params);
        } else {
            layout.dashboardStateColumn.setLayoutParams(new LinearLayout.LayoutParams(
                    LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT));
            LinearLayout.LayoutParams params = new LinearLayout.LayoutParams(
                    LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT);
            params.setMargins(0, dp(8), 0, 0);
            layout.detailsCard.setLayoutParams(params);
        }
    }

    void updateHeader(OperationsShellNavigator navigator, boolean pageVisible, boolean summary,
            boolean recovery, boolean relay, OperationsForegroundConnectionController.Binding binding,
            String detailPath, boolean toolboxReady,
            boolean overviewRefreshing, boolean detailRefreshing, boolean problemsRefreshing, boolean toolboxRefreshing) {
        boolean paired = preferences.hasOperationsProfile();
        String destination = navigator.destination();
        boolean up = navigator.showsNavigateUp();
        if (up) {
            layout.title.setNavigationIcon(R.drawable.ic_arrow_back_24);
        } else {
            layout.title.setNavigationIcon(null);
        }
        layout.title.setNavigationContentDescription(up ? navigator.navigateUpLabel() : null);
        boolean dashboard = OperationsDashboardRefreshPolicy.showsToolbarAction(
                paired, pageVisible, summary, recovery, binding != null);
        boolean toolbox = OperationsDashboardRefreshPolicy.showsToolboxAction(
                paired, pageVisible, OperationsDestinationState.TOOLS.equals(destination), recovery, toolboxReady);
        boolean problems = OperationsDashboardRefreshPolicy.showsProblemCenterAction(
                paired, pageVisible, OperationsDestinationState.TRIAGE.equals(destination), recovery, binding != null);
        boolean detail = OperationsDashboardRefreshPolicy.showsDetailAction(
                paired, pageVisible, OperationsDestinationState.CAPABILITY_DETAIL.equals(destination),
                recovery, binding != null, detailPath);
        String refreshTitle = context.getString(R.string.operations_refresh_dashboard);
        boolean refreshing = overviewRefreshing;
        if (detail) {
            refreshTitle = OperationsDashboardDetailPresentation.forPath(detailPath).refreshLabel;
            refreshing = detailRefreshing;
        } else if (problems) {
            refreshTitle = relay ? "刷新电脑签名状态" : "刷新问题摘要";
            refreshing = problemsRefreshing;
        } else if (toolbox) {
            refreshTitle = "刷新工具可用性";
            refreshing = toolboxRefreshing;
        }
        boolean showRefresh = dashboard || toolbox || problems || detail;
        layout.dashboardRefreshMenuItem.setTitle(refreshTitle);
        layout.dashboardRefreshMenuItem.setVisible(showRefresh);
        layout.dashboardRefreshMenuItem.setEnabled(
                OperationsDashboardRefreshPolicy.toolbarActionEnabled(showRefresh, refreshing));
        layout.dashboardFreshness.setVisibility(pageVisible && summary ? View.VISIBLE : View.GONE);

        OperationsTargetAppBarPresentation.ViewModel target = OperationsTargetAppBarPresentation.from(
                paired, pageVisible, destination, preferences.getActiveOperationsProfileLabel());
        layout.title.setSubtitle(target.visible ? target.subtitle : null);
        layout.targetMenuItem.setTitle(target.actionLabel);
        layout.targetMenuItem.setVisible(target.visible);
        layout.targetMenuItem.setEnabled(target.visible);
    }

    private int dp(int value) {
        return Math.round(value * context.getResources().getDisplayMetrics().density);
    }

    void showBusy(String message) {
        layout.state.setText(message);
        layout.details.setText(R.string.operations_keystore_busy_details);
        layout.progress.setVisibility(View.GONE);
        layout.progress.setIndeterminate(true);
        layout.progress.setVisibility(View.VISIBLE);
        layout.actions.removeAllViews();
    }

    void showProfileFailure(String heading, String message, Runnable recovery) {
        layout.progress.setVisibility(View.GONE);
        layout.title.setTitle(heading);
        layout.state.setText(message);
        layout.details.setText(R.string.operations_profile_repair_guidance);
        layout.actions.removeAllViews();
        if (recovery != null) {
            layout.addStandaloneAction("移除失效配对资料", recovery);
        }
    }

    void showReadFailure(Exception failure) {
        layout.progress.setVisibility(View.GONE);
        layout.state.setText("操作失败");
        layout.details.setText(OperationsErrorPresentation.readable(failure));
        layout.detailsCard.setVisibility(View.VISIBLE);
    }
}
