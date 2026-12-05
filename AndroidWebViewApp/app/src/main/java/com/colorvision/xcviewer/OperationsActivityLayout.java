package com.colorvision.xcviewer;

import android.content.Context;
import android.graphics.drawable.Drawable;
import android.view.Gravity;
import android.view.MenuItem;
import android.view.View;
import android.widget.Button;
import android.widget.FrameLayout;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;

import androidx.coordinatorlayout.widget.CoordinatorLayout;
import androidx.core.graphics.Insets;
import androidx.core.view.ViewCompat;
import androidx.core.view.WindowInsetsCompat;
import androidx.core.widget.TextViewCompat;
import androidx.swiperefreshlayout.widget.SwipeRefreshLayout;

import com.google.android.material.appbar.MaterialToolbar;
import com.google.android.material.button.MaterialButton;
import com.google.android.material.card.MaterialCardView;
import com.google.android.material.navigation.NavigationBarView;
import com.google.android.material.progressindicator.LinearProgressIndicator;

final class OperationsActivityLayout {
    private static final int MENU_TARGET = 2006;
    private static final int MENU_REFRESH_DASHBOARD = 2005;

    private final Context context;
    final LinearLayout shell;
    final MaterialToolbar title;
    final MenuItem targetMenuItem;
    final MenuItem dashboardRefreshMenuItem;
    final TextView state;
    final TextView details;
    final TextView dashboardFreshness;
    final MaterialCardView stateCard;
    final MaterialCardView detailsCard;
    final LinearLayout dashboardStateColumn;
    final LinearLayout dashboardSummaryCards;
    final LinearLayout dashboardContent;
    final LinearLayout actions;
    final LinearProgressIndicator progress;
    final LinearProgressIndicator settingsProgress;
    final SwipeRefreshLayout dashboardRefresh;
    final FrameLayout contentHost;
    final ScrollView dashboardScroll;
    final CoordinatorLayout snackbarHost;

    OperationsActivityLayout(Context context, ThemeManager themeManager,
            NavigationBarView navigation, boolean navigationRail) {
        this.context = context;
        shell = new LinearLayout(context);
        shell.setOrientation(navigationRail
                ? LinearLayout.HORIZONTAL : LinearLayout.VERTICAL);
        shell.setBackgroundColor(themeManager.pageBackgroundColor());
        LinearLayout workspace = new LinearLayout(context);
        workspace.setOrientation(LinearLayout.VERTICAL);
        workspace.setBackgroundColor(themeManager.pageBackgroundColor());

        ScrollView scroll = new ScrollView(context);
        dashboardScroll = scroll;
        scroll.setFillViewport(true);
        LinearLayout root = new LinearLayout(context);
        dashboardContent = root;
        root.setOrientation(LinearLayout.VERTICAL);
        root.setPadding(dp(16), dp(8), dp(16), dp(24));
        root.setBackgroundColor(themeManager.pageBackgroundColor());
        scroll.addView(root, new ScrollView.LayoutParams(
                ScrollView.LayoutParams.MATCH_PARENT, ScrollView.LayoutParams.WRAP_CONTENT));

        LinearLayout header = new LinearLayout(context);
        header.setOrientation(LinearLayout.HORIZONTAL);
        header.setGravity(Gravity.CENTER_VERTICAL);
        header.setMinimumHeight(dp(64));
        header.setBackgroundColor(themeManager.pageBackgroundColor());

        title = new MaterialToolbar(context);
        title.setTitle("运维伴侣");
        title.setTitleTextColor(themeManager.primaryTextColor());
        title.setSubtitleTextColor(themeManager.secondaryTextColor());
        title.setNavigationIconTint(themeManager.primaryTextColor());
        title.setMinimumHeight(dp(64));
        targetMenuItem = title.getMenu().add(0, MENU_TARGET, 0, "管理当前电脑");
        targetMenuItem.setIcon(R.drawable.ic_devices_24);
        Drawable targetIcon = targetMenuItem.getIcon();
        if (targetIcon != null) {
            targetIcon = targetIcon.mutate();
            targetIcon.setTint(themeManager.primaryTextColor());
            targetMenuItem.setIcon(targetIcon);
        }
        targetMenuItem.setShowAsAction(MenuItem.SHOW_AS_ACTION_ALWAYS);
        targetMenuItem.setVisible(false);
        dashboardRefreshMenuItem = title.getMenu().add(
                0,
                MENU_REFRESH_DASHBOARD,
                1,
                R.string.operations_refresh_dashboard);
        dashboardRefreshMenuItem.setIcon(R.drawable.ic_refresh_24);
        Drawable refreshIcon = dashboardRefreshMenuItem.getIcon();
        if (refreshIcon != null) {
            refreshIcon = refreshIcon.mutate();
            refreshIcon.setTint(themeManager.primaryTextColor());
            dashboardRefreshMenuItem.setIcon(refreshIcon);
        }
        dashboardRefreshMenuItem.setShowAsAction(MenuItem.SHOW_AS_ACTION_IF_ROOM);
        dashboardRefreshMenuItem.setVisible(false);
        LinearLayout.LayoutParams titleParams = new LinearLayout.LayoutParams(
                0, LinearLayout.LayoutParams.WRAP_CONTENT, 1);
        header.addView(title, titleParams);
        workspace.addView(header, new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT));

        state = new TextView(context);
        TextViewCompat.setTextAppearance(state, com.google.android.material.R.style.TextAppearance_Material3_BodyMedium);
        state.setTextColor(themeManager.onPrimaryContainerColor());
        LinearLayout stateContent = new LinearLayout(context);
        stateContent.setOrientation(LinearLayout.VERTICAL);
        stateContent.setPadding(dp(16), dp(12), dp(16), dp(12));
        stateContent.addView(state, new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT));
        dashboardFreshness = new TextView(context);
        TextViewCompat.setTextAppearance(dashboardFreshness,
                com.google.android.material.R.style.TextAppearance_Material3_BodySmall);
        dashboardFreshness.setPadding(0, dp(3), 0, 0);
        dashboardFreshness.setVisibility(View.GONE);
        stateContent.addView(dashboardFreshness, new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT));
        stateCard = new MaterialCardView(context);
        stateCard.setCardBackgroundColor(themeManager.primaryContainerColor());
        stateCard.addView(stateContent, new MaterialCardView.LayoutParams(
                MaterialCardView.LayoutParams.MATCH_PARENT,
                MaterialCardView.LayoutParams.WRAP_CONTENT));

        progress = new LinearProgressIndicator(context);
        progress.setIndeterminate(true);
        dashboardStateColumn = new LinearLayout(context);
        dashboardStateColumn.setOrientation(LinearLayout.VERTICAL);
        dashboardStateColumn.addView(stateCard, new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT));
        LinearLayout.LayoutParams progressParams = new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, dp(4));
        progressParams.setMargins(0, dp(4), 0, 0);
        dashboardStateColumn.addView(progress, progressParams);

        details = new TextView(context);
        TextViewCompat.setTextAppearance(details, com.google.android.material.R.style.TextAppearance_Material3_BodyMedium);
        details.setTextColor(themeManager.primaryTextColor());
        details.setLineSpacing(0, 1.08f);
        details.setPadding(dp(16), dp(12), dp(16), dp(12));
        details.setTextIsSelectable(true);
        detailsCard = new MaterialCardView(context);
        detailsCard.addView(details, new MaterialCardView.LayoutParams(
                MaterialCardView.LayoutParams.MATCH_PARENT,
                MaterialCardView.LayoutParams.WRAP_CONTENT));

        dashboardSummaryCards = new LinearLayout(context);
        dashboardSummaryCards.setOrientation(LinearLayout.VERTICAL);
        dashboardSummaryCards.addView(dashboardStateColumn);
        dashboardSummaryCards.addView(detailsCard);
        LinearLayout.LayoutParams summaryParams = new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT);
        summaryParams.setMargins(0, dp(8), 0, 0);
        root.addView(dashboardSummaryCards, summaryParams);

        actions = new LinearLayout(context);
        actions.setOrientation(LinearLayout.VERTICAL);
        LinearLayout.LayoutParams actionsParams = new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT);
        actionsParams.setMargins(0, dp(7), 0, 0);
        root.addView(actions, actionsParams);

        dashboardRefresh = new SwipeRefreshLayout(context);
        dashboardRefresh.setColorSchemeColors(themeManager.primaryColor());
        dashboardRefresh.setProgressBackgroundColorSchemeColor(themeManager.cardBackgroundColor());
        dashboardRefresh.addView(scroll, new SwipeRefreshLayout.LayoutParams(
                SwipeRefreshLayout.LayoutParams.MATCH_PARENT,
                SwipeRefreshLayout.LayoutParams.MATCH_PARENT));

        contentHost = new FrameLayout(context);
        contentHost.addView(dashboardRefresh, new FrameLayout.LayoutParams(
                FrameLayout.LayoutParams.MATCH_PARENT,
                FrameLayout.LayoutParams.MATCH_PARENT));
        settingsProgress = new LinearProgressIndicator(context);
        settingsProgress.setVisibility(View.GONE);
        FrameLayout.LayoutParams settingsProgressParams = new FrameLayout.LayoutParams(
                FrameLayout.LayoutParams.MATCH_PARENT,
                dp(4));
        settingsProgressParams.gravity = Gravity.TOP;
        contentHost.addView(settingsProgress, settingsProgressParams);
        workspace.addView(contentHost, new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, 0, 1));
        snackbarHost = new CoordinatorLayout(context);
        snackbarHost.addView(workspace, new CoordinatorLayout.LayoutParams(
                CoordinatorLayout.LayoutParams.MATCH_PARENT,
                CoordinatorLayout.LayoutParams.MATCH_PARENT));
        if (navigationRail) {
            shell.addView(navigation, new LinearLayout.LayoutParams(
                    LinearLayout.LayoutParams.WRAP_CONTENT,
                    LinearLayout.LayoutParams.MATCH_PARENT));
            shell.addView(snackbarHost, new LinearLayout.LayoutParams(
                    0, LinearLayout.LayoutParams.MATCH_PARENT, 1));
        } else {
            shell.addView(snackbarHost, new LinearLayout.LayoutParams(
                    LinearLayout.LayoutParams.MATCH_PARENT, 0, 1));
            shell.addView(navigation, new LinearLayout.LayoutParams(
                    LinearLayout.LayoutParams.MATCH_PARENT,
                    LinearLayout.LayoutParams.WRAP_CONTENT));
        }
        applySystemBarInsets(shell, navigationRail);
    }

    private void applySystemBarInsets(View insetHost, boolean navigationRail) {
        ViewCompat.setOnApplyWindowInsetsListener(insetHost, (view, windowInsets) -> {
            Insets statusBars = windowInsets.getInsets(WindowInsetsCompat.Type.statusBars());
            Insets displayCutout = windowInsets.getInsets(WindowInsetsCompat.Type.displayCutout());
            Insets navigationBars = windowInsets.getInsets(
                    WindowInsetsCompat.Type.navigationBars());
            int topInset = AppWindowInsetsPolicy.topContentInset(
                    statusBars.top, displayCutout.top);
            int bottomInset = AppWindowInsetsPolicy.bottomContentInset(
                    navigationRail, navigationBars.bottom);
            view.setPadding(view.getPaddingLeft(), topInset,
                    view.getPaddingRight(), bottomInset);
            return windowInsets;
        });
    }

    void bindCallbacks(Callbacks callbacks) {
        dashboardScroll.setOnScrollChangeListener((view, scrollX, scrollY, oldScrollX, oldScrollY) ->
                callbacks.onScroll(scrollY));
        title.setNavigationOnClickListener(view -> callbacks.navigateUp());
        title.setOnMenuItemClickListener(item -> {
            if (item.getItemId() == MENU_TARGET) {
                callbacks.manageTarget();
                return true;
            }
            if (item.getItemId() == MENU_REFRESH_DASHBOARD) {
                callbacks.refreshFromMenu();
                return true;
            }
            return false;
        });
        dashboardRefresh.setOnRefreshListener(callbacks::pullRefresh);
        dashboardRefresh.setOnChildScrollUpCallback((parent, child) ->
                !callbacks.allowsPullRefresh() || dashboardScroll.canScrollVertically(-1));
        ViewCompat.addAccessibilityAction(dashboardScroll, "刷新运维状态",
                (view, arguments) -> callbacks.accessibilityRefresh());
    }

    private int dp(int value) {
        return Math.round(value * context.getResources().getDisplayMetrics().density);
    }

    void addStandaloneAction(String label, Runnable invoke) {
        Button button = new MaterialButton(context);
        button.setText(label);
        button.setOnClickListener(view -> invoke.run());
        LinearLayout.LayoutParams params = new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, dp(50));
        params.setMargins(0, 0, 0, dp(10));
        actions.addView(button, params);
    }

    interface Callbacks {
        void onScroll(int scrollY);
        void navigateUp();
        void manageTarget();
        void refreshFromMenu();
        void pullRefresh();
        boolean allowsPullRefresh();
        boolean accessibilityRefresh();
    }
}
